// Settings shared by the Paidscripts Helper and the player plugins, kept in
// the player data folder as settings.json. The helper writes it; plugins only read it.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Paidscripts.Funlock
{
    public sealed class ScriptFolder
    {
        [JsonPropertyName("path")] public string Path { get; set; }
        /// <summary>Also look in every folder inside it.</summary>
        [JsonPropertyName("subfolders")] public bool Subfolders { get; set; } = true;
    }

    public sealed class SharedSettings
    {
        public const string DefaultSite = "https://paidscripts.fun";

        [JsonPropertyName("site_url")] public string SiteUrl { get; set; } = DefaultSite;
        /// <summary>"both", "stroke" or "multi": which locked files Sync fetches.</summary>
        [JsonPropertyName("want")] public string Want { get; set; } = "both";
        [JsonPropertyName("pass_days")] public int PassDays { get; set; } = 30;
        /// <summary>Folders where the user keeps locked files (besides next to the video and the library).</summary>
        [JsonPropertyName("script_folders")] public List<ScriptFolder> ScriptFolders { get; set; } = new();
        /// <summary>Where the helper app is, so a plugin can open it.</summary>
        [JsonPropertyName("helper_path")] public string HelperPath { get; set; }
        [JsonPropertyName("multifunplayer_path")] public string MultiFunPlayerPath { get; set; }
        /// <summary>"Help rank popular scripts": send play counts to the site on Sync. On unless the user turns it off.</summary>
        [JsonPropertyName("share_plays")] public bool SharePlays { get; set; } = true;

        // The Paidscripts drive (for players without a plugin) ------------------------------
        /// <summary>Video folders shown on the Paidscripts drive, with unlocked scripts next to the videos.</summary>
        [JsonPropertyName("drive_folders")] public List<string> DriveFolders { get; set; } = new();
        /// <summary>The drive letter, like "P". Empty picks the first free one from P down.</summary>
        [JsonPropertyName("drive_letter")] public string DriveLetter { get; set; } = "";
        /// <summary>The players allowed to read scripts on the drive (full paths to their .exe).</summary>
        [JsonPropertyName("drive_players")] public List<string> DrivePlayers { get; set; } = new();
        [JsonPropertyName("start_with_windows")] public bool StartWithWindows { get; set; }
        /// <summary>Where the helper window was when it last closed: x, y, width, height, and 1 if maximized. Empty the first time.</summary>
        [JsonPropertyName("helper_window")] public List<int> HelperWindow { get; set; } = new();

        // The Handy --------------------------------------------------------------------------
        /// <summary>The Handy's connection key (from the Handy app), for its online sync.</summary>
        [JsonPropertyName("handy_key")] public string HandyKey { get; set; } = "";
        /// <summary>Moves the script earlier (+) or later (-) than the video, in ms.</summary>
        [JsonPropertyName("handy_offset")] public int HandyOffset { get; set; }

        // Sorting scripts and their videos into folders (see FileSorter).
        /// <summary>The folder sorted scripts and videos go into.</summary>
        [JsonPropertyName("sort_root")] public string SortRoot { get; set; } = "";
        /// <summary>The folder levels in order: "@scripter", "@post", a tag group name such as "Studio" (the script's tag in that group), or "tag:Name" (a folder only when the script has that tag).</summary>
        [JsonPropertyName("sort_levels")] public List<string> SortLevels { get; set; } = new() { "@scripter", "@post" };
        /// <summary>When a script has nothing for a level: true puts it in "Unknown Studio", false leaves that level out.</summary>
        [JsonPropertyName("sort_unknown")] public bool SortUnknown { get; set; }
        /// <summary>Download folders the helper watches and sorts by itself.</summary>
        [JsonPropertyName("sort_watch")] public List<string> SortWatch { get; set; } = new();
        [JsonPropertyName("sort_auto")] public bool SortAuto { get; set; }
        /// <summary>Sorting workflows, tried in order: the first one that takes a script sorts it. Each has its own folder and layout.
        /// When empty, the older single settings above (sort_root, sort_levels, sort_unknown) are the one workflow.</summary>
        [JsonPropertyName("sort_workflows")] public List<SortWorkflow> SortWorkflows { get; set; } = new();
        /// <summary>The last stop: a folder for what no workflow can sort (no script or video partner, not on Paidscripts,
        /// no workflow takes it), in subfolders by reason. Empty means those files stay where they are. Used by manual sorts only.</summary>
        [JsonPropertyName("sort_leftovers")] public string SortLeftovers { get; set; } = "";

        /// <summary>Game tools: one shared copy of EDI and CubiLink for every modded game. Empty means the default
        /// (%LOCALAPPDATA%\Paidscripts\Tools). Game folders the person added on the Game tools page.</summary>
        [JsonPropertyName("tools_folder")] public string ToolsFolder { get; set; } = "";
        [JsonPropertyName("game_folders")] public List<string> GameFolders { get; set; } = new();

        /// <summary>The workflows, turning the older single settings into the first one if there are none yet.</summary>
        public List<SortWorkflow> EnsureWorkflows()
        {
            if (SortWorkflows.Count == 0)
                SortWorkflows.Add(new SortWorkflow { Name = "Everything", Root = SortRoot ?? "", Levels = (SortLevels ?? new List<string>()).ToList(), Unknown = SortUnknown });
            return SortWorkflows;
        }

        public static SharedSettings Load(string dataFolder)
        {
            var p = System.IO.Path.Combine(dataFolder, "settings.json");
            try
            {
                if (File.Exists(p))
                    return JsonSerializer.Deserialize<SharedSettings>(File.ReadAllText(p, Encoding.UTF8)) ?? new SharedSettings();
            }
            catch (Exception e) when (e is JsonException || e is IOException) { }
            return new SharedSettings();
        }

        public void Save(string dataFolder)
        {
            Directory.CreateDirectory(dataFolder);
            var p = System.IO.Path.Combine(dataFolder, "settings.json");
            File.WriteAllText(p, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
    }

    /// <summary>One way of sorting: which scripts it takes (by tags), where they go, and the folder layout there.</summary>
    public sealed class SortWorkflow
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("root")] public string Root { get; set; } = "";
        /// <summary>The folder levels in order (see SharedSettings.SortLevels).</summary>
        [JsonPropertyName("levels")] public List<string> Levels { get; set; } = new() { "@scripter" };
        [JsonPropertyName("unknown")] public bool Unknown { get; set; }
        /// <summary>Takes only scripts with at least one of these tags. Empty: takes every script.</summary>
        [JsonPropertyName("only_tags")] public List<string> OnlyTags { get; set; } = new();
        /// <summary>Never takes scripts with any of these tags.</summary>
        [JsonPropertyName("not_tags")] public List<string> NotTags { get; set; } = new();
    }
}
