// The site calls the folder sorter uses (kept out of the MultiFunPlayer plugin, which does not sort).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Paidscripts.Funlock
{
    public sealed partial class SiteClient
    {
        // ---- What Paidscripts knows about scripts, for sorting files into folders

        /// <summary>Tag groups the site has (like Studio or Character), in the site's order.</summary>
        public async Task<List<string>> TagGroups(CancellationToken ct = default)
        {
            var j = JsonDocument.Parse(await Send(HttpMethod.Get, "/api/player/tag-groups", null, ct)).RootElement;
            var list = new List<string>();
            foreach (var g in j.GetProperty("groups").EnumerateArray()) if (g.ValueKind == JsonValueKind.String) list.Add(g.GetString());
            return list;
        }

        /// <summary>Every tag on the site with its group and how many posts use it, most used first.</summary>
        public async Task<List<(string Name, string Group, int Uses)>> AllTags(CancellationToken ct = default)
        {
            var j = JsonDocument.Parse(await Send(HttpMethod.Get, "/api/meta", null, ct)).RootElement;
            var list = new List<(string, string, int)>();
            foreach (var t in j.GetProperty("tags").EnumerateArray())
            {
                var name = t.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var grp = t.TryGetProperty("grp", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
                var uses = t.TryGetProperty("uses", out var u) && u.TryGetInt32(out var ui) ? ui : 0;
                var es = t.TryGetProperty("es_count", out var e) && e.TryGetInt32(out var ei) ? ei : 0;
                list.Add((name, grp, uses * 1000000 + Math.Min(es, 999999)));
            }
            return list.OrderByDescending(x => x.Item3).ThenBy(x => x.Item1).Select(x => (x.Item1, x.Item2, x.Item3 / 1000000)).ToList();
        }

        /// <summary>Looks scripts up by post or by name (at most 200 at a time).</summary>
        public async Task<List<ScriptInfo>> Lookup(List<LookupItem> items, CancellationToken ct = default)
        {
            var body = new Dictionary<string, object>
            {
                ["items"] = items.Select(i => i.ScriptId != null
                    ? (object)new Dictionary<string, object> { ["key"] = i.Key, ["script_id"] = i.ScriptId, ["item"] = i.Item }
                    : new Dictionary<string, object> { ["key"] = i.Key, ["name"] = i.Name }).ToList(),
            };
            if (PassOrNull() is JsonElement pass) body["pass"] = pass;
            var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/lookup", body, ct)).RootElement;
            var list = new List<ScriptInfo>();
            foreach (var r in j.GetProperty("results").EnumerateArray()) list.Add(ScriptInfo.From(r));
            return list;
        }

    }
}
