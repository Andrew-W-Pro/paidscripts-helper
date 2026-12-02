// Sorting scripts and their videos into folders, using what Paidscripts knows about each script
// (scripter, post, and tag groups such as Studio or Character), in the order the user picked.
//
// How a sort runs:
//   1. Every file is grouped with its partners by name: "Name.funscript", "Name.pitch.funscript",
//      "Name.funlock", "Name.multi.funlock" and the video "Name.mp4" all belong together.
//   2. All scripts are looked up first, in batches (locked files and tagged downloads by their post,
//      other scripts by their name).
//   3. Then one sweep moves each script group together with its video into its folder.
//   4. Anything that does not line up (a script without its video, a video without a script,
//      a script Paidscripts does not know, a name already taken) is left exactly where it is and listed.
// Every move is written to a log, so the last sort can be undone. Files are only moved, never opened
// for writing and never unlocked.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Paidscripts.Funlock
{
    public enum SortFileKind { Other, Script, Video }

    /// <summary>What the site said about one script.</summary>
    public sealed class ScriptInfo
    {
        public string Key, ScriptId, PostTitle, VideoTitle, Scripter;
        public int Item;
        public bool Found, Ambiguous;
        public List<(string Name, string Group)> Tags = new();

        public static ScriptInfo From(JsonElement r)
        {
            string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var i = new ScriptInfo
            {
                Key = S("key"), ScriptId = S("script_id"), PostTitle = S("post_title"), VideoTitle = S("video_title"), Scripter = S("scripter"),
                Item = r.TryGetProperty("item", out var it) && it.TryGetInt32(out var n) ? n : 0,
                Found = r.TryGetProperty("found", out var f) && f.ValueKind == JsonValueKind.True,
                Ambiguous = r.TryGetProperty("ambiguous", out var a) && a.ValueKind == JsonValueKind.True,
            };
            if (r.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                foreach (var t in tags.EnumerateArray())
                {
                    var name = t.TryGetProperty("name", out var tn) ? tn.GetString() : null;
                    var group = t.TryGetProperty("group", out var tg) && tg.ValueKind == JsonValueKind.String ? tg.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name)) i.Tags.Add((name, group));
                }
            return i;
        }
    }

    /// <summary>One thing to ask the site: by post (script_id + item) or by name.</summary>
    public sealed class LookupItem
    {
        public string Key, ScriptId, Name;
        public int Item;
    }

    /// <summary>Files that belong together: the scripts and videos sharing one name in one folder.</summary>
    public sealed class SortGroup
    {
        /// <summary>Set when the group goes to the leftovers folder: the subfolder name (why it had no other home).</summary>
        public string Leftover;
        public string Folder, Stem;
        public List<string> Scripts = new(), Videos = new();
        public LookupItem Ask;
        public ScriptInfo Info;
        public SortWorkflow Workflow;
        public string Target;
    }

    public sealed class SortMove { public string From, To; }
    public sealed class SortLeft { public string Path, Reason; public bool Waiting; }

    public sealed class SortPlan
    {
        public List<SortGroup> Groups = new();
        public List<SortLeft> Left = new();
        /// <summary>Pairs that are already where the layout puts them (nothing to move).</summary>
        public List<SortGroup> InPlace = new();
        public int Pairs => Groups.Count(g => g.Target != null);
        public IEnumerable<SortMove> Moves => Groups.Where(g => g.Target != null)
            .SelectMany(g => g.Scripts.Concat(g.Videos).Select(f => new SortMove { From = f, To = Path.Combine(g.Target, Path.GetFileName(f)) }));
    }

    public sealed class SortResult
    {
        public int PairsMoved, FilesMoved;
        public List<SortLeft> Left = new();
        public string LogPath;
    }

    public static class FileSorter
    {
        public const string Scripter = "@scripter", Post = "@post";

        /// <summary>Axis names a script file can carry before .funscript ("Name.pitch.funscript").</summary>
        public static readonly HashSet<string> AxisNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "surge", "sway", "twist", "roll", "pitch", "vib", "vib1", "vib2", "pump", "valve", "suck", "lube", "raw", "stroke", "heave",
            "L0", "L1", "L2", "R0", "R1", "R2", "V0", "V1", "V2", "A0", "A1", "A2",
        };

        /// <summary>A single tag as a level is written "tag:Name". It makes a folder only when the script has that tag.</summary>
        public const string TagPrefix = "tag:";

        public static bool IsTagLevel(string level) => level != null && level.StartsWith(TagPrefix, StringComparison.Ordinal);

        /// <summary>The tag a tag level is about ("tag:VR=Virtual Reality" is about VR).</summary>
        public static string TagOf(string level)
        {
            if (!IsTagLevel(level)) return null;
            var rest = level[TagPrefix.Length..];
            var eq = rest.IndexOf('=');
            return eq < 0 ? rest : rest[..eq];
        }

        /// <summary>The folder name the user picked for a tag level, or null to use the tag's own name.</summary>
        public static string TagFolder(string level)
        {
            if (!IsTagLevel(level)) return null;
            var rest = level[TagPrefix.Length..];
            var eq = rest.IndexOf('=');
            return eq < 0 || eq == rest.Length - 1 ? null : rest[(eq + 1)..];
        }

        public static string TagLevel(string tag, string folder = null) =>
            TagPrefix + tag + (string.IsNullOrWhiteSpace(folder) || string.Equals(folder.Trim(), tag, StringComparison.Ordinal) ? "" : "=" + folder.Trim());

        public static string LevelLabel(string level) => level == Scripter ? "Scripter" : level == Post ? "Post"
            : IsTagLevel(level) ? (TagFolder(level) is string f ? $"{TagOf(level)} as \"{f}\"" : TagOf(level)) : level;

        /// <summary>The name shared by a script and its video, and what kind of file this is.</summary>
        public static string StemOf(string fileName, out SortFileKind kind)
        {
            kind = SortFileKind.Other;
            if (string.IsNullOrEmpty(fileName)) return fileName;
            if (fileName.EndsWith(LockedFile.MultiExtension, StringComparison.OrdinalIgnoreCase)) { kind = SortFileKind.Script; return fileName[..^LockedFile.MultiExtension.Length]; }
            if (fileName.EndsWith(LockedFile.Extension, StringComparison.OrdinalIgnoreCase)) { kind = SortFileKind.Script; return fileName[..^LockedFile.Extension.Length]; }
            if (fileName.EndsWith(".funscript", StringComparison.OrdinalIgnoreCase))
            {
                kind = SortFileKind.Script;
                var s = fileName[..^".funscript".Length];
                var dot = s.LastIndexOf('.');
                return dot > 0 && AxisNames.Contains(s[(dot + 1)..]) ? s[..dot] : s;
            }
            if (DriveModel.MediaExtensions.Contains(Path.GetExtension(fileName))) { kind = SortFileKind.Video; return Path.GetFileNameWithoutExtension(fileName); }
            return fileName;
        }

        /// <summary>Script and video files in a folder (and its subfolders, if asked).</summary>
        public static List<string> FilesIn(string folder, bool subfolders)
        {
            var list = new List<string>();
            try
            {
                foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = subfolders, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
                {
                    StemOf(Path.GetFileName(f), out var k);
                    if (k != SortFileKind.Other) list.Add(f);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return list;
        }

        /// <summary>Adds the partners of the given files: the same name in the same folder.</summary>
        public static List<string> WithPartners(IEnumerable<string> files)
        {
            var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                if (Directory.Exists(f)) { foreach (var x in FilesIn(f, true)) all.Add(x); continue; }
                if (!File.Exists(f)) continue;
                var stem = StemOf(Path.GetFileName(f), out var kind);
                if (kind == SortFileKind.Other) continue;
                all.Add(f);
                foreach (var x in FilesIn(Path.GetDirectoryName(f), false))
                    if (string.Equals(StemOf(Path.GetFileName(x), out _), stem, StringComparison.OrdinalIgnoreCase)) all.Add(x);
            }
            return all.ToList();
        }

        /// <summary>For a preview: the files of up to n random scripts that have their video next to them.</summary>
        public static List<string> Sample(IEnumerable<string> files, int n, Random random = null)
        {
            random ??= new Random();
            var groups = files.GroupBy(f => Path.GetDirectoryName(f) + "|" + StemOf(Path.GetFileName(f), out _), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Any(f => { StemOf(Path.GetFileName(f), out var k); return k == SortFileKind.Script; })
                         && g.Any(f => { StemOf(Path.GetFileName(f), out var k); return k == SortFileKind.Video; }))
                .ToList();
            return groups.OrderBy(_ => random.Next()).Take(n).SelectMany(g => g).ToList();
        }

        public static Task<SortPlan> Plan(IEnumerable<string> files, SharedSettings settings,
            Func<List<LookupItem>, Task<List<ScriptInfo>>> lookup, Func<string, bool> ready = null, bool useLeftovers = false) =>
            Plan(files, settings.EnsureWorkflows(), lookup, ready, useLeftovers ? settings.SortLeftovers : null);

        // Subfolders of the leftovers folder, one per reason.
        public const string LeftNoScript = "Videos without a script", LeftNoVideo = "Scripts without a video",
            LeftUnknown = "Not on Paidscripts", LeftNoFlow = "No workflow took it";

        /// <summary>Does this workflow take this script? (at least one of its "only" tags, if it has any, and none of its "not" tags)</summary>
        public static bool Takes(SortWorkflow w, ScriptInfo info)
        {
            bool Has(string tag) => info.Tags.Any(t => string.Equals(t.Name, tag, StringComparison.OrdinalIgnoreCase));
            return (w.OnlyTags.Count == 0 || w.OnlyTags.Any(Has)) && !w.NotTags.Any(Has);
        }

        /// <summary>Steps 1 to 3: group the files, look every script up (all at once), then work out where each pair goes.
        /// Workflows are tried in order; the first one that takes a script sorts it.</summary>
        public static async Task<SortPlan> Plan(IEnumerable<string> files, List<SortWorkflow> workflows,
            Func<List<LookupItem>, Task<List<ScriptInfo>>> lookup, Func<string, bool> ready = null, string leftovers = null)
        {
            var plan = new SortPlan();
            if (string.IsNullOrWhiteSpace(leftovers)) leftovers = null;

            // The last stop: with a leftovers folder, a group with no other home goes there (into a subfolder named
            // for why), script and video together. Without one, or when the name is taken there, it stays put.
            void NoHome(SortGroup g, string sub, string why, bool waiting = false)
            {
                if (leftovers != null)
                {
                    var into = Path.Combine(Path.GetFullPath(leftovers), sub);
                    g.Leftover = sub; g.Target = into;
                    if (string.Equals(into.TrimEnd('\\', '/'), g.Folder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) { plan.InPlace.Add(g); return; }
                    var clash = g.Scripts.Concat(g.Videos).FirstOrDefault(f => File.Exists(Path.Combine(into, Path.GetFileName(f))));
                    if (clash == null) { plan.Groups.Add(g); return; }
                    why += $" (A file called {Path.GetFileName(clash)} is already in {into}, so it was not moved there.)";
                    g.Leftover = null; g.Target = null;
                }
                foreach (var f in g.Scripts.Concat(g.Videos)) plan.Left.Add(new SortLeft { Path = f, Reason = why, Waiting = waiting });
            }
            if (workflows.Count == 0 || workflows.All(w => string.IsNullOrWhiteSpace(w.Root))) throw new LockError("Pick the folder to sort into first.");

            // 1. Group by folder and name.
            var groups = new Dictionary<string, SortGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var stem = StemOf(Path.GetFileName(f), out var kind);
                if (kind == SortFileKind.Other) continue;
                var folder = Path.GetDirectoryName(Path.GetFullPath(f));
                var key = folder + "|" + stem;
                if (!groups.TryGetValue(key, out var g)) groups[key] = g = new SortGroup { Folder = folder, Stem = stem };
                (kind == SortFileKind.Script ? g.Scripts : g.Videos).Add(f);
            }

            // Files still downloading or open in a player are left for next time.
            ready ??= IsReady;
            foreach (var g in groups.Values.ToList())
            {
                var busy = g.Scripts.Concat(g.Videos).FirstOrDefault(f => !ready(f));
                if (busy == null) continue;
                plan.Left.Add(new SortLeft { Path = busy, Reason = "Still being downloaded or used. It is sorted once it is done.", Waiting = true });
                groups.Remove(g.Folder + "|" + g.Stem);
            }

            // 2. Scripts first: what each group is, all asked in one go.
            var asks = new List<LookupItem>();
            foreach (var g in groups.Values.Where(g => g.Scripts.Count > 0))
            {
                g.Ask = Identify(g);
                g.Ask.Key = "k" + asks.Count;
                asks.Add(g.Ask);
            }
            var answers = new Dictionary<string, ScriptInfo>();
            for (var i = 0; i < asks.Count; i += 200)
                foreach (var a in await lookup(asks.Skip(i).Take(200).ToList()))
                    if (a.Key != null) answers[a.Key] = a;

            // 3. The sweep: every group with both a script and a video gets its folder.
            foreach (var g in groups.Values.OrderBy(g => g.Folder).ThenBy(g => g.Stem))
            {
                if (g.Scripts.Count == 0)
                {
                    NoHome(g, LeftNoScript, "No script with the same name next to this video.");
                    continue;
                }
                if (g.Videos.Count == 0)
                {
                    NoHome(g, LeftNoVideo, "Its video is not next to it (same name, like " + g.Stem + ".mp4).", true);
                    continue;
                }
                answers.TryGetValue(g.Ask.Key, out var info);
                if (info == null || !info.Found)
                {
                    var why = info?.Ambiguous == true ? "More than one Paidscripts post has a video with this name, so it is not clear which one this is."
                        : "Paidscripts does not know this script (it may not be on the site, or its name was changed).";
                    NoHome(g, LeftUnknown, why);
                    continue;
                }
                g.Info = info;
                var flow = workflows.FirstOrDefault(w => Takes(w, info));
                if (flow == null)
                {
                    NoHome(g, LeftNoFlow, "None of your workflows takes this script (check their tags).");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(flow.Root))
                {
                    foreach (var f in g.Scripts.Concat(g.Videos)) plan.Left.Add(new SortLeft { Path = f, Reason = $"The workflow \"{flow.Name}\" has no folder to sort into yet." });
                    continue;
                }
                g.Workflow = flow;
                var target = Path.Combine(new[] { Path.GetFullPath(flow.Root) }.Concat(FolderNames(info, flow)).ToArray());
                if (string.Equals(Path.GetFullPath(target).TrimEnd('\\', '/'), g.Folder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) { g.Target = target; plan.InPlace.Add(g); continue; } // already in place
                var taken = g.Scripts.Concat(g.Videos).FirstOrDefault(f => File.Exists(Path.Combine(target, Path.GetFileName(f))));
                if (taken != null)
                {
                    foreach (var f in g.Scripts.Concat(g.Videos)) plan.Left.Add(new SortLeft { Path = f, Reason = $"A file called {Path.GetFileName(taken)} is already in {target}." });
                    continue;
                }
                g.Target = target;
                plan.Groups.Add(g);
            }
            return plan;
        }

        /// <summary>How to ask about a group: by the post in a locked file or tagged download, otherwise by its name.</summary>
        static LookupItem Identify(SortGroup g)
        {
            foreach (var s in g.Scripts.OrderBy(s => s.EndsWith(".funlock", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            {
                try
                {
                    if (s.EndsWith(".funlock", StringComparison.OrdinalIgnoreCase))
                    {
                        var h = LockedFile.Load(s).Header;
                        if (!string.IsNullOrEmpty(h.ScriptId)) return new LookupItem { ScriptId = h.ScriptId, Item = h.Item };
                    }
                    else if (StemOf(Path.GetFileName(s), out _) + ".funscript" == Path.GetFileName(s))
                    {
                        var tag = PlayTag.Read(ReadStart(s));
                        if (tag != null) return new LookupItem { ScriptId = tag.ScriptId, Item = tag.Item };
                    }
                }
                catch (LockError) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return new LookupItem { Name = g.Stem };
        }

        /// <summary>A plain script, read only to find the Paidscripts tag (scripts are small; very big ones are skipped).</summary>
        static string ReadStart(string path)
        {
            var info = new FileInfo(path);
            return info.Length > 64L * 1024 * 1024 ? "" : File.ReadAllText(path);
        }

        public static List<string> FolderNames(ScriptInfo info, SharedSettings settings) => FolderNames(info, settings.EnsureWorkflows()[0]);

        /// <summary>The folder names for a script, level by level.</summary>
        public static List<string> FolderNames(ScriptInfo info, SortWorkflow flow)
        {
            var names = new List<string>();
            foreach (var level in flow.Levels ?? new List<string>())
            {
                string value;
                if (level == Scripter) value = info.Scripter;
                else if (level == Post) value = info.PostTitle;
                else if (IsTagLevel(level))
                {
                    // A tag level: a folder named after the tag when the script has it, otherwise nothing at all.
                    var want = TagOf(level);
                    var has = info.Tags.FirstOrDefault(t => string.Equals(t.Name, want, StringComparison.OrdinalIgnoreCase)).Name;
                    if (has != null) names.Add(SafeFolder(TagFolder(level) ?? has));
                    continue;
                }
                else
                {
                    // A group (like Character): every tag the script has in it, in the post's order ("Tracer, Widowmaker").
                    var all = info.Tags.Where(t => string.Equals(t.Group, level, StringComparison.OrdinalIgnoreCase)).Select(t => t.Name)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    value = all.Count == 0 ? null : string.Join(", ", all);
                }
                if (string.IsNullOrWhiteSpace(value))
                {
                    if (!flow.Unknown) continue;
                    value = "Unknown " + LevelLabel(level).ToLowerInvariant();
                }
                names.Add(SafeFolder(value));
            }
            return names;
        }

        static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

        /// <summary>A name Windows takes as a folder: no \ / : * ? " &lt; &gt; |, no dots or spaces at the end, not too long.</summary>
        public static string SafeFolder(string name)
        {
            var sb = new StringBuilder();
            foreach (var c in name.Trim())
                sb.Append(c < 32 || "\\/:*?\"<>|".IndexOf(c) >= 0 ? '_' : c);
            var s = sb.ToString().Trim().TrimEnd('.', ' ');
            if (s.Length > 80) s = s[..80].TrimEnd('.', ' ');
            if (s.Length == 0 || s == "." || s == "..") s = "_";
            if (Reserved.Contains(s)) s += "_";
            return s;
        }

        /// <summary>True when nothing is writing the file (a download in progress or a player holding it).</summary>
        public static bool IsReady(string path)
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromSeconds(5)) return false;
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        /// <summary>Step 4: moves each pair (scripts first, then its video). If any file of a pair cannot move,
        /// the pair goes back where it was, so a script and its video are never split up.</summary>
        public static SortResult Run(SortPlan plan, string logFolder, IEnumerable<string> keepFolders = null)
        {
            var result = new SortResult();
            result.Left.AddRange(plan.Left);
            var log = new List<SortMove>();
            var emptied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in plan.Groups)
            {
                var done = new List<SortMove>();
                try
                {
                    Directory.CreateDirectory(g.Target);
                    foreach (var f in g.Scripts.Concat(g.Videos))
                    {
                        var to = Path.Combine(g.Target, Path.GetFileName(f));
                        if (File.Exists(to)) throw new IOException($"A file called {Path.GetFileName(to)} is already in {g.Target}.");
                        File.Move(f, to);
                        done.Add(new SortMove { From = f, To = to });
                    }
                    log.AddRange(done);
                    result.PairsMoved++;
                    result.FilesMoved += done.Count;
                    emptied.Add(g.Folder);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    for (var i = done.Count - 1; i >= 0; i--) try { File.Move(done[i].To, done[i].From); } catch { }
                    foreach (var f in g.Scripts.Concat(g.Videos))
                        result.Left.Add(new SortLeft { Path = f, Reason = "Could not move it: " + e.Message });
                }
            }
            if (log.Count > 0)
            {
                Directory.CreateDirectory(logFolder);
                // Names sort by time; two sorts in the same moment still get their own log (never overwrite one).
                var when = DateTime.Now;
                do { result.LogPath = Path.Combine(logFolder, $"sort-{when:yyyyMMdd-HHmmss-fffffff}.json"); when = when.AddTicks(1); }
                while (File.Exists(result.LogPath) || File.Exists(result.LogPath + ".undone"));
                File.WriteAllText(result.LogPath, JsonSerializer.Serialize(log.Select(m => new { from = m.From, to = m.To }), new JsonSerializerOptions { WriteIndented = true }));
            }
            RemoveEmpty(emptied, keepFolders);
            return result;
        }

        /// <summary>Removes folders a sort left empty (never a folder the user picked, and never one with anything left in it).</summary>
        static void RemoveEmpty(IEnumerable<string> folders, IEnumerable<string> keep)
        {
            var keepSet = new HashSet<string>((keep ?? Array.Empty<string>()).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => Path.GetFullPath(k).TrimEnd('\\', '/')), StringComparer.OrdinalIgnoreCase);
            foreach (var start in folders)
            {
                var d = start.TrimEnd('\\', '/');
                while (!string.IsNullOrEmpty(d) && !keepSet.Contains(d) && Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any())
                {
                    try { Directory.Delete(d); } catch { break; }
                    d = Path.GetDirectoryName(d)?.TrimEnd('\\', '/');
                }
            }
        }

        /// <summary>Start over: plans moving every script and video out of the sorted folders into one plain folder,
        /// each script still with its video (same folder and name), so it can be sorted again from the top.
        /// Nothing is looked up. Files already in that folder stay, and a pair whose name is already taken there is left.</summary>
        public static SortPlan GatherPlan(IEnumerable<string> files, string target)
        {
            var plan = new SortPlan();
            var into = Path.GetFullPath(target).TrimEnd('\\', '/');
            var taken = new HashSet<string>(Directory.Exists(into) ? Directory.GetFiles(into).Select(Path.GetFileName) : Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var groups = new Dictionary<string, SortGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var stem = StemOf(Path.GetFileName(f), out var kind);
                if (kind == SortFileKind.Other) continue;
                var folder = Path.GetDirectoryName(Path.GetFullPath(f)).TrimEnd('\\', '/');
                if (string.Equals(folder, into, StringComparison.OrdinalIgnoreCase)) continue; // already there
                var key = folder + "|" + stem;
                if (!groups.TryGetValue(key, out var g)) groups[key] = g = new SortGroup { Folder = folder, Stem = stem, Target = into };
                (kind == SortFileKind.Script ? g.Scripts : g.Videos).Add(f);
            }
            foreach (var g in groups.Values.OrderBy(g => g.Folder).ThenBy(g => g.Stem))
            {
                var names = g.Scripts.Concat(g.Videos).Select(Path.GetFileName).ToList();
                var clash = names.FirstOrDefault(taken.Contains);
                if (clash != null)
                {
                    foreach (var f in g.Scripts.Concat(g.Videos))
                        plan.Left.Add(new SortLeft { Path = f, Reason = $"Another file called {clash} is already in the folder you are gathering into." });
                    continue;
                }
                foreach (var n in names) taken.Add(n);
                plan.Groups.Add(g);
            }
            return plan;
        }

        /// <summary>Every sort that can still be undone, newest first.</summary>
        public static List<string> AllLogs(string logFolder) =>
            Directory.Exists(logFolder) ? Directory.GetFiles(logFolder, "sort-*.json").Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f).ToList() : new List<string>();

        /// <summary>Undoes every sort, newest first, so files go back to where they were before the helper ever sorted them.</summary>
        public static (int back, int skipped, int sorts) UndoAll(string logFolder)
        {
            int back = 0, skipped = 0, sorts = 0;
            foreach (var log in AllLogs(logFolder))
            {
                var (b, s) = Undo(log);
                back += b; skipped += s; sorts++;
            }
            return (back, skipped, sorts);
        }

        /// <summary>The newest sort log, or null.</summary>
        public static string LastLog(string logFolder) =>
            Directory.Exists(logFolder) ? Directory.GetFiles(logFolder, "sort-*.json").OrderByDescending(f => f).FirstOrDefault() : null;

        /// <summary>Puts every file of a sort back where it was. Files that were moved again or replaced since are left alone.</summary>
        public static (int back, int skipped) Undo(string logPath)
        {
            var moves = JsonDocument.Parse(File.ReadAllText(logPath)).RootElement.EnumerateArray()
                .Select(m => new SortMove { From = m.GetProperty("from").GetString(), To = m.GetProperty("to").GetString() }).ToList();
            int back = 0, skipped = 0;
            var left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = moves.Count - 1; i >= 0; i--)
            {
                var m = moves[i];
                try
                {
                    if (!File.Exists(m.To) || File.Exists(m.From)) { skipped++; continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(m.From));
                    File.Move(m.To, m.From);
                    left.Add(Path.GetDirectoryName(m.To));
                    back++;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { skipped++; }
            }
            File.Move(logPath, logPath + ".undone", true);
            RemoveEmpty(left, null);
            return (back, skipped);
        }
    }
}
