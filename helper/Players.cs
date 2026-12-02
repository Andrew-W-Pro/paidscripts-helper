// The players the helper knows, and how it sets each one up.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Paidscripts.Helper
{
    public enum PlayerKind { Plugin, Drive, AnyDrive, Handy, NotYet, Ask }

    public sealed class PlayerInfo
    {
        public string Name { get; init; }
        public PlayerKind Kind { get; init; }
        public bool Supported => Kind != PlayerKind.NotYet;
        public string About { get; init; }
        /// <summary>For drive players: the program's file names, for "Find it for me".</summary>
        public string[] Exes { get; init; } = Array.Empty<string>();
        /// <summary>For drive players: what to do in the player once the drive is ready. {0} is the drive, like P:\.</summary>
        public string HowTo { get; init; }
    }

    public static class Players
    {
        public static readonly List<PlayerInfo> All = new()
        {
            new() { Name = "MultiFunPlayer", Kind = PlayerKind.Plugin,
                About = "Plays locked scripts through the Paidscripts plugin, every axis, from memory. Also the way to go for VR: MultiFunPlayer on your PC can follow HereSphere, DeoVR and other players on a headset." },
            new() { Name = "XTPlayer", Kind = PlayerKind.Drive, Exes = new[] { "XTPlayer.exe", "xtplayer.exe" },
                About = "Plays your locked scripts from the Paidscripts drive. The drive shows your video folders, with each video's scripts right next to it, and only XTPlayer (and the other players you allow) can read them.",
                HowTo = "In XTPlayer, open Settings > Library and add your folders from the Paidscripts drive ({0}) as library paths. Play videos from there, and the scripts load like any other." },
            new() { Name = "ScriptPlayer", Kind = PlayerKind.Drive, Exes = new[] { "ScriptPlayer.exe" },
                About = "Plays your locked scripts from the Paidscripts drive, the same way as XTPlayer.",
                HowTo = "In ScriptPlayer, open your videos from the Paidscripts drive ({0}). ScriptPlayer finds the script next to each video by itself." },
            new() { Name = "Stash", Kind = PlayerKind.Drive, Exes = new[] { "stash-win.exe", "stash.exe" },
                About = "Stash can read your locked scripts from the Paidscripts drive and play them with its interactive feature (for example on the Handy).",
                HowTo = "In Stash, open Settings > Library and add your folders from the Paidscripts drive ({0}), then run a scan. Stash finds each script next to its video. The helper needs to be running while Stash uses the drive." },
            new() { Name = "Another player", Kind = PlayerKind.AnyDrive,
                About = "Any other player that looks for a .funscript next to the video can use the Paidscripts drive. Pick its program and the helper lets it read scripts on the drive. Please do not pick script editors or file tools: anything you allow can read open scripts.",
                HowTo = "In the player, open your videos from the Paidscripts drive ({0})." },
            new() { Name = "OpenFunscripter", Kind = PlayerKind.NotYet,
                About = "Not supported on purpose: an editor can save open copies of scripts. Scripts that are unlocked for good, or ones you made yourself, work in it as normal files." },
            new() { Name = "HereSphere or DeoVR on the headset only", Kind = PlayerKind.NotYet,
                About = "Players running on the headset on their own (without a PC) need those apps to add support using the open format. For now, run MultiFunPlayer on your PC and connect it to the headset." },
            new() { Name = "The Handy (online sync)", Kind = PlayerKind.Handy,
                About = "Play a video right here in the helper and your Handy follows it over Wi-Fi, using the Handy's own online sync. No other player needed. (MultiFunPlayer and Stash can also drive the Handy, if you use those.)" },
            new() { Name = "Your player is not here?", Kind = PlayerKind.Ask,
                About = "Ask for it. Everyone sees what people asked for and can vote, so the most wanted players get added first. When one is added, it shows ADDED." },
        };

        /// <summary>Looks for a program: a running copy first, then the usual places.</summary>
        public static string Find(params string[] exeNames)
        {
            foreach (var name in exeNames)
                try
                {
                    foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
                        try { if (p.MainModule?.FileName is string f && File.Exists(f)) return f; } catch { }
                }
                catch { }

            string Env(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
            var home = Env(Environment.SpecialFolder.UserProfile);
            var roots = new List<string>
            {
                Path.Combine(Env(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                Path.Combine(home, "Downloads"), Env(Environment.SpecialFolder.Desktop), Env(Environment.SpecialFolder.MyDocuments),
                Env(Environment.SpecialFolder.ProgramFiles), Env(Environment.SpecialFolder.ProgramFilesX86), home,
            };
            foreach (var d in DriveInfo.GetDrives())
                try { if (d.DriveType == DriveType.Fixed && d.IsReady) roots.Add(d.RootDirectory.FullName); } catch { }

            foreach (var root in roots.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var hit = Search(root, 3, exeNames);
                if (hit != null) return hit;
            }
            return null;
        }

        static string Search(string folder, int depth, string[] exeNames)
        {
            try
            {
                foreach (var n in exeNames)
                {
                    var exe = Path.Combine(folder, n);
                    if (File.Exists(exe)) return exe;
                }
                if (depth == 0) return null;
                foreach (var sub in Directory.EnumerateDirectories(folder))
                {
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith(".") || name.StartsWith("$") || name.Equals("Windows", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || name.Equals("AppData", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if ((File.GetAttributes(sub) & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) continue;
                    var hit = Search(sub, depth - 1, exeNames);
                    if (hit != null) return hit;
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>Finding MultiFunPlayer and putting the plugin in its Plugins folder.</summary>
    public static class MultiFunPlayer
    {
        public const string PluginFile = "Paidscripts.cs";

        public static string EmbeddedPlugin()
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(PluginFile)
                ?? throw new InvalidOperationException("The plugin is missing from this helper build.");
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }

        public static int VersionOf(string pluginText)
        {
            var m = Regex.Match(pluginText ?? "", @"plugin-version:\s*(\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        public static string PluginsFolder(string exePath) => Path.Combine(Path.GetDirectoryName(exePath), "Plugins");
        public static string InstalledPluginPath(string exePath) => Path.Combine(PluginsFolder(exePath), PluginFile);

        /// <summary>0 = not set up, otherwise the version that is there.</summary>
        public static int InstalledVersion(string exePath)
        {
            var p = InstalledPluginPath(exePath);
            return File.Exists(p) ? Math.Max(1, VersionOf(File.ReadAllText(p))) : 0;
        }

        public static void Install(string exePath)
        {
            Directory.CreateDirectory(PluginsFolder(exePath));
            // MultiFunPlayer only notices plugin files that are added, removed or renamed (not changed),
            // so write the new one beside it, remove the old one, then rename the new one into place.
            // That way an open MultiFunPlayer loads the new plugin by itself.
            var path = InstalledPluginPath(exePath);
            var temp = path + ".new";
            File.WriteAllText(temp, EmbeddedPlugin());
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        public static void Remove(string exePath)
        {
            var p = InstalledPluginPath(exePath);
            if (File.Exists(p)) File.Delete(p);
            var cfg = Path.Combine(PluginsFolder(exePath), "Paidscripts.config.json");
            if (File.Exists(cfg)) File.Delete(cfg);
        }

        public static bool IsRunning() => Process.GetProcessesByName("MultiFunPlayer").Length > 0;

        /// <summary>Looks for MultiFunPlayer.exe.</summary>
        public static string Find() => Players.Find("MultiFunPlayer.exe");
    }
}
