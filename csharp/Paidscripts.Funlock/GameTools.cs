// Game tools: one shared copy of EDI (and the newest CubiLink) for every modded game.
//
// EDI: game mods only talk to EDI at http://localhost:5000, so a game does not need its own 220 MB Edi.exe.
// EDI 1.0.4 keeps a game list in %LOCALAPPDATA%\Edi\UserConfig.json ("Games": {SelectedGameinfo, GamesInfo:[{Name, Path}]},
// Path = the game's EdiConfig.json, whose Gallery is found next to it). EDI also reads ".\EdiConfig.json" from the
// folder it starts in, so a shortcut in the game's Edi folder that starts the shared Edi.exe there works on any version.
// Device settings (Handy key, OSR, multi-axis...) live in UserConfig.json and are shared by every game.
//
// CubiLink: a BepInEx plugin inside each game (BepInEx\plugins\CubiLink.dll, settings in BepInEx\config\CubiLink.cfg).
// It cannot be shared, so the tools folder keeps the newest dll and the device settings, and fills them into each game.
//
// Rules: show every step and ask first, back up every file that is replaced or removed, never run a program,
// change nothing else in a settings file. Every change is logged so it can be undone.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Paidscripts.Funlock
{
    /// <summary>What the helper found in one game folder.</summary>
    public sealed class GameScan
    {
        public string Folder, Name;
        /// <summary>The folder is a copy of EDI itself (Edi.exe and no game), like a downloaded EDI update.</summary>
        public bool IsEdiOnly;
        // EDI
        public string EdiConfig, EdiDir, EdiExe;
        public Version EdiVersion;
        public long EdiBytes;
        public bool HasEdiMod;
        public bool HasShortcut;
        // CubiLink
        public string CubiDll, CubiCfg, CubiBridge;
        public Version CubiVersion;

        public bool HasEdi => EdiConfig != null || EdiExe != null;
        public bool HasCubi => CubiDll != null;
        public bool IsGame => HasEdi || HasCubi || HasEdiMod;
    }

    /// <summary>One change the helper can make, shown to the person before anything happens.</summary>
    public sealed class ToolStep
    {
        public string Id, Title, Detail;
        public bool On = true;
        public override string ToString() => Title;
    }

    /// <summary>A step that cannot be done yet, and why (shown as a note, nothing to tick).</summary>
    public sealed class ToolNote
    {
        public string Text;
        public bool Warn;
    }

    public sealed class ToolPlan
    {
        public GameScan Game;
        public List<ToolStep> Steps = new();
        public List<ToolNote> Notes = new();
    }

    public sealed class ToolChange
    {
        [JsonPropertyName("kind")] public string Kind { get; set; }      // wrote | removed
        [JsonPropertyName("path")] public string Path { get; set; }
        [JsonPropertyName("backup")] public string Backup { get; set; }  // copy of the file before (null: it did not exist / see sha)
        [JsonPropertyName("sha256")] public string Sha256 { get; set; }  // removed without a backup: a shared copy with this hash brings it back
    }

    public sealed class ToolLog
    {
        [JsonPropertyName("game")] public string Game { get; set; }
        [JsonPropertyName("when")] public DateTime When { get; set; }
        [JsonPropertyName("steps")] public List<string> Steps { get; set; } = new();
        [JsonPropertyName("changes")] public List<ToolChange> Changes { get; set; } = new();
        [JsonIgnore] public string File;
    }

    /// <summary>CubiLink device settings, saved once and filled into every game's CubiLink.cfg templates.</summary>
    public sealed class CubiDevices
    {
        [JsonPropertyName("OutputMode")] public int OutputMode { get; set; }
        [JsonPropertyName("SerialPort")] public string SerialPort { get; set; }
        [JsonPropertyName("UdpHost")] public string UdpHost { get; set; }
        [JsonPropertyName("UdpPort")] public int UdpPort { get; set; }
        [JsonPropertyName("IntifaceUrl")] public string IntifaceUrl { get; set; }
        [JsonPropertyName("AxisOutputs")] public JsonArray AxisOutputs { get; set; }
        [JsonPropertyName("from")] public string From { get; set; }

        public string Describe() => (OutputMode switch { 1 => $"UDP {UdpHost}:{UdpPort}", 2 => $"Intiface {IntifaceUrl}", _ => $"Serial {SerialPort}" });
    }

    public sealed class GameTools
    {
        public const string EdiShortcutName = "Open EDI.lnk";
        public static readonly Version EdiGameList = new(1, 0, 4);
        static readonly string[] EdiProgram = { "Edi.exe", "Edi.pdb", "Edi.Core.pdb" };
        static readonly string[] EdiShared = { "Edi.exe", "Edi.pdb", "Edi.Core.pdb", "certificate.pfx" };
        static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public string Root { get; }
        /// <summary>EDI's own settings file (the game list). Tests point it somewhere else.</summary>
        public string EdiUserConfig { get; set; } = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Edi", "UserConfig.json");
        /// <summary>Is EDI open right now? (Its game list is saved by EDI, so it must be closed while the helper adds a game.)</summary>
        public Func<bool> EdiRunning { get; set; } = () => { try { return Process.GetProcessesByName("Edi").Length > 0; } catch { return false; } };
        /// <summary>Makes a Windows shortcut (target, start in, file). Null where shortcuts can't be made.</summary>
        public Action<string, string, string> MakeShortcut { get; set; } = OperatingSystem.IsWindows() ? WindowsShortcut : null;

        public GameTools(string root)
        {
            Root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;
        }

        public static string DefaultRoot => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Paidscripts", "Tools");
        public string EdiFolder => System.IO.Path.Combine(Root, "EDI");
        public string SharedEdiExe => System.IO.Path.Combine(EdiFolder, "Edi.exe");
        public string CubiFolder => System.IO.Path.Combine(Root, "CubiLink");
        public string SharedCubiDll => System.IO.Path.Combine(CubiFolder, "CubiLink.dll");
        public string OlderFolder => System.IO.Path.Combine(Root, "Older");
        public string BackupFolder => System.IO.Path.Combine(Root, "Backups");
        public string LogFolder => System.IO.Path.Combine(Root, "Changes");
        string DevicesFile => System.IO.Path.Combine(CubiFolder, "devices.json");

        // ---------- versions ----------

        static readonly Dictionary<string, (long, DateTime, Version)> _verCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>EDI's version. Edi.exe is a .NET single-file bundle with no version resource, so read Edi.dll inside it.</summary>
        public static Version EdiVersionOf(string ediExe)
        {
            if (ediExe == null || !File.Exists(ediExe)) return null;
            var fi = new FileInfo(ediExe);
            lock (_verCache)
                if (_verCache.TryGetValue(ediExe, out var c) && c.Item1 == fi.Length && c.Item2 == fi.LastWriteTimeUtc) return c.Item3;
            Version v = null;
            try
            {
                var dll = BundledFile(ediExe, "Edi.dll");
                if (dll != null) v = AssemblyVersion(dll);
                else
                {
                    var beside = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ediExe), "Edi.dll");
                    if (File.Exists(beside)) v = AssemblyVersion(File.ReadAllBytes(beside));
                }
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is BadImageFormatException || e is UnauthorizedAccessException) { }
            lock (_verCache) _verCache[ediExe] = (fi.Length, fi.LastWriteTimeUtc, v);
            return v;
        }

        static readonly byte[] BundleSignature = Convert.FromHexString("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae");

        /// <summary>One file from a .NET single-file bundle, or null.</summary>
        public static byte[] BundledFile(string exe, string name)
        {
            using var fs = File.OpenRead(exe);
            var head = new byte[(int)Math.Min(fs.Length, 8 << 20)];
            fs.ReadExactly(head);
            var at = head.AsSpan().IndexOf(BundleSignature);
            if (at < 8) return null;
            var manifest = BitConverter.ToInt64(head, at - 8);
            if (manifest <= 0 || manifest >= fs.Length) return null;
            fs.Position = manifest;
            using var r = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            var major = r.ReadInt32(); r.ReadInt32();
            var count = r.ReadInt32();
            r.ReadString(); // bundle id
            if (major >= 2) r.ReadBytes(8 * 4 + 8);
            for (var i = 0; i < count; i++)
            {
                var off = r.ReadInt64(); var size = r.ReadInt64();
                var packed = major >= 6 ? r.ReadInt64() : 0;
                r.ReadByte();
                var n = r.ReadString();
                if (!n.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                fs.Position = off;
                var raw = new byte[packed > 0 ? packed : size];
                fs.ReadExactly(raw);
                if (packed == 0) return raw;
                using var ds = new DeflateStream(new MemoryStream(raw), CompressionMode.Decompress);
                var outp = new MemoryStream();
                ds.CopyTo(outp);
                return outp.ToArray();
            }
            return null;
        }

        static Version AssemblyVersion(byte[] dll)
        {
            using var pe = new PEReader(new MemoryStream(dll));
            return pe.GetMetadataReader().GetAssemblyDefinition().Version;
        }

        /// <summary>CubiLink's version, from its [BepInPlugin(guid, name, "3.0.0")] attribute (its assembly version is always 1.0.0.0).</summary>
        public static Version CubiVersionOf(string dll)
        {
            if (dll == null || !File.Exists(dll)) return null;
            try
            {
                using var pe = new PEReader(File.OpenRead(dll));
                var md = pe.GetMetadataReader();
                foreach (var h in md.CustomAttributes)
                {
                    var a = md.GetCustomAttribute(h);
                    if (a.Constructor.Kind != HandleKind.MemberReference) continue;
                    var parent = md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent;
                    if (parent.Kind != HandleKind.TypeReference) continue;
                    if (md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name) != "BepInPlugin") continue;
                    var b = md.GetBlobReader(a.Value);
                    if (b.ReadUInt16() != 1) continue;
                    b.ReadSerializedString(); b.ReadSerializedString();
                    if (Version.TryParse(b.ReadSerializedString(), out var v)) return v;
                }
            }
            catch (Exception e) when (e is IOException || e is BadImageFormatException || e is InvalidOperationException || e is UnauthorizedAccessException) { }
            return null;
        }

        static string Sha(string file)
        {
            using var s = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
        }

        public static string Size(long bytes) => bytes >= 1 << 20 ? $"{bytes / 1048576.0:0} MB" : bytes >= 1024 ? $"{bytes / 1024.0:0} KB" : $"{bytes} bytes";

        // ---------- finding games ----------

        /// <summary>Looks at one folder for EDI and CubiLink.</summary>
        public static GameScan Scan(string folder)
        {
            var g = new GameScan { Folder = System.IO.Path.GetFullPath(folder), Name = new DirectoryInfo(folder).Name };
            if (!Directory.Exists(folder)) return g;
            // EDI: EdiConfig.json (or Edi.exe) in the folder itself or in its "Edi" folder.
            foreach (var d in new[] { folder }.Concat(SafeDirs(folder).Where(x => string.Equals(System.IO.Path.GetFileName(x), "Edi", StringComparison.OrdinalIgnoreCase))))
            {
                var cfg = System.IO.Path.Combine(d, "EdiConfig.json");
                var exe = System.IO.Path.Combine(d, "Edi.exe");
                if (!File.Exists(cfg) && !File.Exists(exe)) continue;
                g.EdiDir = System.IO.Path.GetFullPath(d);
                g.EdiConfig = File.Exists(cfg) ? System.IO.Path.GetFullPath(cfg) : null;
                if (File.Exists(exe))
                {
                    g.EdiExe = System.IO.Path.GetFullPath(exe);
                    g.EdiVersion = EdiVersionOf(exe);
                    g.EdiBytes = EdiProgram.Select(f => System.IO.Path.Combine(d, f)).Where(File.Exists).Sum(f => new FileInfo(f).Length);
                }
                g.HasShortcut = File.Exists(System.IO.Path.Combine(d, EdiShortcutName));
                break;
            }
            var plugins = System.IO.Path.Combine(folder, "BepInEx", "plugins");
            if (Directory.Exists(plugins))
            {
                g.HasEdiMod = SafeFiles(plugins, "FunscriptMod.dll").Any();
                g.CubiDll = SafeFiles(plugins, "CubiLink.dll").FirstOrDefault();
                if (g.CubiDll != null)
                {
                    g.CubiVersion = CubiVersionOf(g.CubiDll);
                    g.CubiBridge = SafeFiles(plugins, "CubiLinkHandyBridge.exe").FirstOrDefault();
                    var cfg = System.IO.Path.Combine(folder, "BepInEx", "config", "CubiLink.cfg");
                    g.CubiCfg = File.Exists(cfg) ? cfg : null;
                }
            }
            // A folder with Edi.exe at its top and no game in it is a copy of EDI itself.
            if (g.EdiExe != null && SamePath(g.EdiDir, g.Folder) && !g.HasCubi && !g.HasEdiMod
                && !Directory.EnumerateFiles(folder, "*.exe").Any(f => !new[] { "Edi.exe", "UnityCrashHandler64.exe", "UnityCrashHandler32.exe" }.Contains(System.IO.Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)))
                g.IsEdiOnly = true;
            return g;
        }

        /// <summary>The folder itself if it is a game, otherwise the games one folder down.</summary>
        public static List<GameScan> FindGames(string folder)
        {
            var self = Scan(folder);
            if (self.IsGame) return new List<GameScan> { self };
            return SafeDirs(folder).Select(Scan).Where(g => g.IsGame).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        static IEnumerable<string> SafeDirs(string d)
        {
            try { return Directory.GetDirectories(d); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        static IEnumerable<string> SafeFiles(string d, string name)
        {
            try { return Directory.GetFiles(d, name, SearchOption.AllDirectories); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return Array.Empty<string>(); }
        }

        public static bool SamePath(string a, string b) =>
            a != null && b != null && string.Equals(System.IO.Path.GetFullPath(a).TrimEnd('\\', '/'), System.IO.Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

        // ---------- the shared copies ----------

        public Version SharedEdiVersion => EdiVersionOf(SharedEdiExe);
        public Version SharedCubiVersion => CubiVersionOf(SharedCubiDll);

        public long SpaceUsed(string folder)
        {
            try { return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return 0; }
        }

        /// <summary>Is EDI in the game list of EDI's own settings? Null when EDI has no settings file yet.</summary>
        public bool? InEdiList(string ediConfig)
        {
            if (ediConfig == null || !File.Exists(EdiUserConfig)) return null;
            try
            {
                var list = JsonNode.Parse(File.ReadAllText(EdiUserConfig))?["Games"]?["GamesInfo"] as JsonArray;
                return list != null && list.Any(n => SamePath((string)n?["Path"], ediConfig));
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is InvalidOperationException || e is ArgumentException) { return null; }
        }

        public CubiDevices LoadDevices()
        {
            try { return File.Exists(DevicesFile) ? JsonSerializer.Deserialize<CubiDevices>(File.ReadAllText(DevicesFile)) : null; }
            catch (Exception e) when (e is JsonException || e is IOException) { return null; }
        }

        /// <summary>Reads the device settings from a game's CubiLink.cfg (its selected template, or the first one).</summary>
        public static CubiDevices DevicesFrom(GameScan g)
        {
            var root = ReadCubiCfg(g?.CubiCfg, out _);
            if (root?["Templates"] is not JsonArray ts || ts.Count == 0) return null;
            var pick = (string)root["Global"]?["SelectedTemplateName"];
            var t = ts.FirstOrDefault(x => (string)x?["Name"] == pick) ?? ts[0];
            return new CubiDevices
            {
                OutputMode = (int?)t["OutputMode"] ?? 0,
                SerialPort = (string)t["SerialPort"],
                UdpHost = (string)t["UdpHost"],
                UdpPort = (int?)t["UdpPort"] ?? 7777,
                IntifaceUrl = (string)t["IntifaceUrl"],
                AxisOutputs = root["Global"]?["AxisOutputs"]?.DeepClone() as JsonArray,
                From = g.Name,
            };
        }

        public void SaveDevices(CubiDevices d)
        {
            Directory.CreateDirectory(CubiFolder);
            File.WriteAllText(DevicesFile, JsonSerializer.Serialize(d, Pretty), new UTF8Encoding(false));
        }

        /// <summary>CubiLink.cfg is JSON with format version 1 (CubiLink 3). Older ones are left alone.</summary>
        static JsonNode ReadCubiCfg(string path, out bool bom)
        {
            bom = false;
            if (path == null || !File.Exists(path)) return null;
            try
            {
                var bytes = File.ReadAllBytes(path);
                bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                var root = JsonNode.Parse(Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)));
                return (int?)root?["FormatVersion"] == 1 && root["Templates"] is JsonArray ? root : null;
            }
            catch (Exception e) when (e is JsonException || e is IOException || e is InvalidOperationException) { return null; }
        }

        static bool DevicesMatch(JsonNode root, CubiDevices d)
        {
            foreach (var t in root["Templates"].AsArray())
                if ((int?)t?["OutputMode"] != d.OutputMode || (string)t["SerialPort"] != d.SerialPort || (string)t["UdpHost"] != d.UdpHost
                    || (int?)t["UdpPort"] != d.UdpPort || (string)t["IntifaceUrl"] != d.IntifaceUrl) return false;
            if (d.AxisOutputs != null && !JsonNode.DeepEquals(root["Global"]?["AxisOutputs"], d.AxisOutputs)) return false;
            return true;
        }

        // ---------- planning ----------

        /// <summary>What the helper would do for this game. Nothing changes until Apply.</summary>
        public ToolPlan Plan(GameScan g)
        {
            var p = new ToolPlan { Game = g };
            if (g.HasEdi) PlanEdi(g, p);
            if (g.HasCubi) PlanCubi(g, p);
            if (!g.HasEdi && !g.HasCubi && g.HasEdiMod)
                p.Notes.Add(new ToolNote { Text = "This game has an EDI mod but no Edi folder with EdiConfig.json, so there is nothing to set up yet. Install the mod's Edi folder first.", Warn = true });
            return p;
        }

        // While planning several games at once: the shared versions once the earlier plans are done.
        Version _assumeEdi, _assumeCubi;

        /// <summary>Plans for several games at once. Games with the newest EDI and CubiLink go first, so their copy
        /// becomes the shared one and the other games are planned with it.</summary>
        public List<ToolPlan> PlanAll(IEnumerable<GameScan> games)
        {
            var order = games.OrderByDescending(g => g.IsEdiOnly).ThenByDescending(g => g.EdiVersion ?? new Version()).ThenByDescending(g => g.CubiVersion ?? new Version()).ToList();
            var plans = new List<ToolPlan>();
            try
            {
                foreach (var g in order)
                {
                    var p = Plan(g);
                    if (p.Steps.Any(s => s.Id == "edi-share")) _assumeEdi = g.EdiVersion;
                    if (p.Steps.Any(s => s.Id == "cubi-share")) _assumeCubi = g.CubiVersion;
                    plans.Add(p);
                }
            }
            finally { _assumeEdi = _assumeCubi = null; }
            return plans;
        }

        void PlanEdi(GameScan g, ToolPlan p)
        {
            var shared = _assumeEdi ?? SharedEdiVersion;
            var best = shared;
            if (g.EdiExe != null && g.EdiVersion != null && (shared == null || g.EdiVersion > shared))
            {
                p.Steps.Add(new ToolStep
                {
                    Id = "edi-share",
                    Title = $"Keep EDI {V(g.EdiVersion)} as the shared copy for all your games",
                    Detail = shared == null
                        ? $"Copies EDI's program files from this folder into {EdiFolder}."
                        : $"Your tools folder has EDI {V(shared)}. This one is newer, so it takes its place (the older copy is kept in {OlderFolder}).",
                });
                best = g.EdiVersion;
            }
            else if (g.EdiExe != null && g.EdiVersion == null)
                p.Notes.Add(new ToolNote { Text = "The helper could not read which version this game's Edi.exe is, so it leaves it alone.", Warn = true });
            if (g.IsEdiOnly)
            {
                if (best == shared) p.Notes.Add(new ToolNote { Text = shared != null && g.EdiVersion == shared ? "This is the same EDI as your shared copy." : $"Your shared copy (EDI {V(shared)}) is already the newest." });
                return;
            }
            if (best == null)
            {
                p.Notes.Add(new ToolNote { Text = "There is no shared EDI yet. Add a game that comes with Edi.exe, or a folder with a downloaded EDI, and the helper keeps it for every game.", Warn = true });
                return;
            }
            if (g.EdiConfig == null) { p.Notes.Add(new ToolNote { Text = "This game's Edi folder has no EdiConfig.json, so EDI can't find its gallery.", Warn = true }); return; }

            if (MakeShortcut != null && !g.HasShortcut)
                p.Steps.Add(new ToolStep
                {
                    Id = "edi-shortcut",
                    Title = $"Add an \"{System.IO.Path.GetFileNameWithoutExtension(EdiShortcutName)}\" shortcut to this game's Edi folder",
                    Detail = "It opens the shared EDI with this game's gallery loaded, the same way the game's own Edi.exe did.",
                });

            if (best >= EdiGameList)
            {
                var listed = InEdiList(g.EdiConfig);
                if (listed == false)
                    p.Steps.Add(new ToolStep
                    {
                        Id = "edi-list",
                        Title = "Add this game to EDI's game list",
                        Detail = "Then you can pick it inside EDI. The helper backs up EDI's settings first and changes nothing else in them. EDI needs to be closed.",
                    });
                else if (listed == null)
                    p.Notes.Add(new ToolNote { Text = "Open EDI once (with the shortcut) so it makes its settings, then press Check again to add this game to EDI's game list." });
            }
            else p.Notes.Add(new ToolNote { Text = $"EDI {V(best)} has no game list (that came in EDI 1.0.4). The shortcut still opens it with this game loaded." });

            if (g.EdiExe != null && g.EdiVersion != null && best >= g.EdiVersion)
                p.Steps.Add(new ToolStep
                {
                    Id = "edi-free",
                    Title = $"Remove this game's own copy of EDI and free {Size(g.EdiBytes)}",
                    Detail = g.EdiVersion == best
                        ? "It is the same EDI as the shared copy, which can always bring it back. The game's EdiConfig.json and Gallery stay where they are."
                        : $"It is older (EDI {V(g.EdiVersion)}), so it goes into the backups folder. The game's EdiConfig.json and Gallery stay where they are.",
                    On = true,
                });
        }

        void PlanCubi(GameScan g, ToolPlan p)
        {
            var shared = _assumeCubi ?? SharedCubiVersion;
            var best = shared;
            if (g.CubiVersion != null && (shared == null || g.CubiVersion > shared))
            {
                p.Steps.Add(new ToolStep
                {
                    Id = "cubi-share",
                    Title = $"Keep CubiLink {V(g.CubiVersion)} as your newest copy",
                    Detail = $"Copies it into {CubiFolder}, so the helper can update your other games to it.",
                });
                best = g.CubiVersion;
            }
            if (g.CubiVersion == null) p.Notes.Add(new ToolNote { Text = "The helper could not read which version this game's CubiLink.dll is, so it leaves it alone.", Warn = true });
            else if (best > g.CubiVersion)
                p.Steps.Add(new ToolStep
                {
                    Id = "cubi-update",
                    Title = $"Update CubiLink from {V(g.CubiVersion)} to {V(best)}",
                    Detail = "The old CubiLink.dll goes into the backups folder. The game's own templates and packs stay as they are. The game needs to be closed.",
                });

            var dev = LoadDevices();
            var cfg = ReadCubiCfg(g.CubiCfg, out _);
            if (dev == null)
                p.Notes.Add(new ToolNote { Text = cfg != null ? "No CubiLink device settings saved yet. Use \"Save from this game\" on a game where your device already works." : "No CubiLink device settings saved yet." });
            else if (cfg == null)
                p.Notes.Add(new ToolNote { Text = "This game has no CubiLink 3 settings file yet. Start the game once with CubiLink, then press Check again to fill in your device settings." });
            else if (!DevicesMatch(cfg, dev))
                p.Steps.Add(new ToolStep
                {
                    Id = "cubi-devices",
                    Title = $"Fill in your CubiLink device settings ({dev.Describe()})",
                    Detail = "Sets the output, port and axis ranges in every template of this game's CubiLink.cfg. Axis bindings stay as they are. The file is backed up first. The game needs to be closed.",
                });
        }

        static string V(Version v) => v == null ? "?" : v.Build >= 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : v.ToString();

        // ---------- doing it ----------

        /// <summary>Does the ticked steps in order. Every replaced or removed file is backed up and logged first.
        /// Returns what happened, one line per step. Throws on the first failure, after saving what was already done.</summary>
        public List<string> Apply(ToolPlan plan)
        {
            var g = plan.Game;
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fffffff");
            var log = new ToolLog { Game = g.Folder, When = DateTime.Now };
            var backups = System.IO.Path.Combine(BackupFolder, stamp);
            var said = new List<string>();
            try
            {
                foreach (var s in plan.Steps.Where(s => s.On))
                {
                    said.Add(s.Id switch
                    {
                        "edi-share" => ShareEdi(g),
                        "edi-shortcut" => Shortcut(g, log),
                        "edi-list" => AddToEdiList(g, log, backups),
                        "edi-free" => FreeEdi(g, log, backups),
                        "cubi-share" => ShareCubi(g),
                        "cubi-update" => UpdateCubi(g, log, backups),
                        "cubi-devices" => FillDevices(g, log, backups),
                        _ => throw new InvalidOperationException("Unknown step " + s.Id),
                    });
                    log.Steps.Add(s.Id);
                }
            }
            finally
            {
                if (log.Changes.Count > 0 || log.Steps.Count > 0)
                {
                    Directory.CreateDirectory(LogFolder);
                    File.WriteAllText(System.IO.Path.Combine(LogFolder, $"tools-{stamp}.json"), JsonSerializer.Serialize(log, Pretty), new UTF8Encoding(false));
                }
            }
            return said;
        }

        static void Backup(string file, string backups, ToolChange c)
        {
            if (!File.Exists(file)) return;
            var to = System.IO.Path.Combine(backups, Guid.NewGuid().ToString("N")[..8] + "-" + System.IO.Path.GetFileName(file));
            Directory.CreateDirectory(backups);
            File.Copy(file, to);
            c.Backup = to;
        }

        string ShareEdi(GameScan g)
        {
            var old = SharedEdiVersion;
            if (old != null)
            {
                var keep = System.IO.Path.Combine(OlderFolder, "EDI " + V(old));
                Directory.CreateDirectory(keep);
                foreach (var f in EdiShared)
                {
                    var src = System.IO.Path.Combine(EdiFolder, f);
                    if (File.Exists(src)) File.Copy(src, System.IO.Path.Combine(keep, f), true);
                }
            }
            Directory.CreateDirectory(EdiFolder);
            foreach (var f in EdiShared)
            {
                var src = System.IO.Path.Combine(g.EdiDir, f);
                if (File.Exists(src)) File.Copy(src, System.IO.Path.Combine(EdiFolder, f), true);
            }
            return $"EDI {V(g.EdiVersion)} is now the shared copy.";
        }

        string Shortcut(GameScan g, ToolLog log)
        {
            if (!File.Exists(SharedEdiExe)) throw new LockError("There is no shared EDI yet.");
            var lnk = System.IO.Path.Combine(g.EdiDir, EdiShortcutName);
            var c = new ToolChange { Kind = "wrote", Path = lnk };
            log.Changes.Add(c);
            MakeShortcut(SharedEdiExe, g.EdiDir, lnk);
            g.HasShortcut = true;
            return "Added the Open EDI shortcut to the game's Edi folder.";
        }

        string AddToEdiList(GameScan g, ToolLog log, string backups)
        {
            if (EdiRunning()) throw new LockError("Please close EDI first, then try again. EDI saves its game list when it closes, so it would undo the change.");
            var root = JsonNode.Parse(File.ReadAllText(EdiUserConfig)) as JsonObject ?? throw new LockError("EDI's settings file doesn't look right, so the helper left it alone.");
            if (root["Games"] is not JsonObject games) root["Games"] = games = new JsonObject { ["SelectedGameinfo"] = null, ["GamesInfo"] = new JsonArray() };
            if (games["GamesInfo"] is not JsonArray list) games["GamesInfo"] = list = new JsonArray();
            if (list.Any(n => SamePath((string)n?["Path"], g.EdiConfig))) return "This game was already in EDI's game list.";
            var c = new ToolChange { Kind = "wrote", Path = EdiUserConfig };
            Backup(EdiUserConfig, backups, c);
            log.Changes.Add(c);
            list.Add(new JsonObject { ["Name"] = g.Name, ["Path"] = g.EdiConfig });
            File.WriteAllText(EdiUserConfig, root.ToJsonString(Pretty), new UTF8Encoding(false));
            return $"Added \"{g.Name}\" to EDI's game list.";
        }

        string FreeEdi(GameScan g, ToolLog log, string backups)
        {
            var have = SharedEdiVersion;
            if (have == null || (g.EdiVersion != null && have < g.EdiVersion))
                throw new LockError("Keep this game's EDI as the shared copy first (or a newer one), so the shortcut has an EDI to open.");
            long freed = 0;
            foreach (var f in EdiProgram)
            {
                var file = System.IO.Path.Combine(g.EdiDir, f);
                if (!File.Exists(file)) continue;
                var c = new ToolChange { Kind = "removed", Path = file };
                var shared = System.IO.Path.Combine(EdiFolder, f);
                var same = File.Exists(shared) && new FileInfo(shared).Length == new FileInfo(file).Length && Sha(shared) == Sha(file);
                if (same) c.Sha256 = Sha(file);
                else Backup(file, backups, c);
                log.Changes.Add(c);
                freed += same ? new FileInfo(file).Length : 0;
                try { File.Delete(file); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    log.Changes.Remove(c);
                    throw new LockError($"Couldn't remove {f}. Is EDI open from this game's folder? Close it and try again.");
                }
            }
            g.EdiExe = null;
            return freed > 0 ? $"Removed the game's own EDI and freed {Size(freed)}." : "Moved the game's own EDI into the backups folder. Empty the backups folder to free the space.";
        }

        string ShareCubi(GameScan g)
        {
            var old = SharedCubiVersion;
            if (old != null)
            {
                var keep = System.IO.Path.Combine(OlderFolder, "CubiLink " + V(old));
                Directory.CreateDirectory(keep);
                File.Copy(SharedCubiDll, System.IO.Path.Combine(keep, "CubiLink.dll"), true);
            }
            Directory.CreateDirectory(CubiFolder);
            File.Copy(g.CubiDll, SharedCubiDll, true);
            var bridge = System.IO.Path.Combine(CubiFolder, "CubiLinkHandyBridge.exe");
            if (g.CubiBridge != null) File.Copy(g.CubiBridge, bridge, true);
            return $"CubiLink {V(g.CubiVersion)} is now your newest copy.";
        }

        string UpdateCubi(GameScan g, ToolLog log, string backups)
        {
            var newest = SharedCubiVersion;
            if (newest == null || (g.CubiVersion != null && newest <= g.CubiVersion)) throw new LockError("There is no newer CubiLink in your tools folder yet.");
            var c = new ToolChange { Kind = "wrote", Path = g.CubiDll };
            Backup(g.CubiDll, backups, c);
            log.Changes.Add(c);
            try { File.Copy(SharedCubiDll, g.CubiDll, true); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                log.Changes.Remove(c);
                throw new LockError("Couldn't replace CubiLink.dll. Is the game open? Close it and try again.");
            }
            var bridge = System.IO.Path.Combine(CubiFolder, "CubiLinkHandyBridge.exe");
            if (File.Exists(bridge))
            {
                var to = g.CubiBridge ?? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(g.CubiDll), "CubiLinkHandyBridge.exe");
                var cb = new ToolChange { Kind = "wrote", Path = to };
                Backup(to, backups, cb);
                log.Changes.Add(cb);
                File.Copy(bridge, to, true);
            }
            g.CubiVersion = newest;
            return $"Updated CubiLink to {V(newest)}.";
        }

        string FillDevices(GameScan g, ToolLog log, string backups)
        {
            var d = LoadDevices() ?? throw new LockError("No CubiLink device settings are saved yet.");
            var root = ReadCubiCfg(g.CubiCfg, out var bom) ?? throw new LockError("This game's CubiLink.cfg isn't a CubiLink 3 settings file, so the helper left it alone.");
            foreach (var t in root["Templates"].AsArray())
            {
                if (t is not JsonObject o) continue;
                o["OutputMode"] = d.OutputMode; o["SerialPort"] = d.SerialPort; o["UdpHost"] = d.UdpHost; o["UdpPort"] = d.UdpPort; o["IntifaceUrl"] = d.IntifaceUrl;
            }
            if (d.AxisOutputs != null && root["Global"] is JsonObject gl) gl["AxisOutputs"] = d.AxisOutputs.DeepClone();
            var c = new ToolChange { Kind = "wrote", Path = g.CubiCfg };
            Backup(g.CubiCfg, backups, c);
            log.Changes.Add(c);
            File.WriteAllText(g.CubiCfg, root.ToJsonString(Pretty), new UTF8Encoding(bom));
            return $"Filled in your CubiLink device settings ({d.Describe()}).";
        }

        // ---------- undo ----------

        public List<ToolLog> Logs(string gameFolder = null)
        {
            var list = new List<ToolLog>();
            if (!Directory.Exists(LogFolder)) return list;
            foreach (var f in Directory.GetFiles(LogFolder, "tools-*.json"))
            {
                try
                {
                    var l = JsonSerializer.Deserialize<ToolLog>(File.ReadAllText(f));
                    if (l == null || (gameFolder != null && !SamePath(l.Game, gameFolder))) continue;
                    l.File = f; list.Add(l);
                }
                catch (Exception e) when (e is JsonException || e is IOException) { }
            }
            return list.OrderByDescending(l => l.File, StringComparer.Ordinal).ToList();
        }

        /// <summary>Puts back what one setup changed, newest change first. EDI's game list must not be open in EDI.</summary>
        public string Undo(ToolLog log)
        {
            if (log.Changes.Any(c => SamePath(c.Path, EdiUserConfig)) && EdiRunning())
                throw new LockError("Please close EDI first, then try again.");
            var problems = new List<string>();
            foreach (var c in Enumerable.Reverse(log.Changes))
            {
                try
                {
                    if (c.Backup != null && File.Exists(c.Backup)) { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(c.Path)); File.Copy(c.Backup, c.Path, true); }
                    else if (c.Kind == "wrote" && c.Backup == null) { if (File.Exists(c.Path)) File.Delete(c.Path); }
                    else if (c.Kind == "removed" && c.Sha256 != null)
                    {
                        var from = SharedCopyWithSha(System.IO.Path.GetFileName(c.Path), c.Sha256);
                        if (from == null) { problems.Add(System.IO.Path.GetFileName(c.Path)); continue; }
                        File.Copy(from, c.Path, true);
                    }
                    else problems.Add(System.IO.Path.GetFileName(c.Path));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { problems.Add(System.IO.Path.GetFileName(c.Path)); }
            }
            if (problems.Count > 0) return "Put back most of it, but not: " + string.Join(", ", problems.Distinct()) + ". Is the game or EDI open?";
            File.Delete(log.File);
            return "Put everything back the way it was.";
        }

        string SharedCopyWithSha(string name, string sha)
        {
            var places = new[] { EdiFolder, CubiFolder }.Concat(Directory.Exists(OlderFolder) ? Directory.GetDirectories(OlderFolder) : Array.Empty<string>());
            foreach (var d in places)
            {
                var f = System.IO.Path.Combine(d, name);
                if (File.Exists(f) && Sha(f) == sha) return f;
            }
            return null;
        }

        /// <summary>Empties the backups folder and older shared copies. Undo stops working for setups that need them.</summary>
        public long EmptyBackups()
        {
            long n = SpaceUsed(BackupFolder) + SpaceUsed(OlderFolder);
            foreach (var d in new[] { BackupFolder, OlderFolder }) if (Directory.Exists(d)) Directory.Delete(d, true);
            return n;
        }

        // ---------- Windows shortcut ----------

        static void WindowsShortcut(string target, string startIn, string lnk)
        {
            var t = Type.GetTypeFromProgID("WScript.Shell") ?? throw new LockError("Windows couldn't make the shortcut.");
            dynamic shell = Activator.CreateInstance(t);
            try
            {
                dynamic sc = shell.CreateShortcut(lnk);
                sc.TargetPath = target;
                sc.WorkingDirectory = startIn;
                sc.Description = "EDI with this game's gallery (shared copy from the Paidscripts helper)";
                sc.Save();
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
    }
}
