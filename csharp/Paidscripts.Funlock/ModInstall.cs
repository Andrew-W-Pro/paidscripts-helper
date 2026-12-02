// Mod install settings v2 (players/docs/mod-install-v2.md): what a modder attaches to their game mod files
// so the Helper knows where each file goes, which game version it is for and what the game needs.
// Modders make them on the Helper's Mod tools page (scripters only, enforced by the site). Everyone else's
// Helper checks the game and the requirements with them, then installs the files the way the modder set.
// Not part of the MultiFunPlayer plugin.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Paidscripts.Funlock
{
    public sealed class ModConfig
    {
        [JsonPropertyName("v")] public int V { get; set; } = 2;
        [JsonPropertyName("game")] public ModGame Game { get; set; } = new();
        [JsonPropertyName("requires")] public List<ModRequire> Requires { get; set; } = new();
        [JsonPropertyName("files")] public List<ModFileRule> Files { get; set; } = new();
        [JsonPropertyName("remove")] public List<ModRemove> Remove { get; set; } = new();
        [JsonPropertyName("notes")] public List<string> Notes { get; set; } = new();

        public const int MaxBytes = 64 * 1024, MaxFileRules = 500;
        public static readonly string[] Engines = { "unity-mono", "unity-il2cpp", "unreal", "renpy", "rpgmaker", "godot", "other" };
        public static readonly string[] Modes = { "add", "replace", "keep-existing", "merge-settings" };
        public static readonly string[] VersionRules = { "listed", "at-least", "any" };
        public static readonly string[] Kinds = { "dotnet", "dotnet-framework", "vcredist", "loader", "tool", "file", "other" };

        static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public string ToJson() => JsonSerializer.Serialize(this, Options);

        public static ModConfig FromJson(string json)
        {
            ModConfig c;
            try { c = JsonSerializer.Deserialize<ModConfig>(json); }
            catch (JsonException e) { throw new LockError("These install settings could not be read: " + e.Message); }
            if (c == null || c.V != 2) throw new LockError("These are not version 2 install settings.");
            return c;
        }

        /// <summary>The same checks the site makes before saving. Empty means fine.</summary>
        public List<string> Problems()
        {
            var p = new List<string>();
            if (string.IsNullOrWhiteSpace(Game?.Exe)) p.Add("Pick the game's program (.exe).");
            else if (!SafeRelative(Game.Exe)) p.Add("The game's program must be a path inside the game folder.");
            if (Game != null && Game.Engine != null && !Engines.Contains(Game.Engine)) p.Add("Unknown game engine: " + Game.Engine);
            if (Game != null && !VersionRules.Contains(Game.VersionRule ?? "")) p.Add("Pick how strict the game version check is.");
            if (Game?.VersionRule != "any" && (Game?.Versions == null || Game.Versions.Count == 0)) p.Add("Add at least one game version, or let it work with any version.");
            if (Files.Count == 0) p.Add("Add at least one file rule.");
            if (Files.Count > MaxFileRules) p.Add($"At most {MaxFileRules} file rules.");
            foreach (var f in Files)
            {
                if (!SafeRelative(f.To ?? "", allowEmpty: true)) p.Add($"\"{f.To}\" must be a folder inside the game folder.");
                if (f.From != null && !SafeRelative(f.From)) p.Add($"\"{f.From}\" must be a path inside the zip.");
                if (!Modes.Contains(f.Mode ?? "")) p.Add($"Unknown way to place a file: {f.Mode}");
            }
            foreach (var r in Requires)
            {
                if (!Kinds.Contains(r.Kind ?? "")) p.Add("Unknown requirement: " + r.Kind);
                if (r.Check != null && !SafeRelative(r.Check)) p.Add($"\"{r.Check}\" must be a path inside the game folder.");
                if (r.Link != null && !r.Link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) p.Add("Links must start with https://");
            }
            foreach (var r in Remove)
                if (!SafeRelative(r.Check ?? "")) p.Add($"\"{r.Check}\" must be a path inside the game folder.");
            if (System.Text.Encoding.UTF8.GetByteCount(ToJson()) > MaxBytes) p.Add("The settings are too big (64 KB at most).");
            return p.Distinct().ToList();
        }

        /// <summary>Relative, inside the folder: no "..", no drive letter, no leading slash.</summary>
        public static bool SafeRelative(string path, bool allowEmpty = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return allowEmpty;
            var p = path.Replace('\\', '/');
            if (p.StartsWith("/") || p.Contains(':')) return false;
            return !p.Split('/').Any(part => part == "..");
        }
    }

    public sealed class ModGame
    {
        [JsonPropertyName("exe")] public string Exe { get; set; }
        [JsonPropertyName("engine")] public string Engine { get; set; }
        [JsonPropertyName("versions")] public List<ModGameVersion> Versions { get; set; } = new();
        [JsonPropertyName("version_rule")] public string VersionRule { get; set; } = "listed";
    }

    public sealed class ModGameVersion
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("exe_version")] public string ExeVersion { get; set; }
        [JsonPropertyName("exe_size")] public long? ExeSize { get; set; }
        [JsonPropertyName("exe_sha256")] public string ExeSha256 { get; set; }
    }

    public sealed class ModRequire
    {
        [JsonPropertyName("kind")] public string Kind { get; set; }
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("version")] public string Version { get; set; }
        [JsonPropertyName("runtime")] public string Runtime { get; set; }
        [JsonPropertyName("arch")] public string Arch { get; set; }
        [JsonPropertyName("check")] public string Check { get; set; }
        [JsonPropertyName("note")] public string Note { get; set; }
        [JsonPropertyName("link")] public string Link { get; set; }

        public string Describe() => Kind switch
        {
            "dotnet" => $".NET {(Runtime == "desktop" ? "Desktop Runtime" : Runtime == "aspnet" ? "ASP.NET Core Runtime" : "Runtime")} {Version} ({Arch ?? "x64"})",
            "dotnet-framework" => $".NET Framework {Version} or newer",
            "vcredist" => $"Microsoft Visual C++ Redistributable {Version ?? "2015-2022"} ({Arch ?? "x64"})",
            "loader" => $"{Name} {Version}".Trim(),
            "tool" => Name == "edi" ? "EDI (set up on the Game tools page)" : Name == "cubilink" ? "CubiLink (set up on the Game tools page)" : Name,
            "file" => Note ?? Check,
            _ => Name ?? Note ?? "Something else",
        };
    }

    public sealed class ModFileRule
    {
        [JsonPropertyName("file")] public long File { get; set; }
        /// <summary>A path or glob inside a zip (** for any folders, * inside one name). Empty for a single file.</summary>
        [JsonPropertyName("from")] public string From { get; set; }
        [JsonPropertyName("to")] public string To { get; set; } = "";
        [JsonPropertyName("mode")] public string Mode { get; set; } = "replace";
        [JsonPropertyName("backup")] public bool Backup { get; set; } = true;
        [JsonPropertyName("only_for")] public List<string> OnlyFor { get; set; }
        /// <summary>Only in the Helper, to show which upload a rule is for. Not sent to the site.</summary>
        [JsonIgnore] public string FileName { get; set; }
    }

    public sealed class ModRemove
    {
        [JsonPropertyName("check")] public string Check { get; set; }
        [JsonPropertyName("note")] public string Note { get; set; }
    }

    /// <summary>What the Helper found in a game folder.</summary>
    public sealed class ModGameInfo
    {
        public string Folder, Exe, ExeVersion, ExeSha256, Engine, Loader, LoaderVersion;
        public long ExeSize;
    }

    /// <summary>One requirement checked on this PC.</summary>
    public sealed class ModCheckResult
    {
        public ModRequire Require;
        public bool Ok;
        public string Found;      // what is there, in words
        public string Fix;        // what to do, in words, when not Ok
        public string Link;       // an official download page, or the modder's link
        public bool LinkFromModder;
    }

    public static class ModScan
    {
        static readonly string[] NotTheGame = { "UnityCrashHandler", "unins", "notification_helper", "CrashReport", "Edi", "CubiLinkHandyBridge", "vc_redist", "dotnet", "dxsetup", "setup", "install" };

        /// <summary>Looks at a game folder: its program and version, engine and mod loader.</summary>
        public static ModGameInfo ScanGame(string folder)
        {
            var g = new ModGameInfo { Folder = folder };
            var exes = SafeFiles(folder, "*.exe").Where(e => !NotTheGame.Any(n => Path.GetFileName(e).StartsWith(n, StringComparison.OrdinalIgnoreCase))).ToList();
            // Unity: Game.exe sits next to Game_Data. Otherwise the biggest program.
            var exe = exes.FirstOrDefault(e => Directory.Exists(Path.Combine(folder, Path.GetFileNameWithoutExtension(e) + "_Data")))
                   ?? exes.OrderByDescending(e => new FileInfo(e).Length).FirstOrDefault();
            if (exe != null) SetExe(g, exe);
            g.Engine = DetectEngine(folder, exe);
            (g.Loader, g.LoaderVersion) = DetectLoader(folder);
            return g;
        }

        public static void SetExe(ModGameInfo g, string exe)
        {
            var fi = new FileInfo(exe);
            g.Exe = Path.GetRelativePath(g.Folder, exe).Replace('\\', '/');
            g.ExeSize = fi.Length;
            g.ExeSha256 = Sha256(exe);
            g.ExeVersion = FileVersion(exe);
        }

        public static string FileVersion(string file)
        {
            try
            {
                var v = FileVersionInfo.GetVersionInfo(file);
                var s = (v.ProductVersion ?? v.FileVersion ?? "").Trim();
                return s.Length == 0 ? null : s;
            }
            catch { return null; }
        }

        public static string Sha256(string file)
        {
            using var s = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
        }

        public static string DetectEngine(string folder, string exe)
        {
            var name = exe == null ? null : Path.GetFileNameWithoutExtension(exe);
            var data = name == null ? null : Path.Combine(folder, name + "_Data");
            if (File.Exists(Path.Combine(folder, "GameAssembly.dll"))) return "unity-il2cpp";
            if (data != null && Directory.Exists(Path.Combine(data, "Managed"))) return "unity-mono";
            if (Directory.Exists(Path.Combine(folder, "renpy")) || SafeFiles(Path.Combine(folder, "game"), "*.rpa").Any()) return "renpy";
            if (File.Exists(Path.Combine(folder, "www", "js", "rpg_core.js")) || File.Exists(Path.Combine(folder, "js", "rmmz_core.js")) || File.Exists(Path.Combine(folder, "www", "js", "rmmz_core.js"))) return "rpgmaker";
            if (SafeFiles(folder, "*.pck").Any()) return "godot";
            if (Directory.Exists(Path.Combine(folder, "Engine")) || Directory.EnumerateDirectories(folder).Any(d => Directory.Exists(Path.Combine(d, "Content", "Paks")))) return "unreal";
            return "other";
        }

        public static (string name, string version) DetectLoader(string folder)
        {
            foreach (var (name, path) in new[] { ("BepInEx", "BepInEx/core/BepInEx.dll"), ("BepInEx", "BepInEx/core/BepInEx.Core.dll"), ("MelonLoader", "MelonLoader/MelonLoader.dll"), ("MelonLoader", "MelonLoader/net6/MelonLoader.dll"), ("MelonLoader", "MelonLoader/net35/MelonLoader.dll") })
            {
                var f = Path.Combine(folder, path);
                if (File.Exists(f)) return (name, AssemblyVersionOf(f) ?? FileVersion(f));
            }
            return (null, null);
        }

        /// <summary>What the mod's own files need, read from them: .runtimeconfig.json files name the .NET they run on,
        /// .NET programs say which .NET Framework they were made for. Mods that run inside a game's own runtime
        /// (BepInEx, MelonLoader plugins) need nothing extra, so only programs and runtimeconfigs count.</summary>
        public static List<ModRequire> SuggestRequirements(ModGameInfo g, IEnumerable<string> modFilesInGame)
        {
            var list = new List<ModRequire>();
            if (g.Loader != null)
                list.Add(new ModRequire { Kind = "loader", Name = g.Loader, Version = ShortVersion(g.LoaderVersion), Check = g.Loader == "BepInEx" ? (File.Exists(Path.Combine(g.Folder, "BepInEx/core/BepInEx.dll")) ? "BepInEx/core/BepInEx.dll" : "BepInEx/core/BepInEx.Core.dll") : "MelonLoader" });
            foreach (var rel in modFilesInGame)
            {
                var f = Path.Combine(g.Folder, rel);
                try
                {
                    if (f.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(f));
                        var opts = doc.RootElement.GetProperty("runtimeOptions");
                        var fws = new List<JsonElement>();
                        if (opts.TryGetProperty("framework", out var one)) fws.Add(one);
                        if (opts.TryGetProperty("frameworks", out var many)) fws.AddRange(many.EnumerateArray());
                        foreach (var fw in fws)
                        {
                            var name = fw.GetProperty("name").GetString();
                            var ver = ShortVersion(fw.GetProperty("version").GetString());
                            var runtime = name == "Microsoft.WindowsDesktop.App" ? "desktop" : name == "Microsoft.AspNetCore.App" ? "aspnet" : "core";
                            list.Add(new ModRequire { Kind = "dotnet", Runtime = runtime, Version = ver, Arch = "x64" });
                        }
                    }
                    else if (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var tf = TargetFramework(f);
                        var m = tf == null ? null : Regex.Match(tf, @"^\.NETFramework,Version=v(\d+\.\d+(\.\d+)?)");
                        if (m != null && m.Success && Version.Parse(m.Groups[1].Value) >= new Version(4, 5))
                            list.Add(new ModRequire { Kind = "dotnet-framework", Version = m.Groups[1].Value });
                    }
                }
                catch { }
            }
            if (modFilesInGame.Any(r => r.Replace('\\', '/').StartsWith("Edi/", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(r).Equals("EdiConfig.json", StringComparison.OrdinalIgnoreCase)))
                list.Add(new ModRequire { Kind = "tool", Name = "edi" });
            if (modFilesInGame.Any(r => Path.GetFileName(r).Equals("CubiLink.dll", StringComparison.OrdinalIgnoreCase)))
                list.Add(new ModRequire { Kind = "tool", Name = "cubilink" });
            // One of each (the highest version asked for).
            return list.GroupBy(r => (r.Kind, r.Name, r.Runtime, r.Arch))
                       .Select(grp => grp.OrderByDescending(r => TryVersion(r.Version)).First()).ToList();
        }

        /// <summary>For a mod .zip: matches each file inside it to where the same file sits in the modder's working
        /// game folder, and turns that into placement rules (one per folder where possible).</summary>
        public static List<ModFileRule> RulesFromZip(string zipPath, long fileId, string gameFolder, out List<string> notFound) => RulesFromZip(zipPath, fileId, gameFolder, out notFound, out _);

        public static List<ModFileRule> RulesFromZip(string zipPath, long fileId, string gameFolder, out List<string> notFound, out List<string> matchedInGame)
        {
            notFound = new List<string>();
            matchedInGame = new List<string>();
            var index = IndexGame(gameFolder);
            var map = new List<(string zipDir, string gameDir, string entry)>();
            using (var zip = ZipFile.OpenRead(zipPath))
                foreach (var e in zip.Entries.Where(e => e.Length > 0 || !e.FullName.EndsWith("/")))
                {
                    if (e.FullName.EndsWith("/")) continue;
                    var name = e.Name;
                    var hits = index.TryGetValue(name, out var h) ? h : new List<(string rel, long size)>();
                    var pick = hits.Where(x => x.size == e.Length).ToList();
                    if (pick.Count != 1) pick = hits.Count == 1 ? hits : pick.Count > 1 ? pick : new();
                    // Several same-named files of the same size: the one whose folder ends like the zip's folder.
                    var zipDir = Path.GetDirectoryName(e.FullName.Replace('\\', '/'))?.Replace('\\', '/') ?? "";
                    var best = pick.OrderByDescending(x => CommonTail(Path.GetDirectoryName(x.rel)?.Replace('\\', '/') ?? "", zipDir)).FirstOrDefault();
                    if (best.rel == null) { notFound.Add(e.FullName); continue; }
                    map.Add((zipDir, Path.GetDirectoryName(best.rel)?.Replace('\\', '/') ?? "", e.FullName.Replace('\\', '/')));
                    matchedInGame.Add(best.rel);
                }

            // A zip folder that always lands in the same game folder becomes one rule "zipDir/*".
            var rules = new List<ModFileRule>();
            foreach (var grp in map.GroupBy(m => m.zipDir))
            {
                var targets = grp.Select(m => m.gameDir).Distinct().ToList();
                if (targets.Count == 1)
                    rules.Add(new ModFileRule { File = fileId, From = (grp.Key.Length == 0 ? "" : grp.Key + "/") + "*", To = Slash(targets[0]), Mode = "replace" });
                else
                    rules.AddRange(grp.Select(m => new ModFileRule { File = fileId, From = m.entry, To = Slash(m.gameDir), Mode = "replace" }));
            }
            foreach (var r in rules) r.Mode = DefaultMode(r.From);
            return rules;
        }

        /// <summary>For a single uploaded file: where the same file sits in the working game folder.</summary>
        public static ModFileRule RuleForFile(string fileName, long size, long fileId, string gameFolder)
        {
            var index = IndexGame(gameFolder);
            if (!index.TryGetValue(fileName, out var hits) || hits.Count == 0) return null;
            var best = hits.FirstOrDefault(h => h.size == size);
            if (best.rel == null) best = hits[0];
            return new ModFileRule { File = fileId, To = Slash(Path.GetDirectoryName(best.rel)?.Replace('\\', '/') ?? ""), Mode = DefaultMode(fileName) };
        }

        /// <summary>Settings files keep the player's own values by default; everything else is replaced with a backup.</summary>
        public static string DefaultMode(string name)
        {
            var ext = Path.GetExtension(name ?? "").ToLowerInvariant();
            return ext is ".cfg" or ".ini" ? "merge-settings" : "replace";
        }

        static Dictionary<string, List<(string rel, long size)>> IndexGame(string folder)
        {
            var index = new Dictionary<string, List<(string, long)>>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            stack.Push(folder);
            var seen = 0;
            while (stack.Count > 0 && seen < 200_000)
            {
                var d = stack.Pop();
                foreach (var f in SafeFiles(d, "*"))
                {
                    seen++;
                    try
                    {
                        var name = Path.GetFileName(f);
                        if (!index.TryGetValue(name, out var l)) index[name] = l = new();
                        l.Add((Path.GetRelativePath(folder, f).Replace('\\', '/'), new FileInfo(f).Length));
                    }
                    catch { }
                }
                try { foreach (var sub in Directory.EnumerateDirectories(d)) stack.Push(sub); } catch { }
            }
            return index;
        }

        static int CommonTail(string a, string b)
        {
            var x = a.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var y = b.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var n = 0;
            while (n < x.Length && n < y.Length && string.Equals(x[^(n + 1)], y[^(n + 1)], StringComparison.OrdinalIgnoreCase)) n++;
            return n;
        }

        static string Slash(string dir) => string.IsNullOrEmpty(dir) ? "" : dir.TrimEnd('/') + "/";

        static string AssemblyVersionOf(string dll)
        {
            try
            {
                using var s = File.OpenRead(dll);
                using var pe = new PEReader(s);
                if (!pe.HasMetadata) return null;
                var v = pe.GetMetadataReader().GetAssemblyDefinition().Version;
                return v.ToString();
            }
            catch { return null; }
        }

        /// <summary>The TargetFramework attribute of a .NET program or library, like ".NETFramework,Version=v4.7.2".</summary>
        public static string TargetFramework(string file)
        {
            try
            {
                using var s = File.OpenRead(file);
                using var pe = new PEReader(s);
                if (!pe.HasMetadata) return null;
                var md = pe.GetMetadataReader();
                foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
                {
                    var a = md.GetCustomAttribute(h);
                    if (a.Constructor.Kind != HandleKind.MemberReference) continue;
                    var ctor = md.GetMemberReference((MemberReferenceHandle)a.Constructor);
                    if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
                    var type = md.GetTypeReference((TypeReferenceHandle)ctor.Parent);
                    if (md.GetString(type.Name) != "TargetFrameworkAttribute") continue;
                    var blob = md.GetBlobReader(a.Value);
                    blob.ReadUInt16(); // prolog
                    return blob.ReadSerializedString();
                }
            }
            catch { }
            return null;
        }

        static string ShortVersion(string v)
        {
            if (v == null) return null;
            var m = Regex.Match(v, @"^(\d+)\.(\d+)");
            return m.Success ? m.Value : v;
        }

        public static Version TryVersion(string v) => Version.TryParse(Regex.Match(v ?? "", @"^\d+(\.\d+){0,3}").Value, out var x) ? (x.Minor < 0 ? new Version(x.Major, 0) : x) : new Version(0, 0);

        internal static IEnumerable<string> SafeFiles(string d, string pattern)
        {
            try { return Directory.Exists(d) ? Directory.EnumerateFiles(d, pattern).ToList() : Enumerable.Empty<string>(); }
            catch { return Enumerable.Empty<string>(); }
        }
    }

    /// <summary>Checks a player's game and PC against the modder's settings. Reads only: never installs or runs anything.</summary>
    public static class ModCheck
    {
        public static (bool ok, string message) CheckGame(ModConfig c, string gameFolder)
        {
            var exe = Path.Combine(gameFolder, c.Game.Exe.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(exe))
                return (false, $"This folder does not have {c.Game.Exe}. Pick the folder the game's program is in.");
            if (c.Game.VersionRule == "any" || c.Game.Versions.Count == 0) return (true, "Works with any version of the game.");
            var fi = new FileInfo(exe);
            string sha = null;
            var found = ModScan.FileVersion(exe);
            foreach (var v in c.Game.Versions)
            {
                if (v.ExeSha256 != null)
                {
                    sha ??= ModScan.Sha256(exe);
                    if (string.Equals(v.ExeSha256, sha, StringComparison.OrdinalIgnoreCase)) return (true, $"Your game is version {v.Name}, which this mod is made for.");
                }
                else if (v.ExeSize == null || v.ExeSize == fi.Length)
                    if (v.ExeVersion != null && v.ExeVersion == found) return (true, $"Your game is version {v.Name}, which this mod is made for.");
            }
            var wanted = string.Join(", ", c.Game.Versions.Select(v => v.Name));
            if (c.Game.VersionRule == "at-least" && found != null && c.Game.Versions.Any(v => v.ExeVersion != null && ModScan.TryVersion(found) >= ModScan.TryVersion(v.ExeVersion)))
                return (true, $"Your game is version {found}, which is newer than {wanted}. The modder says newer versions work.");
            return (false, $"This mod is made for game version {wanted}. Your copy {(found != null ? "says " + found : "is a different version")}. It may not work.");
        }

        public static List<ModCheckResult> CheckRequirements(ModConfig c, string gameFolder)
        {
            var list = new List<ModCheckResult>();
            foreach (var r in c.Requires)
            {
                var res = new ModCheckResult { Require = r };
                try
                {
                    switch (r.Kind)
                    {
                        case "dotnet": DotNet(r, res); break;
                        case "dotnet-framework": DotNetFramework(r, res); break;
                        case "vcredist": VcRedist(r, res); break;
                        case "loader": Loader(r, gameFolder, res); break;
                        case "file":
                            res.Ok = r.Check != null && (File.Exists(Path.Combine(gameFolder, r.Check)) || Directory.Exists(Path.Combine(gameFolder, r.Check)));
                            res.Found = res.Ok ? "Found." : "Not found in the game folder.";
                            res.Fix = r.Note ?? $"The mod needs {r.Check} in the game folder.";
                            break;
                        case "tool":
                            res.Ok = true; // the Game tools page sets these up after installing
                            res.Found = "The Helper sets this up on the Game tools page.";
                            break;
                        default:
                            res.Ok = r.Check == null || File.Exists(Path.Combine(gameFolder, r.Check)) || Directory.Exists(Path.Combine(gameFolder, r.Check));
                            res.Found = r.Check == null ? "The Helper can't check this one. Please check it yourself." : res.Ok ? "Found." : "Not found.";
                            res.Fix = r.Note;
                            break;
                    }
                }
                catch (Exception e) { res.Ok = false; res.Found = "Could not check: " + e.Message; }
                if (!res.Ok && res.Link == null && r.Link != null) { res.Link = r.Link; res.LinkFromModder = true; }
                list.Add(res);
            }
            return list;
        }

        // .NET (5 and newer): the shared runtime folders, like C:\Program Files\dotnet\shared\Microsoft.NETCore.App\8.0.11
        static void DotNet(ModRequire r, ModCheckResult res)
        {
            var name = r.Runtime == "desktop" ? "Microsoft.WindowsDesktop.App" : r.Runtime == "aspnet" ? "Microsoft.AspNetCore.App" : "Microsoft.NETCore.App";
            var pf = r.Arch == "x86" ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var dir = Path.Combine(pf, "dotnet", "shared", name);
            var want = ModScan.TryVersion(r.Version);
            var have = Directory.Exists(dir) ? Directory.GetDirectories(dir).Select(Path.GetFileName).Select(ModScan.TryVersion).ToList() : new List<Version>();
            // Same major version, same or newer minor (that is what .NET itself accepts by default).
            var ok = have.Where(v => v.Major == want.Major && v >= want).OrderByDescending(v => v).FirstOrDefault();
            res.Ok = ok != null;
            res.Found = ok != null ? $"Found {ok}." : have.Count > 0 ? "Found other versions: " + string.Join(", ", have.OrderBy(v => v)) + "." : "Not installed.";
            res.Fix = $"Install the {r.Describe()} from Microsoft, then check again.";
            res.Link = $"https://dotnet.microsoft.com/download/dotnet/{want.Major}.{Math.Max(0, want.Minor)}";
        }

        // .NET Framework 4.x: the "Release" number in the registry.
        static readonly (int release, string version)[] Frameworks =
        {
            (378389, "4.5"), (378675, "4.5.1"), (379893, "4.5.2"), (393295, "4.6"), (394254, "4.6.1"), (394802, "4.6.2"),
            (460798, "4.7"), (461308, "4.7.1"), (461808, "4.7.2"), (528040, "4.8"), (533320, "4.8.1"),
        };

        static void DotNetFramework(ModRequire r, ModCheckResult res)
        {
            var release = 0;
            if (OperatingSystem.IsWindows())
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                    release = k?.GetValue("Release") is int i ? i : 0;
            var have = Frameworks.Where(f => release >= f.release).Select(f => f.version).LastOrDefault();
            var need = Frameworks.FirstOrDefault(f => f.version == r.Version).release;
            res.Ok = release > 0 && release >= (need == 0 ? Frameworks.First().release : need);
            res.Found = have != null ? $"Found .NET Framework {have}." : "Not installed.";
            res.Fix = $"Install .NET Framework {r.Version} (or 4.8.1) from Microsoft, then check again.";
            res.Link = "https://dotnet.microsoft.com/download/dotnet-framework";
        }

        // Visual C++ 2015-2022: HKLM\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\<arch>
        static void VcRedist(ModRequire r, ModCheckResult res)
        {
            var arch = r.Arch == "x86" ? "x86" : r.Arch == "arm64" ? "arm64" : "x64";
            string version = null;
            if (OperatingSystem.IsWindows())
                foreach (var path in new[] { $@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\{arch}", $@"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\{arch}" })
                    using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path))
                        if (k?.GetValue("Installed") is int i && i == 1) { version = k.GetValue("Version") as string ?? "installed"; break; }
            res.Ok = version != null;
            res.Found = version != null ? $"Found {version.TrimStart('v')}." : "Not installed.";
            res.Fix = $"Install the Visual C++ Redistributable ({arch}) from Microsoft, then check again.";
            res.Link = $"https://aka.ms/vs/17/release/vc_redist.{arch}.exe";
        }

        static void Loader(ModRequire r, string gameFolder, ModCheckResult res)
        {
            var (name, version) = ModScan.DetectLoader(gameFolder);
            var sameName = name != null && string.Equals(name, r.Name, StringComparison.OrdinalIgnoreCase);
            var newEnough = r.Version == null || (version != null && ModScan.TryVersion(version) >= ModScan.TryVersion(r.Version));
            res.Ok = sameName && newEnough;
            res.Found = name == null ? "Not in this game yet." : $"Found {name} {version}.";
            res.Fix = $"{r.Name} {r.Version} needs to be in the game folder first.";
            res.Link = r.Name?.ToLowerInvariant() switch
            {
                "bepinex" => "https://github.com/BepInEx/BepInEx/releases",
                "melonloader" => "https://github.com/LavaGang/MelonLoader/releases",
                _ => null,
            };
        }
    }
}
