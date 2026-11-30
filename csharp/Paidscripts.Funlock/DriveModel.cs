// What the Paidscripts drive shows, kept apart from the Windows file system code so it can be tested anywhere.
//
// The drive shows the user's video folders as they are (read only), and next to every video that has a
// locked script it adds normal looking script files: "Video.funscript" for the stroke and, for every axis
// files, "Video.pitch.funscript" and so on. Those files exist only in memory. They are made when a player
// opens them, and only approved players may read them (the Windows side checks that).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Paidscripts.Funlock
{
    public sealed class DriveEntry
    {
        public string Name { get; init; }
        public bool IsDirectory { get; init; }
        public long Size { get; init; }
        public DateTime Created { get; init; }
        public DateTime Written { get; init; }
        /// <summary>The real file or folder behind it. Null for the drive's top and for script files made in memory.</summary>
        public string RealPath { get; init; }
        /// <summary>For a script made in memory: the locked file, and the axis ("main" is the stroke).</summary>
        public string LockedPath { get; init; }
        public string Axis { get; init; }
        public bool IsScript => LockedPath != null;
        public bool IsMainScript => LockedPath != null && Axis == "main";
    }

    public sealed class DriveModel
    {
        public static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".m4v", ".mkv", ".webm", ".avi", ".wmv", ".mov", ".mpg", ".mpeg", ".flv", ".ts", ".m2ts", ".3gp",
            ".mp3", ".m4a", ".wav", ".ogg", ".flac", ".aac",
        };

        readonly PlayerData _data;
        readonly Func<SharedSettings> _settings;
        readonly object _gate = new();
        readonly Dictionary<string, (DateTime made, List<DriveEntry> scripts)> _scriptsIn = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
        static readonly DateTime Started = DateTime.UtcNow;

        public DriveModel(PlayerData data, Func<SharedSettings> settings)
        {
            _data = data;
            _settings = settings;
        }

        /// <summary>The folders at the top of the drive: (name shown, real folder).</summary>
        public List<(string name, string path)> Roots()
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roots = new List<(string, string)>();
            foreach (var f in _settings().DriveFolders ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(f) || !Directory.Exists(f)) continue;
                var baseName = Path.GetFileName(f.TrimEnd('\\', '/'));
                if (string.IsNullOrEmpty(baseName)) baseName = "Drive " + f.TrimEnd('\\', '/', ':');
                var name = baseName;
                for (var n = 2; !used.Add(name); n++) name = $"{baseName} ({n})";
                roots.Add((name, f));
            }
            return roots;
        }

        static string[] Parts(string path) => (path ?? "").Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

        /// <summary>The entry at a drive path like \Videos\Sub\Clip.funscript, or null.</summary>
        public DriveEntry Find(string path)
        {
            var parts = Parts(path);
            if (parts.Length == 0) return new DriveEntry { Name = "", IsDirectory = true, Created = Started, Written = Started };
            var root = Roots().FirstOrDefault(r => string.Equals(r.name, parts[0], StringComparison.OrdinalIgnoreCase));
            if (root.path == null) return null;
            if (parts.Length == 1) return Real(root.path, root.name);
            if (parts.Any(p => p == ".." || p == ".")) return null;
            var real = Path.Combine(new[] { root.path }.Concat(parts.Skip(1)).ToArray());
            var hit = Real(real, parts[^1]);
            if (hit != null) return hit;
            var dir = Path.GetDirectoryName(real);
            return ScriptsIn(dir, false).FirstOrDefault(e => string.Equals(e.Name, parts[^1], StringComparison.OrdinalIgnoreCase))
                ?? ScriptsIn(dir, true).FirstOrDefault(e => string.Equals(e.Name, parts[^1], StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Everything in a drive folder: the real files and folders, plus scripts made in memory.</summary>
        public List<DriveEntry> List(string path)
        {
            var parts = Parts(path);
            if (parts.Length == 0)
                return Roots().Select(r => Real(r.path, r.name)).Where(e => e != null).ToList();
            var dir = Find(path);
            if (dir == null || !dir.IsDirectory || dir.RealPath == null) return new List<DriveEntry>();
            var list = new List<DriveEntry>();
            try
            {
                foreach (var info in new DirectoryInfo(dir.RealPath).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden }))
                {
                    var e = Real(info.FullName, info.Name);
                    if (e != null) list.Add(e);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            var taken = new HashSet<string>(list.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            list.AddRange(ScriptsIn(dir.RealPath, true).Where(e => !taken.Contains(e.Name)));
            return list;
        }

        static DriveEntry Real(string path, string name)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    var d = new DirectoryInfo(path);
                    return new DriveEntry { Name = name, IsDirectory = true, RealPath = d.FullName, Created = d.CreationTimeUtc, Written = d.LastWriteTimeUtc };
                }
                if (File.Exists(path))
                {
                    var f = new FileInfo(path);
                    // Locked files are left out: players do not need them, and it keeps the drive tidy.
                    if (f.Name.EndsWith(LockedFile.Extension, StringComparison.OrdinalIgnoreCase)) return null;
                    return new DriveEntry { Name = name, RealPath = f.FullName, Size = f.Length, Created = f.CreationTimeUtc, Written = f.LastWriteTimeUtc };
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return null;
        }

        /// <summary>The scripts made in memory for the videos in one real folder.</summary>
        List<DriveEntry> ScriptsIn(string realDir, bool fresh)
        {
            lock (_gate)
                if (_scriptsIn.TryGetValue(realDir, out var hit) && (DateTime.UtcNow - hit.made).TotalSeconds < (fresh ? 3 : 60))
                    return hit.scripts;
            var scripts = new List<DriveEntry>();
            try
            {
                var settings = _settings();
                foreach (var video in Directory.EnumerateFiles(realDir))
                {
                    if (!MediaExtensions.Contains(Path.GetExtension(video))) continue;
                    var locked = _data.FindForVideo(Path.GetFileName(video), realDir, settings.ScriptFolders);
                    if (locked == null) continue;
                    var stem = Path.GetFileNameWithoutExtension(video);
                    var lf = new FileInfo(locked);
                    UnlockedScript open;
                    try { open = _data.Open(locked); }
                    catch (LockError) { continue; } // no license here: nothing to show
                    foreach (var axis in open.Axes.Keys)
                    {
                        var name = axis == "main" ? stem + ".funscript" : $"{stem}.{axis}.funscript";
                        scripts.Add(new DriveEntry
                        {
                            Name = name, LockedPath = locked, Axis = axis, Size = SizeOf(locked, lf.LastWriteTimeUtc, axis, open),
                            Created = lf.CreationTimeUtc, Written = lf.LastWriteTimeUtc,
                        });
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            lock (_gate) _scriptsIn[realDir] = (DateTime.UtcNow, scripts);
            return scripts;
        }

        long SizeOf(string locked, DateTime written, string axis, UnlockedScript open)
        {
            var key = $"{locked}|{written.Ticks}|{axis}";
            lock (_gate)
                if (_sizes.TryGetValue(key, out var n)) return n;
            var size = Encoding.UTF8.GetByteCount(open.Axes[axis]);
            lock (_gate) _sizes[key] = size;
            return size;
        }

        /// <summary>The script's text for a player, unlocked in memory. The caller clears it when done.</summary>
        public byte[] Content(DriveEntry e)
        {
            if (!e.IsScript) throw new InvalidOperationException("Not a script.");
            return Encoding.UTF8.GetBytes(_data.Open(e.LockedPath).Axes[e.Axis]);
        }

        /// <summary>Forget what was looked up (after a sync or a settings change).</summary>
        public void Forget()
        {
            lock (_gate) { _scriptsIn.Clear(); _sizes.Clear(); }
        }
    }
}
