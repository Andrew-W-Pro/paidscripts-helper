// The player's side of the locked format: the same data folder as
// the Paidscripts reference player (Python), so every Paidscripts player can
// share one folder.
//
//   device.key            this device's private key (hex). The Windows helper app
//                         will move this into the Windows key store (DPAPI / TPM).
//   client-id.txt         random id of this device, for EroScripts sign-in
//   server-public.key     the paidscripts.fun public key
//   pass.json             the signed pass from the last sign-in
//   licenses/             one signed license per locked script
//   library/              the locked files (Name.funlock, Name.multi.funlock)
//   final-unlock.json     only if the service ever shuts down
//   shutdown-release.key  only if the service ends and the keepers release it
//   adjust.json           the person's own timing/strength/range settings per script (adjuster page),
//                         applied while opening; the locked files themselves never change
//
// Everything below works offline. Unlocked scripts are kept in memory only.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Paidscripts.Funlock
{
    public sealed class PassInfo
    {
        public string Account { get; init; }
        public string Username { get; init; }
        public double Expires { get; init; }
        public string ExpiresText { get; init; }
        public string RawJson { get; init; }
    }

    public sealed class LibraryEntry
    {
        public string Path { get; init; }
        public LockedHeader Header { get; init; }
        /// <summary>Unix time the license lets it open offline until, or null if there is no license here.</summary>
        public double? OfflineUntil { get; init; }
        public string OfflineUntilText { get; init; }
        public bool UnlockedForGood { get; init; }
    }

    public sealed class PlayerData
    {
        public const int CacheSize = 16;

        public string Root { get; }
        public string DevicePublicHex { get; }
        public string ClientId { get; }
        public string ServerPublicHex { get; private set; }

        readonly byte[] _deviceKey;
        readonly object _lock = new();
        // Memory only: file identity -> (good until, unlocked script). Most recent last.
        readonly LinkedList<(string id, double until, UnlockedScript script)> _cache = new();
        // Signatures already checked, by the exact text (so passes and licenses are not checked again on every open).
        readonly Dictionary<string, bool> _checked = new();

        public static string DefaultFolder =>
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Paidscripts", "player-data");

        public PlayerData(string folder, string serverPublicHex = null)
        {
            Root = System.IO.Path.GetFullPath(folder);
            Directory.CreateDirectory(Sub("licenses"));
            Directory.CreateDirectory(Sub("library"));

            try { _deviceKey = DeviceKeyStore.LoadOrCreate(Root); }
            catch (LockError)
            {
                // Copied in from another PC or Windows user: start fresh. The old pass and
                // licenses were for the other key, so they go too; signing in again fixes it.
                DeviceKeyStore.Reset(Root);
                SignOutLocally();
                _deviceKey = DeviceKeyStore.LoadOrCreate(Root);
            }
            DevicePublicHex = Crypto.ToHex(Curve25519.X25519PublicKey(_deviceKey));

            var cp = Sub("client-id.txt");
            if (!File.Exists(cp))
                File.WriteAllText(cp, Crypto.ToHex(RandomNumberGenerator.GetBytes(16)) + "\n");
            ClientId = File.ReadAllText(cp).Trim();

            var sp = Sub("server-public.key");
            if (!string.IsNullOrWhiteSpace(serverPublicHex))
                File.WriteAllText(sp, serverPublicHex.Trim() + "\n");
            ServerPublicHex = File.Exists(sp) ? File.ReadAllText(sp).Trim() : null;
        }

        public string Sub(params string[] parts) => System.IO.Path.Combine(new[] { Root }.Concat(parts).ToArray());
        public string LibraryFolder => Sub("library");

        public void SetServerPublicKey(string hex)
        {
            File.WriteAllText(Sub("server-public.key"), hex.Trim() + "\n");
            ServerPublicHex = hex.Trim();
            Forget();
        }

        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        string NeedServerKey() => ServerPublicHex
            ?? throw new LockError("The player does not know the paidscripts.fun public key yet. Sign in once to get it.");

        JsonElement ReadSigned(string path)
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            var el = JsonDocument.Parse(text).RootElement.Clone();
            lock (_lock)
                if (_checked.ContainsKey(text))
                    return el;
            Crypto.CheckSigned(NeedServerKey(), el);
            lock (_lock)
            {
                if (_checked.Count > 512) _checked.Clear();
                _checked[text] = true;
            }
            return el;
        }

        // The pass ------------------------------------------------------------

        public bool HasPass => File.Exists(Sub("pass.json"));

        /// <summary>Why the site signed this PC out (signed out on the website, pass no longer valid, or banned), or null.
        /// Cleared by the next sign-in.</summary>
        public string SignedOutNote => File.Exists(Sub("signed-out.txt")) ? File.ReadAllText(Sub("signed-out.txt"), Encoding.UTF8).Trim() : null;

        /// <summary>The site refused this PC's pass: drop it (licenses stay on disk, but nothing opens without a pass)
        /// and remember why, so players and the helper can say so.</summary>
        public void DropPass(string why)
        {
            var p = Sub("pass.json");
            if (File.Exists(p)) File.Delete(p);
            File.WriteAllText(Sub("signed-out.txt"), why ?? "Please sign in again.", new UTF8Encoding(false));
            Forget();
        }

        public PassInfo CurrentPass(double? now = null)
        {
            var p = Sub("pass.json");
            if (!File.Exists(p))
                throw new LockError(SignedOutNote ?? "Not signed in yet. Sign in with EroScripts once, then it works offline.");
            var body = ReadSigned(p);
            if (body.GetProperty("device").GetString() != DevicePublicHex)
                throw new LockError("This pass belongs to a different device. Please sign in on this one.");
            var expires = body.GetProperty("expires").GetDouble();
            var info = new PassInfo
            {
                Account = body.GetProperty("account").GetString(),
                Username = body.TryGetProperty("username", out var u) ? u.GetString() : "",
                Expires = expires,
                ExpiresText = body.TryGetProperty("expires_text", out var t) ? t.GetString() : "",
                RawJson = File.ReadAllText(p, Encoding.UTF8),
            };
            if (expires <= (now ?? Now()))
                throw new LockError($"Your pass ran out on {info.ExpiresText}. Connect to the internet and sign in again (it only takes a click), then it works offline again.");
            return info;
        }

        /// <summary>Saves a pass the server just gave, after checking it.</summary>
        public void SavePass(string passJson)
        {
            var el = JsonDocument.Parse(passJson).RootElement;
            Crypto.CheckSigned(NeedServerKey(), el);
            if (el.GetProperty("device").GetString() != DevicePublicHex)
                throw new LockError("The pass is for a different device.");
            File.WriteAllText(Sub("pass.json"), passJson, new UTF8Encoding(false));
            var note = Sub("signed-out.txt");
            if (File.Exists(note)) File.Delete(note);
        }

        public void SaveLicense(JsonElement license)
        {
            Crypto.CheckSigned(NeedServerKey(), license);
            var name = $"{license.GetProperty("script_id").GetString()}-{license.GetProperty("serial").GetString()}.json";
            File.WriteAllText(Sub("licenses", Safe(name)), license.GetRawText(), new UTF8Encoding(false));
        }

        /// <summary>Saves a locked file fetched from the site into library\ (checked first).</summary>
        public string SaveLocked(string lockedText)
        {
            var bytes = Encoding.UTF8.GetBytes(lockedText);
            var lf = LockedFile.Parse(bytes);
            lf.CheckHeader(NeedServerKey());
            var stem = Stem(lf.Header.FileName ?? lf.Header.ScriptId);
            var dest = Sub("library", Safe(stem + (lf.Header.IsMulti ? LockedFile.MultiExtension : LockedFile.Extension)));
            File.WriteAllBytes(dest, bytes);
            return dest;
        }

        public void SignOutLocally()
        {
            var p = Sub("pass.json");
            if (File.Exists(p)) File.Delete(p);
            if (File.Exists(Sub("signed-out.txt"))) File.Delete(Sub("signed-out.txt"));
            foreach (var f in Directory.GetFiles(Sub("licenses"), "*.json"))
                File.Delete(f);
            Forget();
        }

        public static string Stem(string fileName) =>
            fileName != null && fileName.EndsWith(".funscript", StringComparison.OrdinalIgnoreCase)
                ? fileName[..^".funscript".Length] : fileName;

        static string Safe(string name)
        {
            foreach (var c in System.IO.Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }))
                name = name.Replace(c, '_');
            return name;
        }

        // Opening (offline) ---------------------------------------------------

        /// <summary>Every axis of a locked video, unlocked into memory. Cached, so picking the
        /// same video again, seeking and scrolling cost nothing. Treat the result as read-only.</summary>
        public UnlockedScript Open(string path, double? now = null)
        {
            var t = now ?? Now();
            var fi = new FileInfo(path);
            if (!fi.Exists)
                throw new LockError($"{path} is not there.");
            var adjustments = LoadAdjustments();
            var id = $"{fi.FullName}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{_adjustStamp}";
            lock (_lock)
            {
                for (var node = _cache.First; node != null; node = node.Next)
                {
                    if (node.Value.id != id) continue;
                    if (node.Value.until > t)
                    {
                        _cache.Remove(node);
                        _cache.AddLast(node);
                        return node.Value.script;
                    }
                    _cache.Remove(node);
                    break;
                }
            }
            var (until, script) = OpenUncached(path, t);
            script = Adjust.Apply(script, adjustments);
            lock (_lock)
            {
                _cache.AddLast((id, until, script));
                while (_cache.Count > CacheSize) _cache.RemoveFirst();
            }
            return script;
        }

        // Adjustments (the site's adjuster page) -----------------------------

        long _adjustStamp;
        Dictionary<string, Adjust> _adjust = new();

        /// <summary>Saved by Sync from the site's answer: { "script_id:item": { offset_ms, boost, low, high } }.</summary>
        public void SaveAdjustments(JsonElement adjustments)
        {
            var path = Sub("adjust.json");
            var text = adjustments.ValueKind == JsonValueKind.Object ? adjustments.GetRawText() : "{}";
            if (File.Exists(path) && File.ReadAllText(path) == text) return;
            File.WriteAllText(path, text);
        }

        Dictionary<string, Adjust> LoadAdjustments()
        {
            var path = Sub("adjust.json");
            var fi = new FileInfo(path);
            var stamp = fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ fi.Length : 0;
            lock (_lock)
            {
                if (stamp == _adjustStamp) return _adjust;
                var map = new Dictionary<string, Adjust>();
                try
                {
                    if (fi.Exists)
                        foreach (var p in JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateObject())
                            map[p.Name] = Adjust.From(p.Value);
                }
                catch (Exception) { map.Clear(); }
                _adjust = map;
                _adjustStamp = stamp;
                return map;
            }
        }

        /// <summary>Unlock several scripts ahead of time (a playlist), so switching is instant.</summary>
        public void Preload(IEnumerable<string> paths, double? now = null)
        {
            foreach (var p in paths)
                try { Open(p, now); } catch (LockError) { }
        }

        /// <summary>Drop every unlocked script from memory (sign-out, closing the player).</summary>
        public void Forget()
        {
            lock (_lock)
            {
                _cache.Clear();
                _checked.Clear();
            }
            lock (_licenses) _licenses.Clear();
        }

        byte[] ReleaseKey()
        {
            var p = Sub("shutdown-release.key");
            if (!File.Exists(p)) return null;
            try { return Crypto.FromHex(File.ReadAllText(p)); } catch (FormatException) { return null; }
        }

        Dictionary<string, string> FinalKeys()
        {
            var p = Sub("final-unlock.json");
            if (!File.Exists(p)) return null;
            var body = ReadSigned(p);
            return body.GetProperty("keys").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString());
        }

        string LicensePath(LockedHeader h) => Sub("licenses", Safe($"{h.ScriptId}-{h.Serial}.json"));

        (double until, UnlockedScript script) OpenUncached(string path, double now)
        {
            var server = NeedServerKey();
            var lf = LockedFile.Load(path);
            lf.CheckHeader(server);
            var h = lf.Header;

            // 1. Release checks: any of these opens it with no pass, for good.
            var rel = ReleaseKey();
            if (rel != null && h.Raw.TryGetProperty("escrow", out var esc)
                && esc.TryGetProperty("to", out var to) && to.GetString() == Crypto.ToHex(Curve25519.X25519PublicKey(rel)))
                return (double.PositiveInfinity, lf.Unlock(Crypto.UnwrapOnDevice(rel, esc, $"escrow|{h.ScriptId}|{h.Serial}"), server));

            var final = FinalKeys();
            if (final != null && final.TryGetValue(h.Key, out var fk))
                return (double.PositiveInfinity, lf.Unlock(Convert.FromBase64String(fk), server));

            // (The scripter's unlock date, proven by a drand beacon, is not in the C# code yet.
            //  Until it is, those scripts keep opening through their license as normal.)

            // 2. The pass, then this script's license.
            var p = CurrentPass(now);
            var lp = LicensePath(h);
            if (!File.Exists(lp))
                throw new LockError($"This copy of '{h.Title}' is not on the Paidscripts account signed in here (EroScripts user {p.Username}). It only opens for the account it was made for. If you just got it, press Sync.");
            var lic = ReadSigned(lp);
            if (lic.GetProperty("account").GetString() != p.Account || lic.GetProperty("device").GetString() != DevicePublicHex)
                throw new LockError("This license is for a different account or device. Press Sync to get a new one.");
            var offlineUntil = lic.GetProperty("offline_until").GetDouble();
            if (offlineUntil <= now)
                throw new LockError($"The offline time for '{h.Title}' ran out on {Text(lic, "offline_until_text")} (the scripter picks how long). Connect to the internet and press Sync, and it works offline again.");
            var context = $"{h.ScriptId}|{h.Serial}|{p.Account}|{DevicePublicHex}";
            var key = Crypto.UnwrapOnDevice(_deviceKey, lic.GetProperty("key"), context);
            var script = lf.Unlock(key, server);
            Array.Clear(key);
            return (Math.Min(offlineUntil, p.Expires), script);
        }

        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : "";

        // Finding files ---------------------------------------------------------

        /// <summary>The locked file for a video, if there is one: next to the video first, then the
        /// library, then the user's script folders (with their subfolders if picked). Every axis
        /// (.multi.funlock) is preferred over stroke only. videoFolder can be null (a streamed video).</summary>
        public string FindForVideo(string videoName, string videoFolder, IEnumerable<ScriptFolder> scriptFolders = null)
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(videoName ?? "");
            if (stem.Length == 0) return null;
            var flat = new List<string>();
            if (!string.IsNullOrEmpty(videoFolder) && Directory.Exists(videoFolder)) flat.Add(videoFolder);
            flat.Add(LibraryFolder);
            var folders = (scriptFolders ?? Enumerable.Empty<ScriptFolder>()).Where(f => !string.IsNullOrWhiteSpace(f.Path) && Directory.Exists(f.Path)).ToList();
            flat.AddRange(folders.Where(f => !f.Subfolders).Select(f => f.Path));
            foreach (var ext in new[] { LockedFile.MultiExtension, LockedFile.Extension })
            {
                foreach (var f in flat)
                {
                    var p = System.IO.Path.Combine(f, stem + ext);
                    if (File.Exists(p)) return p;
                }
                foreach (var f in folders.Where(f => f.Subfolders))
                    if (Index(f.Path, false).TryGetValue(stem + ext, out var hit) && File.Exists(hit))
                        return hit;
            }
            // Not found: the folders may have changed since they were last looked through. Look once more, fresh.
            foreach (var ext in new[] { LockedFile.MultiExtension, LockedFile.Extension })
                foreach (var f in folders.Where(f => f.Subfolders))
                    if (Index(f.Path, true).TryGetValue(stem + ext, out var hit) && File.Exists(hit))
                        return hit;
            return null;
        }

        // File name -> full path, for each folder looked through with its subfolders.
        readonly Dictionary<string, (DateTime made, Dictionary<string, string> files)> _index = new(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, string> Index(string folder, bool fresh)
        {
            lock (_index)
            {
                if (_index.TryGetValue(folder, out var hit))
                {
                    var age = DateTime.UtcNow - hit.made;
                    if (age < TimeSpan.FromSeconds(5) || (!fresh && age < TimeSpan.FromMinutes(2)))
                        return hit.files;
                }
            }
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in AllLockedIn(folder, true))
                files.TryAdd(System.IO.Path.GetFileName(p), p);
            lock (_index)
                _index[folder] = (DateTime.UtcNow, files);
            return files;
        }

        static IEnumerable<string> AllLockedIn(string folder, bool subfolders)
        {
            try
            {
                return Directory.EnumerateFiles(folder, "*" + LockedFile.Extension, new EnumerationOptions
                {
                    RecurseSubdirectories = subfolders, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive,
                    AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
                }).ToList();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return Enumerable.Empty<string>(); }
        }

        /// <summary>Every locked file in the library (and the given script folders), with what the licenses here say about it.
        /// includeLibrary false lists only the given folders.</summary>
        readonly Dictionary<string, (long len, DateTime time, LockedHeader header)> _headers = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, (long len, DateTime time, double? until, string text)> _licenses = new(StringComparer.OrdinalIgnoreCase);

        LockedHeader CachedHeader(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                lock (_headers)
                    if (_headers.TryGetValue(path, out var hit) && hit.len == fi.Length && hit.time == fi.LastWriteTimeUtc)
                        return hit.header;
                var h = LockedFile.Load(path).Header;
                lock (_headers) _headers[path] = (fi.Length, fi.LastWriteTimeUtc, h);
                return h;
            }
            catch (LockError) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        (double? until, string text) CachedLicense(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return (null, null);
                lock (_licenses)
                    if (_licenses.TryGetValue(path, out var hit) && hit.len == fi.Length && hit.time == fi.LastWriteTimeUtc)
                        return (hit.until, hit.text);
                double? until = null;
                string text = null;
                try
                {
                    var lic = ReadSigned(path);
                    until = lic.GetProperty("offline_until").GetDouble();
                    text = Text(lic, "offline_until_text");
                }
                catch (LockError) { }
                lock (_licenses) _licenses[path] = (fi.Length, fi.LastWriteTimeUtc, until, text);
                return (until, text);
            }
            catch (IOException) { return (null, null); }
            catch (UnauthorizedAccessException) { return (null, null); }
        }

        public List<LibraryEntry> Library(IEnumerable<ScriptFolder> scriptFolders = null, bool includeLibrary = true)
        {
            var out1 = new List<LibraryEntry>();
            var paths = includeLibrary ? AllLockedIn(LibraryFolder, false).ToList() : new List<string>();
            foreach (var sf in scriptFolders ?? Enumerable.Empty<ScriptFolder>())
                if (!string.IsNullOrWhiteSpace(sf.Path) && Directory.Exists(sf.Path))
                    paths.AddRange(AllLockedIn(sf.Path, sf.Subfolders));
            var finalKeys = FinalKeys();
            foreach (var f in paths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => System.IO.Path.GetFileName(x), StringComparer.OrdinalIgnoreCase))
            {
                // Thousands of scripts: each file's header and each license are read (and checked) once,
                // then reused until that file changes.
                var h = CachedHeader(f);
                if (h == null) continue;
                var (until, untilText) = CachedLicense(LicensePath(h));
                var forGood = finalKeys?.ContainsKey(h.Key) ?? false;
                out1.Add(new LibraryEntry { Path = f, Header = h, OfflineUntil = until, OfflineUntilText = untilText, UnlockedForGood = forGood });
            }
            return out1;
        }
    }

    /// <summary>One person's settings for one video of a locked script. offset_ms moves every axis in time;
    /// boost (percent, around the middle) and then low..high only change the stroke. Same maths as the site.</summary>
    public sealed class Adjust
    {
        public int OffsetMs { get; init; }
        public int Boost { get; init; } = 100;
        public int Low { get; init; }
        public int High { get; init; } = 100;
        public bool IsNone => OffsetMs == 0 && Boost == 100 && Low == 0 && High == 100;

        static int Int(JsonElement o, string name, int d, int min, int max) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? Math.Clamp((int)Math.Round(v.GetDouble()), min, max) : d;

        public static Adjust From(JsonElement o) => new()
        {
            OffsetMs = Int(o, "offset_ms", 0, -5000, 5000), Boost = Int(o, "boost", 100, 50, 200),
            Low = Int(o, "low", 0, 0, 100), High = Int(o, "high", 100, 0, 100),
        };

        public int Pos(double pos)
        {
            var v = Math.Clamp(50 + (pos - 50) * Boost / 100.0, 0, 100);
            return (int)Math.Floor(Low + v * (High - Low) / 100.0 + 0.5);
        }

        /// <summary>A copy of the unlocked script with these settings, or the same object when there are none.</summary>
        public static UnlockedScript Apply(UnlockedScript script, IReadOnlyDictionary<string, Adjust> all)
        {
            if (all == null || all.Count == 0 || !all.TryGetValue($"{script.Header.ScriptId}:{script.Header.Item}", out var a) || a.IsNone)
                return script;
            // A file downloaded from the adjuster already has the settings in it.
            if (script.Header.Raw.TryGetProperty("adjusted", out _)) return script;
            var axes = new Dictionary<string, string>();
            foreach (var (axis, text) in script.Axes) axes[axis] = a.Change(text, axis == "main");
            return new UnlockedScript { Header = script.Header, Axes = axes };
        }

        string Change(string funscript, bool stroke)
        {
            System.Text.Json.Nodes.JsonNode root;
            try { root = System.Text.Json.Nodes.JsonNode.Parse(funscript); } catch (JsonException) { return funscript; }
            if (root?["actions"] is not System.Text.Json.Nodes.JsonArray acts) return funscript;
            var keep = new System.Text.Json.Nodes.JsonArray();
            foreach (var n in acts)
            {
                if (n is not System.Text.Json.Nodes.JsonObject o) continue;
                var at = (double)o["at"] + OffsetMs;
                if (at < 0) continue; // moved before the video starts
                var x = new System.Text.Json.Nodes.JsonObject { ["at"] = (long)Math.Floor(at + 0.5), ["pos"] = stroke ? Pos((double)o["pos"]) : (double)o["pos"] };
                foreach (var kv in o) if (kv.Key != "at" && kv.Key != "pos") x[kv.Key] = kv.Value?.DeepClone();
                keep.Add(x);
            }
            root["actions"] = keep;
            return root.ToJsonString();
        }
    }
}
