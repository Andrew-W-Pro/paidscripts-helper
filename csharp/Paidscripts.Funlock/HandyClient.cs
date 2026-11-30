// Talking to the Handy through its online API (Handy API v2, HSSP: Handy Synchronized Script Protocol).
//
// How a locked script reaches the Handy: it is unlocked in memory, turned into the Handy's simple CSV
// ("time,position" lines), uploaded to the Handy's own temporary script hosting, and the Handy is told
// to fetch it from that one-time address. Then play and stop commands keep it in time with the video.
// Endpoints and fields follow the Handy's official SDK (@ohdoki/handy-sdk).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Paidscripts.Funlock
{
    public sealed class HandyClient
    {
        public const string DefaultApi = "https://www.handyfeeling.com/api/handy/v2";
        public const string DefaultScriptHost = "https://scripts01.handyfeeling.com/api/script/v0";
        /// <summary>The biggest CSV script the Handy takes for online sync.</summary>
        public const int MaxCsvBytes = 524288;

        static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
        readonly string _key, _api, _scripts;
        double _offsetMs; // server time minus this PC's time
        public bool TimeSynced { get; private set; }

        public HandyClient(string connectionKey, string api = DefaultApi, string scriptHost = DefaultScriptHost)
        {
            _key = (connectionKey ?? "").Trim();
            _api = api.TrimEnd('/');
            _scripts = scriptHost.TrimEnd('/');
        }

        static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public long EstimatedServerTime => (long)Math.Round(NowMs() + _offsetMs);

        async Task<JsonElement> Call(HttpMethod method, string path, object body, CancellationToken ct)
        {
            if (_key.Length == 0) throw new LockError("Add your Handy's connection key first (it is in the Handy app, under connection).");
            using var req = new HttpRequestMessage(method, _api + path);
            req.Headers.Add("X-Connection-Key", _key);
            req.Headers.Add("Accept", "application/json");
            if (body != null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            HttpResponseMessage res;
            try { res = await Http.SendAsync(req, ct); }
            catch (HttpRequestException) { throw new LockError("Could not reach the Handy's online service. Check the internet connection."); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new LockError("The Handy's online service took too long to answer."); }
            using (res)
            {
                var text = await res.Content.ReadAsStringAsync(ct);
                JsonElement json;
                try { json = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text).RootElement.Clone(); }
                catch (JsonException) { throw new LockError($"The Handy's online service said {(int)res.StatusCode}."); }
                if (json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var err))
                {
                    var msg = err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m) ? m.GetString() : err.ToString();
                    if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.False)
                        msg = "The Handy is not online. Turn it on and connect it to Wi-Fi (the light should be blue).";
                    throw new LockError("The Handy said: " + msg);
                }
                if (!res.IsSuccessStatusCode) throw new LockError($"The Handy's online service said {(int)res.StatusCode} {res.ReasonPhrase}.");
                return json;
            }
        }

        /// <summary>Is the Handy with this connection key online?</summary>
        public async Task<bool> Connected(CancellationToken ct = default)
        {
            var j = await Call(HttpMethod.Get, "/connected", null, ct);
            return j.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.True;
        }

        /// <summary>Works out the difference between this PC's clock and the Handy server's, the way the Handy's docs describe.</summary>
        public async Task SyncTime(int samples = 12, CancellationToken ct = default)
        {
            var offsets = new List<double>();
            for (var i = 0; i < samples; i++)
            {
                var sw = Stopwatch.StartNew();
                var sent = NowMs();
                var j = await Call(HttpMethod.Get, "/servertime", null, ct);
                var rtd = sw.Elapsed.TotalMilliseconds;
                var received = sent + rtd;
                var server = j.GetProperty("serverTime").GetDouble();
                offsets.Add(server + rtd / 2 - received);
            }
            // Leave out the slowest answers, they are the least exact.
            offsets.Sort();
            var keep = offsets.Skip(samples / 6).Take(Math.Max(1, samples - samples / 3)).ToList();
            _offsetMs = keep.Average();
            TimeSynced = true;
        }

        /// <summary>A funscript (JSON) as the Handy's CSV: "time in ms,position 0 to 100" per line.</summary>
        public static string ToCsv(string funscript)
        {
            using var doc = JsonDocument.Parse(funscript);
            var sb = new StringBuilder("#Paidscripts\n");
            var n = 0;
            foreach (var a in doc.RootElement.GetProperty("actions").EnumerateArray())
            {
                var at = Math.Round(a.GetProperty("at").GetDouble());
                var pos = Math.Clamp(Math.Round(a.GetProperty("pos").GetDouble()), 0, 100);
                sb.Append(at.ToString(CultureInfo.InvariantCulture)).Append(',').Append(pos.ToString(CultureInfo.InvariantCulture)).Append('\n');
                n++;
            }
            if (n < 2) throw new LockError("This script has too few points for the Handy.");
            return sb.ToString();
        }

        /// <summary>Puts the script on the Handy's temporary script hosting and returns its one-time address.</summary>
        public async Task<string> Upload(string csv, CancellationToken ct = default)
        {
            var bytes = Encoding.UTF8.GetBytes(csv);
            if (bytes.Length > MaxCsvBytes) throw new LockError("This script is too big for the Handy's online sync. Play it through MultiFunPlayer instead (it drives the Handy directly).");
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
            form.Add(file, "file", RandomNumberGenerator.GetInt32(1, int.MaxValue) + ".csv");
            using var req = new HttpRequestMessage(HttpMethod.Post, _scripts + "/temp/upload") { Content = form };
            req.Headers.Add("Accept", "application/json");
            HttpResponseMessage res;
            try { res = await Http.SendAsync(req, ct); }
            catch (HttpRequestException) { throw new LockError("Could not reach the Handy's script hosting. Check the internet connection."); }
            using (res)
            {
                var text = await res.Content.ReadAsStringAsync(ct);
                JsonElement j;
                try { j = JsonDocument.Parse(text).RootElement; } catch (JsonException) { throw new LockError($"The Handy's script hosting said {(int)res.StatusCode}."); }
                if (j.TryGetProperty("error", out var err)) throw new LockError("The Handy's script hosting said: " + err);
                if (!j.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String) throw new LockError("The Handy's script hosting gave no address.");
                return url.GetString();
            }
        }

        public static string Sha256Hex(string csv) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(csv))).ToLowerInvariant();

        /// <summary>Switches the Handy to synced script mode and has it fetch the script.</summary>
        public async Task Setup(string url, string sha256, CancellationToken ct = default)
        {
            await Call(HttpMethod.Put, "/mode", new Dictionary<string, object> { ["mode"] = 1 }, ct); // 1 = HSSP
            await Call(HttpMethod.Put, "/hssp/setup", new Dictionary<string, object> { ["url"] = url, ["sha256"] = sha256 }, ct);
        }

        /// <summary>Plays from a point in the video (ms), in time with it.</summary>
        public Task Play(long startMs, CancellationToken ct = default) =>
            Call(HttpMethod.Put, "/hssp/play", new Dictionary<string, object> { ["estimatedServerTime"] = EstimatedServerTime, ["startTime"] = Math.Max(0, startMs) }, ct);

        public Task Stop(CancellationToken ct = default) => Call(HttpMethod.Put, "/hssp/stop", null, ct);

        /// <summary>Moves the script earlier or later than the video, in ms (the Handy keeps this setting).</summary>
        public Task SetOffset(int ms, CancellationToken ct = default) =>
            Call(HttpMethod.Put, "/hstp/offset", new Dictionary<string, object> { ["offset"] = ms }, ct);
    }
}
