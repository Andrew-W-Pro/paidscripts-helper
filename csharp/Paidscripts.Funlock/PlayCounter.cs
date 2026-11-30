// Counting plays for "Most played" on the site.
//
// A play counts when at least half of the script's moving parts have actually been played
// (long holds with no movement and the end after the last point do not count, and jumping
// ahead does not count). Plays wait in plays.json in the player data
// folder and go to the site with the next Sync, only while "Help rank popular scripts" is on.
// What is sent per play: the script, which video of the post, the day, and where it was seen.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Paidscripts.Funlock
{
    public sealed class PendingPlay
    {
        [JsonPropertyName("script_id")] public string ScriptId { get; set; }
        [JsonPropertyName("item")] public int Item { get; set; }
        /// <summary>The PC's local date when the half way mark was reached, yyyy-MM-dd.</summary>
        [JsonPropertyName("day")] public string Day { get; set; }
        /// <summary>"funlock" (played through a Paidscripts plugin) or "other" (a load seen from another player).</summary>
        [JsonPropertyName("source")] public string Source { get; set; }
    }

    /// <summary>The play count tag in a plain (not locked) .funscript from paidscripts.fun, when the
    /// scripter allowed play counting: a top-level "paidscripts": {"v": 1, "script_id": "...", "item": 0}.</summary>
    public static class PlayTag
    {
        /// <summary>Returns the post and video the tag names (as a header with script_id and item), or null.</summary>
        public static LockedHeader Read(string funscript)
        {
            if (string.IsNullOrEmpty(funscript) || funscript.IndexOf("\"paidscripts\"", StringComparison.Ordinal) < 0) return null;
            try
            {
                using var doc = JsonDocument.Parse(funscript);
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("paidscripts", out var tag) || tag.ValueKind != JsonValueKind.Object)
                    return null;
                if (!tag.TryGetProperty("script_id", out var sid) || sid.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sid.GetString()))
                    return null;
                var item = tag.TryGetProperty("item", out var it) && it.TryGetInt32(out var n) ? n : 0;
                var raw = JsonSerializer.Serialize(new Dictionary<string, object> { ["script_id"] = sid.GetString(), ["item"] = item });
                return new LockedHeader { Raw = JsonDocument.Parse(raw).RootElement.Clone() };
            }
            catch (JsonException) { return null; }
        }
    }

    public static class PlayLog
    {
        static string FileOf(PlayerData data) => data.Sub("plays.json");

        /// <summary>Adds a play, once per script, video and day. A "funlock" play replaces an "other" one.</summary>
        public static void Record(PlayerData data, LockedHeader h, string source, DateTime? when = null)
        {
            if (string.IsNullOrEmpty(h?.ScriptId)) return;
            var day = (when ?? DateTime.Now).ToString("yyyy-MM-dd");
            Change(data, list =>
            {
                var have = list.FirstOrDefault(p => p.ScriptId == h.ScriptId && p.Item == h.Item && p.Day == day);
                if (have == null) list.Add(new PendingPlay { ScriptId = h.ScriptId, Item = h.Item, Day = day, Source = source });
                else if (source == "funlock") have.Source = "funlock";
                // Keep it small: the site only takes the last 30 days anyway.
                var oldest = DateTime.Now.AddDays(-30).ToString("yyyy-MM-dd");
                list.RemoveAll(p => string.CompareOrdinal(p.Day, oldest) < 0);
            });
        }

        public static List<PendingPlay> Pending(PlayerData data)
        {
            var result = new List<PendingPlay>();
            Change(data, list => result.AddRange(list), write: false);
            return result;
        }

        /// <summary>Takes plays out once the site has answered for them.</summary>
        public static void Remove(PlayerData data, IEnumerable<PendingPlay> sent)
        {
            var keys = sent.Select(p => (p.ScriptId, p.Item, p.Day, p.Source)).ToHashSet();
            Change(data, list => list.RemoveAll(p => keys.Contains((p.ScriptId, p.Item, p.Day, p.Source))));
        }

        // The plugin and the helper both use this file, so take turns.
        static void Change(PlayerData data, Action<List<PendingPlay>> change, bool write = true)
        {
            var path = FileOf(data);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(data.Root);
                    using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    List<PendingPlay> list;
                    try
                    {
                        var text = new StreamReader(fs, Encoding.UTF8, false, 4096, leaveOpen: true).ReadToEnd();
                        list = string.IsNullOrWhiteSpace(text) ? new() : JsonSerializer.Deserialize<List<PendingPlay>>(text) ?? new();
                    }
                    catch (JsonException) { list = new(); }
                    change(list);
                    if (write)
                    {
                        fs.SetLength(0);
                        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(list));
                        fs.Write(bytes, 0, bytes.Length);
                    }
                    return;
                }
                catch (IOException) when (attempt < 20) { Thread.Sleep(50); }
            }
        }
    }

    /// <summary>Works out how much of the script has really been played. Feed it what the player reports.
    ///
    /// The script is split into one second steps. A step "has movement" if the stroke moves there.
    /// Holds where the position does not change for more than IdleSeconds, and everything before
    /// the first point and after the last one, do not count. A play is half of the steps with
    /// movement actually played through. Only normal playback counts: a jump ahead (a seek) moves
    /// past steps without playing them. Playing the same part twice counts once.
    /// If the player gives no positions, or the script has almost no movement, it falls back to
    /// time spent playing against half the video length.</summary>
    public sealed class PlayTimer
    {
        public const double IdleSeconds = 10;
        const double Slack = 1.5; // how far past "time played x speed" a position may move and still be normal playback

        readonly object _gate = new();
        readonly Stopwatch _clock = new(), _sinceLast = new();
        LockedHeader _script;
        bool[] _moving, _played;
        int _movingTotal, _playedCount;
        double _timePlayed, _duration, _speed = 1, _lastPos = -1;
        bool _playing, _counted;

        /// <summary>A new video or script: start again. script is null when no Paidscripts script is playing.
        /// stroke is the main axis funscript JSON, used to find where the script moves.</summary>
        public void Start(LockedHeader script, string stroke = null)
        {
            lock (_gate)
            {
                Bank();
                _script = script;
                _timePlayed = 0;
                _counted = false;
                _lastPos = -1;
                _moving = script == null ? null : MovingSeconds(stroke);
                _movingTotal = _moving?.Count(x => x) ?? 0;
                if (_movingTotal < 10) _moving = null; // too little to go by: use the time instead
                _played = _moving == null ? null : new bool[_moving.Length];
                _playedCount = 0;
            }
        }

        /// <summary>Which one second steps of the script have movement.</summary>
        public static bool[] MovingSeconds(string funscript)
        {
            if (string.IsNullOrEmpty(funscript)) return null;
            try
            {
                using var doc = JsonDocument.Parse(funscript);
                if (!doc.RootElement.TryGetProperty("actions", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
                var pts = new List<(double t, double pos)>();
                foreach (var a in arr.EnumerateArray())
                    if (a.TryGetProperty("at", out var at) && a.TryGetProperty("pos", out var pos) && at.TryGetDouble(out var t) && pos.TryGetDouble(out var p))
                        pts.Add((t / 1000.0, p));
                if (pts.Count < 2) return null;
                pts.Sort((x, y) => x.t.CompareTo(y.t));
                var end = (int)Math.Ceiling(pts[^1].t) + 1;
                if (end <= 0 || end > 24 * 3600) return null;
                var moving = new bool[end];
                for (var i = 1; i < pts.Count; i++)
                {
                    var (t0, p0) = pts[i - 1];
                    var (t1, p1) = pts[i];
                    if (t1 <= t0) continue;
                    if (Math.Abs(p1 - p0) < 1 && t1 - t0 > IdleSeconds) continue; // a long hold: no movement
                    for (var sec = Math.Max(0, (int)Math.Floor(t0)); sec < Math.Min(end, (int)Math.Ceiling(t1)); sec++)
                        moving[sec] = true;
                }
                return moving;
            }
            catch (JsonException) { return null; }
        }

        public void Duration(TimeSpan d) { lock (_gate) _duration = d.TotalSeconds; }
        public void Speed(double s) { lock (_gate) { Bank(); _speed = s > 0 ? s : 1; } }
        public void Playing(bool on) { lock (_gate) { Bank(); _playing = on; if (on) { _clock.Restart(); _sinceLast.Restart(); } } }

        /// <summary>The player says where the video is now.</summary>
        public void Position(TimeSpan position)
        {
            lock (_gate)
            {
                var pos = position.TotalSeconds;
                if (_playing && _played != null && _lastPos >= 0)
                {
                    var step = pos - _lastPos;
                    var allowed = _sinceLast.Elapsed.TotalSeconds * _speed + Slack;
                    if (step > 0 && step <= allowed) Mark(_lastPos, pos);
                }
                _lastPos = pos;
                _sinceLast.Restart();
            }
        }

        void Mark(double from, double to)
        {
            for (var sec = Math.Max(0, (int)Math.Floor(from)); sec <= Math.Min(_played.Length - 1, (int)Math.Floor(to)); sec++)
                if (_moving[sec] && !_played[sec]) { _played[sec] = true; _playedCount++; }
        }

        /// <summary>Called often (on every position update). Returns the script the first time it
        /// counts as played, otherwise null.</summary>
        public LockedHeader Check()
        {
            lock (_gate)
            {
                Bank();
                if (_counted || _script == null) return null;
                var done = _played != null
                    ? _playedCount * 2 >= _movingTotal
                    : _duration >= 1 && _timePlayed >= _duration / 2;
                if (!done) return null;
                _counted = true;
                return _script;
            }
        }

        /// <summary>How far along it is, 0 to 1 (for showing, and for tests).</summary>
        public double Progress
        {
            get
            {
                lock (_gate)
                {
                    Bank();
                    if (_played != null) return (double)_playedCount / _movingTotal;
                    return _duration >= 1 ? Math.Min(1, _timePlayed / (_duration / 2) / 2) : 0;
                }
            }
        }

        void Bank()
        {
            if (_playing && _clock.IsRunning)
            {
                // Long gaps (the PC slept) do not count.
                var s = _clock.Elapsed.TotalSeconds;
                if (s < 30) _timePlayed += s * _speed;
                _clock.Restart();
            }
        }
    }
}
