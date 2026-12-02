// Talking to the paidscripts.fun player API (site/src/index.js, /api/player/...).
// Only signing in and syncing need the internet. Playing never does.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Paidscripts.Funlock
{
    public sealed class SyncResult
    {
        public int Licenses { get; set; }
        public List<string> Files { get; } = new();
        public List<string> Problems { get; } = new();
        /// <summary>Plays the site counted from what was sent with this Sync.</summary>
        public int PlaysSent { get; set; }
    }

    public sealed partial class SiteClient
    {
        static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

        public string BaseUrl { get; }
        readonly PlayerData _data;

        public SiteClient(string baseUrl, PlayerData data)
        {
            BaseUrl = (baseUrl ?? "").Trim().TrimEnd('/');
            _data = data;
        }

        async Task<string> Send(HttpMethod method, string path, object body, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(method, BaseUrl + path);
            if (body != null)
                req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            HttpResponseMessage res;
            try { res = await Http.SendAsync(req, ct); }
            catch (HttpRequestException) { throw new LockError($"Could not reach {BaseUrl}. Check the internet connection and the site address."); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new LockError($"{BaseUrl} took too long to answer."); }
            using (res)
            {
                var text = await res.Content.ReadAsStringAsync(ct);
                if (!res.IsSuccessStatusCode)
                {
                    string msg = null, code = null;
                    try { msg = JsonDocument.Parse(text).RootElement.GetProperty("error").GetString(); } catch { }
                    try { code = JsonDocument.Parse(text).RootElement.GetProperty("code").GetString(); } catch { }
                    var status = (int)res.StatusCode;
                    // The site refused this device's pass: it was signed out on the website, is no longer valid,
                    // or the account is banned. Treat this PC as signed out (licenses stay, but nothing opens
                    // without a pass), so players stop and the helper asks to sign in again.
                    var sentPass = body is IDictionary<string, object> d && d.ContainsKey("pass");
                    if (sentPass && (status == 401 || (status == 403 && code == "banned")))
                    {
                        var note = code == "banned" ? (msg ?? "This account is banned from Paidscripts.") : "This PC was signed out. Please sign in again.";
                        _data.DropPass(note);
                        throw new LockError(msg ?? note) { Status = status, Code = code, SignedOut = true };
                    }
                    throw new LockError(msg ?? $"The site said {status} {res.ReasonPhrase}.") { Status = status, Code = code };
                }
                return text;
            }
        }

        /// <summary>Fetches the site's public key. The first time, the player keeps it; after that
        /// a different key is refused, so a fake site cannot swap it.</summary>
        public async Task EnsureServerKey(CancellationToken ct = default)
        {
            var text = await Send(HttpMethod.Get, "/api/player/public-key", null, ct);
            var key = JsonDocument.Parse(text).RootElement.GetProperty("server_public_key").GetString();
            if (_data.ServerPublicHex == null)
                _data.SetServerPublicKey(key);
            else if (!string.Equals(_data.ServerPublicHex, key, StringComparison.OrdinalIgnoreCase))
                throw new LockError("This site's key is not the one this player knows. If you changed sites on purpose, pick a new player data folder.");
        }

        /// <summary>Test mode: the site's pretend EroScripts sign-in takes a username.
        /// The real EroScripts User API Key sign-in plugs in here once it is switched on.</summary>
        public async Task<PassInfo> SignInTestMode(string username, int days, CancellationToken ct = default)
        {
            await EnsureServerKey(ct);
            var text = await Send(HttpMethod.Post, "/api/player/sign-in",
                new Dictionary<string, object> { ["device"] = _data.DevicePublicHex, ["days"] = days, ["username"] = username }, ct);
            _data.SavePass(text);
            _data.Forget();
            return _data.CurrentPass();
        }

        /// <summary>True while the site is in test mode (pretend EroScripts sign-in by name).</summary>
        public async Task<bool> IsTestMode(CancellationToken ct = default)
        {
            var text = await Send(HttpMethod.Get, "/api/me", null, ct);
            return JsonDocument.Parse(text).RootElement.TryGetProperty("mock", out var m) && m.ValueKind == JsonValueKind.True;
        }

        /// <summary>The real sign-in: opens EroScripts in the browser, the user clicks Authorize,
        /// and the site checks who they are. The EroScripts key is not kept anywhere.</summary>
        public async Task<PassInfo> SignInWithEroScripts(int days, Action<string> openBrowser, CancellationToken ct = default)
        {
            await EnsureServerKey(ct);
            var apiKey = await EroScriptsSignIn.AuthorizeAsync(_data.ClientId, openBrowser, ct);
            var text = await Send(HttpMethod.Post, "/api/player/sign-in", new Dictionary<string, object>
            { ["device"] = _data.DevicePublicHex, ["days"] = days, ["api_key"] = apiKey, ["client_id"] = _data.ClientId }, ct);
            apiKey = null;
            _data.SavePass(text);
            _data.Forget();
            return _data.CurrentPass();
        }

        /// <summary>Sign in with a pairing code (EroScripts doesn't let apps use its own sign-in). The site gives a
        /// short code; showCode gets it and the address to type it at (which can be opened in the browser). The
        /// person types it while signed in on the website, and this waits for the pass (up to 10 minutes).</summary>
        public async Task<PassInfo> SignInWithCode(int days, string app, Action<string, string> showCode, CancellationToken ct = default)
        {
            await EnsureServerKey(ct);
            var start = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/pair/start",
                new Dictionary<string, object> { ["device"] = _data.DevicePublicHex, ["days"] = days, ["app"] = app }, ct)).RootElement;
            var poll = start.GetProperty("poll").GetString();
            showCode(start.GetProperty("code").GetString(), start.GetProperty("link").GetString());
            var until = DateTime.UtcNow.AddSeconds(start.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 600);
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(3000, ct);
                var text = await Send(HttpMethod.Post, "/api/player/pair/poll", new Dictionary<string, object> { ["poll"] = poll }, ct);
                if (JsonDocument.Parse(text).RootElement.TryGetProperty("waiting", out _)) continue;
                _data.SavePass(text);
                _data.Forget();
                return _data.CurrentPass();
            }
            throw new LockError("The code ran out before it was typed in. Click Sign in to get a new one.");
        }

        /// <summary>Gets fresh licenses for everything the account has, and any locked files not here yet.
        /// want: "both", "stroke" or "multi".</summary>
        public async Task<SyncResult> Sync(string want = "both", CancellationToken ct = default)
        {
            var pass = _data.CurrentPass();
            var passObj = JsonDocument.Parse(pass.RawJson).RootElement;
            var text = await Send(HttpMethod.Post, "/api/player/licenses", new Dictionary<string, object> { ["pass"] = passObj, ["formats"] = LockedFile.ReadableVersions }, ct);
            var result = new SyncResult();
            var answer = JsonDocument.Parse(text).RootElement;
            // The person's own adjustments (timing, strength, range) from the site's adjuster page.
            if (answer.TryGetProperty("adjustments", out var adj)) _data.SaveAdjustments(adj);
            foreach (var entry in answer.GetProperty("licenses").EnumerateArray())
            {
                var lic = entry.GetProperty("license");
                _data.SaveLicense(lic);
                result.Licenses++;
                var sid = lic.GetProperty("script_id").GetString();
                if (!entry.TryGetProperty("videos", out var videos)) continue;
                foreach (var v in videos.EnumerateArray())
                {
                    var sets = new List<string>();
                    foreach (var s in v.GetProperty("sets").EnumerateArray()) sets.Add(s.GetString());
                    var pick = want == "stroke" ? new List<string> { "stroke" }
                             : want == "multi" ? new List<string> { sets.Contains("multi") ? "multi" : "stroke" }
                             : sets;
                    var stem = PlayerData.Stem(v.GetProperty("file_name").GetString());
                    // When the site moves a script to a newer format this player reads, the copy here is
                    // fetched again in that format (same purchase, nothing to buy again).
                    var format = v.TryGetProperty("format", out var fv) && fv.TryGetInt32(out var fi) && Array.IndexOf(LockedFile.ReadableVersions, fi) >= 0 ? fi : 0;
                    foreach (var set in pick)
                    {
                        var dest = _data.Sub("library", stem + (set == "multi" ? LockedFile.MultiExtension : LockedFile.Extension));
                        if (System.IO.File.Exists(dest) && SameCopy(dest, sid, lic.GetProperty("serial").GetString(), format))
                            continue;
                        try
                        {
                            var file = await Send(HttpMethod.Post, "/api/player/file", new Dictionary<string, object>
                            { ["pass"] = passObj, ["script_id"] = sid, ["item"] = v.GetProperty("item").GetInt32(), ["set"] = set, ["formats"] = LockedFile.ReadableVersions }, ct);
                            result.Files.Add(_data.SaveLocked(file));
                        }
                        catch (LockError e) when (!e.SignedOut) { result.Problems.Add($"{v.GetProperty("title").GetString()}: {e.Message}"); }
                    }
                }
            }
            _data.Forget();
            result.PlaysSent = await SendPlays(passObj, ct);
            return result;
        }

        /// <summary>Sends waiting play counts, if "Help rank popular scripts" is on. Never fails a Sync:
        /// if the site cannot take them now, they wait for next time.</summary>
        public async Task<int> SendPlays(JsonElement? pass = null, CancellationToken ct = default)
        {
            try
            {
                if (!SharedSettings.Load(_data.Root).SharePlays) return 0;
                var plays = PlayLog.Pending(_data);
                if (plays.Count == 0) return 0;
                var passObj = pass ?? JsonDocument.Parse(_data.CurrentPass().RawJson).RootElement;
                var text = await Send(HttpMethod.Post, "/api/player/plays", new Dictionary<string, object> { ["pass"] = passObj, ["plays"] = plays }, ct);
                // The site answered for the whole batch (counted or skipped), so none of them need sending again.
                PlayLog.Remove(_data, plays);
                try { return JsonDocument.Parse(text).RootElement.GetProperty("counted").GetInt32(); } catch { return 0; }
            }
            catch (LockError) { return 0; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return 0; }
        }

        static bool SameCopy(string path, string scriptId, string serial, int format = 0)
        {
            try
            {
                var f = LockedFile.Load(path);
                var h = f.Header;
                return h.ScriptId == scriptId && h.Serial == serial && (format == 0 || f.FormatVersion == format);
            }
            catch (LockError) { return false; }
        }

        /// <summary>What the site says is the newest helper and plugin, or null if it does not say (or cannot be reached).
        /// Never throws: an update check must not get in the way of playing.</summary>
        public async Task<LatestVersions> Latest(CancellationToken ct = default)
        {
            try
            {
                var j = JsonDocument.Parse(await Send(HttpMethod.Get, "/api/player/version", null, ct)).RootElement;
                var r = new LatestVersions
                {
                    Helper = j.TryGetProperty("helper", out var h) ? h.GetString() : null,
                    Plugin = j.TryGetProperty("plugin", out var p) && p.TryGetInt32(out var pi) ? pi : 0,
                    Download = j.TryGetProperty("download", out var d) ? d.GetString() : null,
                    Note = j.TryGetProperty("note", out var n) ? n.GetString() : null,
                };
                // Only ever send people to the site itself for a download.
                if (r.Download != null && !(Uri.TryCreate(r.Download, UriKind.Absolute, out var u) && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var b)
                    && u.Scheme == b.Scheme && string.Equals(u.Host, b.Host, StringComparison.OrdinalIgnoreCase)))
                    r.Download = null;
                return r;
            }
            catch { return null; }
        }

        // ---- Asking for players that are not supported yet (everyone sees the list and can upvote)

        internal JsonElement? PassOrNull()
        {
            try { return JsonDocument.Parse(_data.CurrentPass().RawJson).RootElement; } catch (LockError) { return null; }
        }

        /// <summary>Everyone's player requests, most wanted first. Works signed out too (then nothing shows as voted).</summary>
        public async Task<List<PlayerRequest>> PlayerRequests(CancellationToken ct = default)
        {
            var pass = PassOrNull();
            var q = pass == null ? "" : "?pass=" + Uri.EscapeDataString(pass.Value.GetRawText());
            var j = JsonDocument.Parse(await Send(HttpMethod.Get, "/api/player/requests" + q, null, ct)).RootElement;
            var list = new List<PlayerRequest>();
            foreach (var r in j.GetProperty("requests").EnumerateArray()) list.Add(PlayerRequest.From(r));
            return list;
        }

        /// <summary>Asks for a player. If someone already asked for it, this adds a vote to theirs.</summary>
        public async Task<PlayerRequest> AskForPlayer(string name, string url, CancellationToken ct = default)
        {
            var pass = PassOrNull() ?? throw new LockError("Sign in first, so each person counts once.");
            var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/requests",
                new Dictionary<string, object> { ["pass"] = pass, ["name"] = name, ["url"] = url ?? "" }, ct)).RootElement;
            return PlayerRequest.From(j.GetProperty("request"));
        }

        public async Task<PlayerRequest> VoteForPlayer(int id, bool vote, CancellationToken ct = default)
        {
            var pass = PassOrNull() ?? throw new LockError("Sign in first, so each person counts once.");
            var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/requests/vote",
                new Dictionary<string, object> { ["pass"] = pass, ["id"] = id, ["vote"] = vote }, ct)).RootElement;
            return PlayerRequest.From(j.GetProperty("request"));
        }

        public async Task SignOut(CancellationToken ct = default)
        {
            if (_data.HasPass)
            {
                try
                {
                    var raw = System.IO.File.ReadAllText(_data.Sub("pass.json"));
                    await Send(HttpMethod.Post, "/api/player/sign-out", new Dictionary<string, object> { ["pass"] = JsonDocument.Parse(raw).RootElement }, ct);
                }
                catch (LockError) { }
            }
            _data.SignOutLocally();
        }
    }

    public sealed class LatestVersions
    {
        public string Helper;   // e.g. "0.4.0"
        public int Plugin;      // MultiFunPlayer plugin version
        public string Download; // on the site only
        public string Note;     // one plain line about what is new

        public bool HelperIsNewerThan(string current) =>
            Version.TryParse(Helper ?? "", out var a) && Version.TryParse(current ?? "", out var b) && a > b;
    }

    public sealed class PlayerRequest
    {
        public int Id;
        public string Name, Url, Status, AddedNote;
        public int Votes;
        public bool Mine;
        public bool Added => Status == "added";

        public static PlayerRequest From(JsonElement r) => new()
        {
            Id = r.GetProperty("id").GetInt32(),
            Name = r.GetProperty("name").GetString(),
            Url = r.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null,
            Votes = r.TryGetProperty("votes", out var v) && v.TryGetInt32(out var vi) ? vi : 0,
            Status = r.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "open",
            AddedNote = r.TryGetProperty("added_note", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
            Mine = r.TryGetProperty("mine", out var m) && m.ValueKind == JsonValueKind.True,
        };

        /// <summary>Only plain web links are ever opened.</summary>
        public string SafeUrl => Uri.TryCreate(Url ?? "", UriKind.Absolute, out var x) && (x.Scheme == "https" || x.Scheme == "http") ? x.AbsoluteUri : null;
    }
}
