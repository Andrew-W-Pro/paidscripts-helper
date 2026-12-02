// Mod tools page (AIR 2026-12-02): only for scripters. A modder points it at a copy of the game where their mod
// works, and the Helper works out where each of their files goes, which game version it is and what the game
// needs. They adjust it and save it on their game post. Players' Helpers then check and install by these settings.
//
// The page only shows when the site says this account is an approved scripter (or admin), but that is a
// convenience: the site itself refuses to save settings for anyone who is not the post's scripter.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        SiteMe _me;
        ModConfig _mod = new();
        ModGameInfo _modGameInfo;
        List<CreatorGame> _modGames = new();

        readonly ComboBox _modGame = ModCombo(300), _modVariant = ModCombo(260), _modVerRule = ModCombo(300), _modMode = ModCombo(230), _modReqKind = ModCombo(220), _modReqArch = ModCombo(80);
        readonly TextBox _modGamePath = Theme.Input(420), _modVerName = Theme.Input(120), _modTo = Theme.Input(300),
            _modReqVersion = Theme.Input(90), _modReqName = Theme.Input(160), _modReqLink = Theme.Input(300), _modReqNote = Theme.Input(300);
        readonly TextBox _modNotes = new() { Multiline = true, Width = 680, Height = 80, BackColor = Theme.Panel2, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, ScrollBars = ScrollBars.Vertical };
        readonly CheckBox _modBackup = new() { Text = "Back up what it replaces", Checked = true, AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(8, 8, 0, 0) };
        readonly ListView _modRules = DarkList(), _modReqs = DarkList();
        readonly Label _modSays = Theme.Label("", Theme.Small, Theme.Muted, 700), _modGameSays = Theme.Label("", Theme.Small, Theme.Muted, 700),
            _modResult = Theme.Label("", Theme.Small, Theme.Muted, 700);
        readonly PsButton _modReload = new("Reload my posts"), _modBrowse = new("Browse..."), _modAddVersion = new("Add this game version"),
            _modMatch = new("Match my files to my game...", true), _modRemoveRule = new("Remove rule"), _modAddReq = new("Add"), _modRemoveReq = new("Remove"),
            _modCheckPc = new("Check on this PC"), _modSaveFile = new("Save to a file..."), _modOpenFile = new("Open a file..."), _modSave = new("Save to Paidscripts", true);
        bool _modFilling;

        static ComboBox ModCombo(int width) => new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = width, FlatStyle = FlatStyle.Flat, BackColor = Theme.Panel2, ForeColor = Theme.Text, Margin = new Padding(0, 4, 8, 4) };

        Control ModsPage()
        {
            _modRules.Columns.Add("From your upload", 260);
            _modRules.Columns.Add("Goes to (in the game folder)", 230);
            _modRules.Columns.Add("How", 150);
            _modRules.Width = 684;
            _modReqs.Columns.Add("The game needs", 330);
            _modReqs.Columns.Add("Checked by", 350);
            _modReqs.Width = 684;

            _modVerRule.Items.AddRange(new object[] { "Only the versions listed", "Listed versions or newer", "Any version of the game" });
            _modMode.Items.AddRange(new object[] { "Add (only if not there)", "Replace (with a backup)", "Keep the player's copy", "Merge settings (keep player's values)" });
            _modReqKind.Items.AddRange(new object[] { ".NET (5 or newer)", ".NET Desktop Runtime", ".NET Framework 4.x", "Visual C++ Redistributable", "BepInEx", "MelonLoader", "A file in the game folder", "Something else" });
            _modReqArch.Items.AddRange(new object[] { "x64", "x86" });
            _modReqKind.SelectedIndex = 0; _modReqArch.SelectedIndex = 0; _modVerRule.SelectedIndex = 0;
            _modReqVersion.PlaceholderText = "version"; _modReqName.PlaceholderText = "name or file path"; _modReqLink.PlaceholderText = "https:// link (optional)"; _modReqNote.PlaceholderText = "note for players (optional)";
            _modVerName.PlaceholderText = "like 2.0.4"; _modTo.PlaceholderText = "folder, like BepInEx/plugins/";

            _modReload.Click += async (_, _) => await LoadModGames();
            _modGame.SelectedIndexChanged += (_, _) =>
            {
                _modVariant.Items.Clear();
                if (_modGame.SelectedItem is CreatorGame g) foreach (var v in g.Variants) _modVariant.Items.Add(v);
                if (_modVariant.Items.Count > 0) _modVariant.SelectedIndex = 0;
            };
            _modVariant.SelectedIndexChanged += async (_, _) => await LoadVariantConfig();
            _modBrowse.Click += (_, _) =>
            {
                var p = PickFolder("Pick the folder of a copy of the game where your mod is installed and works");
                if (p != null) { _modGamePath.Text = p; ScanModGame(); }
            };
            _modAddVersion.Click += (_, _) => AddGameVersion();
            _modVerRule.SelectedIndexChanged += (_, _) => { if (!_modFilling) _mod.Game.VersionRule = new[] { "listed", "at-least", "any" }[Math.Max(0, _modVerRule.SelectedIndex)]; };
            _modMatch.Click += (_, _) => MatchModFiles();
            _modRemoveRule.Click += (_, _) => { foreach (var r in SelectedRules()) _mod.Files.Remove(r); FillModLists(); };
            _modRules.SelectedIndexChanged += (_, _) => ShowSelectedRule();
            _modTo.Leave += (_, _) => { foreach (var r in SelectedRules()) r.To = NormalizeFolder(_modTo.Text); FillModLists(keepSelection: true); };
            _modMode.SelectedIndexChanged += (_, _) => { if (_modFilling) return; foreach (var r in SelectedRules()) r.Mode = ModConfig.Modes[Math.Max(0, _modMode.SelectedIndex)]; FillModLists(keepSelection: true); };
            _modBackup.CheckedChanged += (_, _) => { if (_modFilling) return; foreach (var r in SelectedRules()) r.Backup = _modBackup.Checked; };
            _modAddReq.Click += (_, _) => AddRequirement();
            _modRemoveReq.Click += (_, _) => { foreach (ListViewItem i in _modReqs.SelectedItems) _mod.Requires.Remove((ModRequire)i.Tag); FillModLists(); };
            _modCheckPc.Click += (_, _) => CheckModOnThisPc();
            _modSaveFile.Click += (_, _) => SaveModFile();
            _modOpenFile.Click += (_, _) => OpenModFile();
            _modSave.Click += async (_, _) => await SaveModToSite();

            var page = Page("Mod tools", "For scripters who make game mods. Set where each of your files goes, which game version your mod is for and what the game needs. When players install your mod, their Helper checks all of this first and places every file the way you set it.",
                CardOf(Theme.Heading("1. Your mod on Paidscripts"),
                    Row(Inline("Game post"), _modGame, Inline("Version"), _modVariant), Row(_modReload), _modSays),
                CardOf(Theme.Heading("2. Your working game"),
                    Theme.Label("Pick the folder of a copy of the game where your mod is installed and works. The Helper only reads it.", Theme.Small, Theme.Muted, 680),
                    Row(_modGamePath, _modBrowse), _modGameSays,
                    Row(Inline("This game version is called"), _modVerName, _modAddVersion),
                    Row(Inline("Your mod works with"), _modVerRule)),
                CardOf(Theme.Heading("3. Where your files go"),
                    Theme.Label("Pick the same files you uploaded (zips or single files). The Helper finds each file in your working game and sets where it goes. Change any rule below.", Theme.Small, Theme.Muted, 680),
                    Row(_modMatch, _modRemoveRule), _modRules,
                    Row(Inline("Selected rule goes to"), _modTo, _modMode, _modBackup)),
                CardOf(Theme.Heading("4. What the game needs"),
                    Theme.Label("Filled in from your game and files. Players see what is missing on their PC, with a link to get it.", Theme.Small, Theme.Muted, 680),
                    _modReqs, Row(_modRemoveReq),
                    Row(_modReqKind, _modReqVersion, _modReqArch, _modReqName),
                    Row(_modReqLink, _modReqNote, _modAddReq)),
                CardOf(Theme.Heading("5. Notes for players"),
                    Theme.Label("Shown after installing, one per line. For example: \"Start the game once, then open EDI\".", Theme.Small, Theme.Muted, 680),
                    _modNotes,
                    Row(_modCheckPc, _modOpenFile, _modSaveFile, _modSave), _modResult));
            FillModLists();
            return page;
        }

        // ---------------------------------------------------------------- Who may see it

        /// <summary>Asks the site whether this account may make mod settings, and shows or hides the page.</summary>
        async Task RefreshMe()
        {
            try { _me = SignedIn ? await Client.Me() : null; }
            catch (LockError) { _me = null; }
            ApplyScripterView();
            if (ScripterTools && _modGames.Count == 0) await LoadModGames();
        }

        // ---------------------------------------------------------------- Scripter view

        /// <summary>Mod tools show only for scripters and admins (the site decides, and checks again on every call).</summary>
        bool ScripterTools => _me?.CanMakeMods == true;

        /// <summary>Shows or hides Mod tools (under Game tools in the sidebar) to match the account.</summary>
        void ApplyScripterView()
        {
            var show = ScripterTools;
            var i = _pages.FindIndex(p => p.nav.Text == "Mod tools");
            if (i < 0) return;
            _pages[i].nav.Visible = show;
            var navPanel = _pages[i].nav.Parent;
            if (navPanel != null) FitNav(navPanel);
            if (!show && _pages[i].page.Visible) Show(0);
        }

        async Task LoadModGames()
        {
            _modSays.Text = "Loading your game posts...";
            try
            {
                _modGames = await Client.CreatorGames();
                _modGame.Items.Clear();
                foreach (var g in _modGames) _modGame.Items.Add(g);
                if (_modGame.Items.Count > 0) _modGame.SelectedIndex = 0;
                _modSays.ForeColor = Theme.Muted;
                _modSays.Text = _modGames.Count == 0 ? "You have no game posts yet. Make one on paidscripts.fun, add a version and upload your files, then press Reload." : "";
            }
            catch (LockError e) { _modSays.ForeColor = Theme.Warn; _modSays.Text = e.Message; }
        }

        async Task LoadVariantConfig()
        {
            if (_modVariant.SelectedItem is not CreatorGameVariant v) return;
            try
            {
                var saved = v.Config ?? (v.HasConfig ? await Client.InstallConfig(v.Id) : null);
                if (saved != null) { _mod = saved; _modSays.Text = "Loaded the install settings saved on this version."; }
                else if (_mod.Files.Count > 0 && MessageBox.Show(this, "This version has no install settings yet. Start fresh?\n\nNo keeps what you have here, so you can reuse it for this version.", "Mod tools", MessageBoxButtons.YesNo) == DialogResult.Yes)
                    _mod = new ModConfig();
                foreach (var r in _mod.Files) r.FileName ??= v.Files.FirstOrDefault(f => f.Id == r.File)?.Name;
                FillModLists();
            }
            catch (LockError e) { _modSays.ForeColor = Theme.Warn; _modSays.Text = e.Message; }
        }

        // ---------------------------------------------------------------- The working game

        void ScanModGame()
        {
            var folder = _modGamePath.Text.Trim().Trim('"');
            if (!Directory.Exists(folder)) { _modGameSays.ForeColor = Theme.Warn; _modGameSays.Text = "That folder is not there."; return; }
            _modGameInfo = ModScan.ScanGame(folder);
            var g = _modGameInfo;
            if (g.Exe == null) { _modGameSays.ForeColor = Theme.Warn; _modGameSays.Text = "No game program (.exe) in that folder. Pick the folder the game's .exe is in."; return; }
            _mod.Game.Exe = g.Exe;
            _mod.Game.Engine = g.Engine;
            _modGameSays.ForeColor = Theme.Text;
            _modGameSays.Text = $"Game: {g.Exe}" + (g.ExeVersion != null ? $", version {g.ExeVersion}" : "") + $". Engine: {EngineName(g.Engine)}."
                + (g.Loader != null ? $" Mod loader: {g.Loader} {g.LoaderVersion}." : " No mod loader found.");
            if (string.IsNullOrWhiteSpace(_modVerName.Text) && g.ExeVersion != null) _modVerName.Text = g.ExeVersion;
            foreach (var r in ModScan.SuggestRequirements(g, Array.Empty<string>())) AddRequireOnce(r);
            FillModLists();
        }

        static string EngineName(string e) => e switch
        {
            "unity-mono" => "Unity (Mono)", "unity-il2cpp" => "Unity (IL2CPP)", "unreal" => "Unreal", "renpy" => "Ren'Py",
            "rpgmaker" => "RPG Maker", "godot" => "Godot", _ => "other",
        };

        void AddGameVersion()
        {
            var g = _modGameInfo;
            if (g?.Exe == null) { _modGameSays.ForeColor = Theme.Warn; _modGameSays.Text = "Pick your working game folder first."; return; }
            var name = _modVerName.Text.Trim();
            if (name.Length == 0) { _modGameSays.ForeColor = Theme.Warn; _modGameSays.Text = "Give this game version a name, like 2.0.4."; return; }
            _mod.Game.Versions.RemoveAll(v => v.ExeSha256 == g.ExeSha256 || v.Name == name);
            _mod.Game.Versions.Add(new ModGameVersion { Name = name, ExeVersion = g.ExeVersion, ExeSize = g.ExeSize, ExeSha256 = g.ExeSha256 });
            _modGameSays.ForeColor = Theme.Good;
            _modGameSays.Text = $"Game versions your mod is for: {string.Join(", ", _mod.Game.Versions.Select(v => v.Name))}. To add another, pick a folder with that version and add it too.";
        }

        // ---------------------------------------------------------------- Where files go

        void MatchModFiles()
        {
            if (_modGameInfo == null) { _modResult.ForeColor = Theme.Warn; _modResult.Text = "Pick your working game folder first (step 2)."; return; }
            using var dlg = new OpenFileDialog { Multiselect = true, Title = "Pick the files you uploaded for this mod (zips or single files)" };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var uploads = (_modVariant.SelectedItem as CreatorGameVariant)?.Files ?? new List<CreatorGameFile>();
            var missing = new List<string>();
            var inGame = new List<string>();
            foreach (var path in dlg.FileNames)
            {
                var name = Path.GetFileName(path);
                var up = uploads.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
                var id = up?.Id ?? 0;
                _mod.Files.RemoveAll(r => id != 0 ? r.File == id : r.FileName == name);
                try
                {
                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        var rules = ModScan.RulesFromZip(path, id, _modGameInfo.Folder, out var nf, out var matched);
                        foreach (var r in rules) r.FileName = name;
                        _mod.Files.AddRange(rules);
                        inGame.AddRange(matched);
                        missing.AddRange(nf.Select(n => $"{name}: {n}"));
                    }
                    else
                    {
                        var r = ModScan.RuleForFile(name, new FileInfo(path).Length, id, _modGameInfo.Folder);
                        if (r == null) { missing.Add(name); r = new ModFileRule { File = id, To = "", Mode = ModScan.DefaultMode(name) }; }
                        else inGame.Add(r.To + name);
                        r.FileName = name;
                        _mod.Files.Add(r);
                    }
                }
                catch (Exception e) { missing.Add($"{name}: could not be read ({e.Message})"); }
                if (up == null && uploads.Count > 0) missing.Add($"{name} is not one of this version's uploads on Paidscripts. Upload it there too, then press Reload.");
            }
            foreach (var r in ModScan.SuggestRequirements(_modGameInfo, inGame)) AddRequireOnce(r);
            FillModLists();
            _modResult.ForeColor = missing.Count == 0 ? Theme.Good : Theme.Warn;
            _modResult.Text = missing.Count == 0 ? "Every file was found in your game, and the rules are set. Check them below."
                : "Some files were not found in your working game, so set where they go by hand:\n" + string.Join("\n", missing.Take(12)) + (missing.Count > 12 ? $"\n...and {missing.Count - 12} more" : "");
        }

        List<ModFileRule> SelectedRules() => _modRules.SelectedItems.Cast<ListViewItem>().Select(i => (ModFileRule)i.Tag).ToList();

        void ShowSelectedRule()
        {
            var r = SelectedRules().FirstOrDefault();
            _modFilling = true;
            _modTo.Text = r?.To ?? "";
            _modMode.SelectedIndex = r == null ? -1 : Math.Max(0, Array.IndexOf(ModConfig.Modes, r.Mode));
            _modBackup.Checked = r?.Backup ?? true;
            _modTo.Enabled = _modMode.Enabled = _modBackup.Enabled = r != null;
            _modFilling = false;
        }

        static string NormalizeFolder(string s)
        {
            s = (s ?? "").Trim().Replace('\\', '/').TrimStart('/');
            return s.Length == 0 ? "" : s.TrimEnd('/') + "/";
        }

        // ---------------------------------------------------------------- Requirements

        void AddRequireOnce(ModRequire r)
        {
            if (_mod.Requires.Any(x => x.Kind == r.Kind && x.Name == r.Name && x.Runtime == r.Runtime && x.Arch == r.Arch && x.Version == r.Version)) return;
            _mod.Requires.RemoveAll(x => x.Kind == r.Kind && x.Name == r.Name && x.Runtime == r.Runtime && x.Arch == r.Arch);
            _mod.Requires.Add(r);
        }

        void AddRequirement()
        {
            var ver = _modReqVersion.Text.Trim();
            var name = _modReqName.Text.Trim();
            var link = _modReqLink.Text.Trim();
            var note = _modReqNote.Text.Trim();
            var arch = _modReqArch.SelectedItem as string ?? "x64";
            ModRequire r = _modReqKind.SelectedIndex switch
            {
                0 => new() { Kind = "dotnet", Runtime = "core", Version = ver, Arch = arch },
                1 => new() { Kind = "dotnet", Runtime = "desktop", Version = ver, Arch = arch },
                2 => new() { Kind = "dotnet-framework", Version = ver },
                3 => new() { Kind = "vcredist", Version = ver.Length > 0 ? ver : "2015-2022", Arch = arch },
                4 => new() { Kind = "loader", Name = "BepInEx", Version = ver, Check = "BepInEx/core/BepInEx.dll" },
                5 => new() { Kind = "loader", Name = "MelonLoader", Version = ver, Check = "MelonLoader" },
                6 => new() { Kind = "file", Check = name.Replace('\\', '/') },
                _ => new() { Kind = "other", Name = name },
            };
            if ((r.Kind is "dotnet" or "dotnet-framework") && ver.Length == 0) { _modResult.ForeColor = Theme.Warn; _modResult.Text = "Type the version it needs, like 6.0 or 4.7.2."; return; }
            if ((r.Kind is "file" or "other") && name.Length == 0) { _modResult.ForeColor = Theme.Warn; _modResult.Text = "Type the file path or the name of what it needs."; return; }
            if (link.Length > 0) r.Link = link;
            if (note.Length > 0) r.Note = note;
            AddRequireOnce(r);
            _modReqVersion.Text = _modReqName.Text = _modReqLink.Text = _modReqNote.Text = "";
            FillModLists();
        }

        static string HowChecked(ModRequire r) => r.Kind switch
        {
            "dotnet" => "Looks for it in Program Files\\dotnet",
            "dotnet-framework" => "Reads the version Windows has",
            "vcredist" => "Reads the version Windows has",
            "loader" => "Looks for it in the game folder",
            "tool" => "Set up on the Game tools page",
            "file" => "Looks for the file in the game folder",
            _ => r.Check != null ? "Looks for it in the game folder" : "Player checks it (shown with your note)",
        };

        // ---------------------------------------------------------------- Lists

        void FillModLists(bool keepSelection = false)
        {
            var sel = keepSelection ? SelectedRules() : new List<ModFileRule>();
            _modFilling = true;
            _modRules.BeginUpdate();
            _modRules.Items.Clear();
            foreach (var r in _mod.Files)
            {
                var from = (r.FileName ?? (r.File != 0 ? $"upload {r.File}" : "?")) + (r.From != null ? "  >  " + r.From : "");
                var how = r.Mode switch { "add" => "add if not there", "keep-existing" => "keep player's copy", "merge-settings" => "merge settings", _ => r.Backup ? "replace, backed up" : "replace" };
                var item = new ListViewItem(new[] { from, string.IsNullOrEmpty(r.To) ? "(top of the game folder)" : r.To, how }) { Tag = r, ToolTipText = from };
                _modRules.Items.Add(item);
                if (sel.Contains(r)) item.Selected = true;
            }
            _modRules.EndUpdate();
            FitHeight(_modRules);
            _modReqs.BeginUpdate();
            _modReqs.Items.Clear();
            foreach (var r in _mod.Requires)
                _modReqs.Items.Add(new ListViewItem(new[] { r.Describe(), HowChecked(r) }) { Tag = r, ToolTipText = r.Note ?? r.Link ?? "" });
            _modReqs.EndUpdate();
            FitHeight(_modReqs);
            var rule = _mod.Game.VersionRule switch { "at-least" => 1, "any" => 2, _ => 0 };
            _modVerRule.SelectedIndex = rule;
            if (!_modNotes.Focused) _modNotes.Text = string.Join(Environment.NewLine, _mod.Notes);
            _modFilling = false;
            ShowSelectedRule();
        }

        void TakeNotes() => _mod.Notes = _modNotes.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

        // ---------------------------------------------------------------- Check, save

        void CheckModOnThisPc()
        {
            TakeNotes();
            var lines = new List<string>();
            var problems = _mod.Problems();
            lines.AddRange(problems.Select(p => "Fix: " + p));
            if (_modGameInfo != null && _mod.Game.Exe != null)
            {
                var (ok, msg) = ModCheck.CheckGame(_mod, _modGameInfo.Folder);
                lines.Add((ok ? "OK: " : "Check: ") + msg);
                foreach (var r in ModCheck.CheckRequirements(_mod, _modGameInfo.Folder))
                    lines.Add((r.Ok ? "OK: " : "Missing: ") + r.Require.Describe() + ". " + r.Found);
            }
            _modResult.ForeColor = problems.Count == 0 ? Theme.Good : Theme.Warn;
            _modResult.Text = (problems.Count == 0 ? "Looks good. This is what a player with this PC and this game would see:\n" : "") + string.Join("\n", lines);
        }

        void SaveModFile()
        {
            TakeNotes();
            using var dlg = new SaveFileDialog { Filter = "Paidscripts install settings|*.psmod.json", FileName = "install-settings.psmod.json" };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            File.WriteAllText(dlg.FileName, _mod.ToJson());
            _modResult.ForeColor = Theme.Good;
            _modResult.Text = "Saved to " + dlg.FileName;
        }

        void OpenModFile()
        {
            using var dlg = new OpenFileDialog { Filter = "Paidscripts install settings|*.psmod.json;*.json" };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            try { _mod = ModConfig.FromJson(File.ReadAllText(dlg.FileName)); FillModLists(); _modResult.ForeColor = Theme.Good; _modResult.Text = "Opened " + Path.GetFileName(dlg.FileName); }
            catch (LockError e) { _modResult.ForeColor = Theme.Warn; _modResult.Text = e.Message; }
        }

        async Task SaveModToSite()
        {
            TakeNotes();
            if (_modVariant.SelectedItem is not CreatorGameVariant v) { _modResult.ForeColor = Theme.Warn; _modResult.Text = "Pick your game post and its version first (step 1)."; return; }
            var problems = _mod.Problems();
            if (_mod.Files.Any(r => r.File == 0)) problems.Add("Some rules are for files that are not uploaded on this version yet. Upload them on paidscripts.fun, press Reload, then match them again.");
            if (problems.Count > 0) { _modResult.ForeColor = Theme.Warn; _modResult.Text = "Not saved yet:\n" + string.Join("\n", problems); return; }
            _modSave.Enabled = false;
            try
            {
                await Client.SaveInstallConfig(v.Id, _mod);
                v.HasConfig = true;
                v.Config = _mod;
                _modResult.ForeColor = Theme.Good;
                _modResult.Text = $"Saved on {_modGame.SelectedItem} ({v.Platform} {v.Version}). Players' Helpers use it from now on.";
            }
            catch (LockError e) { _modResult.ForeColor = Theme.Warn; _modResult.Text = e.Status == 403 ? "Paidscripts said no: only the scripter who made this post (or an admin) can save its install settings." : e.Message; }
            finally { _modSave.Enabled = true; }
        }
    }
}
