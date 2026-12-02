// Site calls for the scripter-only Mod tools (players/docs/mod-install-v2.md). The site checks on every call
// that the pass is valid, the account is an approved scripter (or admin) and owns the post; the Helper only
// uses "me" to decide whether to show the page. Kept out of the MultiFunPlayer plugin.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Paidscripts.Funlock
{
    public sealed class SiteMe
    {
        public string Name;
        public bool Scripter, Admin;
        public bool CanMakeMods => Scripter || Admin;
    }

    public sealed class CreatorGameFile
    {
        public long Id;
        public string Name;
        public long Size;
        public override string ToString() => Name;
    }

    public sealed class CreatorGameVariant
    {
        public long Id;
        public string Platform, Version;
        public bool HasConfig;
        public ModConfig Config;
        public List<CreatorGameFile> Files = new();
        public override string ToString() => $"{Platform} {Version}".Trim() + (HasConfig ? "  (has install settings)" : "");
    }

    public sealed class CreatorGame
    {
        public string ScriptId, Title, GameName;
        public List<CreatorGameVariant> Variants = new();
        public override string ToString() => Title ?? GameName ?? ScriptId;
    }

    public sealed partial class SiteClient
    {
        /// <summary>Who is signed in and whether they may make mod install settings. Null when the site does not know this call yet.</summary>
        public async Task<SiteMe> Me(CancellationToken ct = default)
        {
            var pass = PassOrNull();
            if (pass == null) return null;
            try
            {
                var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/me", new Dictionary<string, object> { ["pass"] = pass }, ct)).RootElement;
                return new SiteMe
                {
                    Name = j.TryGetProperty("name", out var n) ? n.GetString() : null,
                    Scripter = j.TryGetProperty("scripter", out var s) && s.ValueKind == JsonValueKind.True,
                    Admin = j.TryGetProperty("admin", out var a) && a.ValueKind == JsonValueKind.True,
                };
            }
            catch (LockError e) when (e.Status == 404 || e.Status == 405) { return null; }
        }

        /// <summary>The signed-in scripter's own game posts with their versions and files.</summary>
        public async Task<List<CreatorGame>> CreatorGames(CancellationToken ct = default)
        {
            var pass = PassOrNull() ?? throw new LockError("Sign in first.");
            var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/creator/games", new Dictionary<string, object> { ["pass"] = pass }, ct)).RootElement;
            var list = new List<CreatorGame>();
            foreach (var g in j.GetProperty("games").EnumerateArray())
            {
                var game = new CreatorGame { ScriptId = Str(g, "script_id"), Title = Str(g, "title"),
                    GameName = g.TryGetProperty("game", out var gm) && gm.ValueKind == JsonValueKind.Object ? Str(gm, "name") : Str(g, "game") };
                // Files on the post itself are for every version, so each version can use them too.
                var shared = new List<CreatorGameFile>();
                if (g.TryGetProperty("files", out var gf) && gf.ValueKind == JsonValueKind.Array)
                    foreach (var f in gf.EnumerateArray()) shared.Add(FileFrom(f));
                if (g.TryGetProperty("variants", out var vs))
                    foreach (var v in vs.EnumerateArray())
                    {
                        var variant = new CreatorGameVariant { Id = v.GetProperty("id").GetInt64(), Platform = Str(v, "platform_name") ?? Str(v, "platform"), Version = Str(v, "version"), HasConfig = v.TryGetProperty("has_config", out var hc) && hc.ValueKind == JsonValueKind.True };
                        if (v.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                            try { variant.Config = ModConfig.FromJson(cfg.GetRawText()); } catch (LockError) { }
                        if (v.TryGetProperty("files", out var fs))
                            foreach (var f in fs.EnumerateArray()) variant.Files.Add(FileFrom(f));
                        variant.Files.AddRange(shared.Where(s => !variant.Files.Any(x => x.Id == s.Id)));
                        game.Variants.Add(variant);
                    }
                list.Add(game);
            }
            return list;
        }

        /// <summary>Saves install settings on one version of the scripter's own game post. The site checks them again.</summary>
        public async Task SaveInstallConfig(long variantId, ModConfig config, CancellationToken ct = default)
        {
            var pass = PassOrNull() ?? throw new LockError("Sign in first.");
            var cfg = JsonDocument.Parse(config.ToJson()).RootElement;
            await Send(HttpMethod.Post, "/api/player/creator/install-config", new Dictionary<string, object> { ["pass"] = pass, ["variant_id"] = variantId, ["config"] = cfg }, ct);
        }

        /// <summary>The install settings saved on a version, or null.</summary>
        public async Task<ModConfig> InstallConfig(long variantId, CancellationToken ct = default)
        {
            var pass = PassOrNull() ?? throw new LockError("Sign in first.");
            var j = JsonDocument.Parse(await Send(HttpMethod.Post, "/api/player/game-install", new Dictionary<string, object> { ["pass"] = pass, ["variant_id"] = variantId }, ct)).RootElement;
            return j.TryGetProperty("config", out var c) && c.ValueKind == JsonValueKind.Object ? ModConfig.FromJson(c.GetRawText()) : null;
        }

        static CreatorGameFile FileFrom(JsonElement f) => new()
        {
            Id = f.GetProperty("id").GetInt64(), Name = Str(f, "name"),
            Size = f.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0,
        };

        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
