// Game tools page: one shared EDI (and the newest CubiLink) for every modded game. The helper finds the tools in
// game folders, shows every change before making it, backs up what it replaces, and can undo each setup.
// It never starts EDI, a game or any other program.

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
        readonly ListView _gameList = DarkList();
        readonly Label _toolsInfo = Theme.Label("", Theme.Small, Theme.Text, 700);
        readonly Label _gameStatus = Theme.Label("", Theme.Small, Theme.Muted, 700);
        readonly PsButton _gameAdd = new("Add a game folder..."), _gameFind = new("Find games in a folder..."),
            _gameSetup = new("Set up this game", primary: true), _gameSetupAll = new("Set up all games"),
            _gameUndo = new("Undo its last setup"), _gameSaveDevices = new("Save CubiLink settings from this game"),
            _gameOpen = new("Open its folder"), _gameRemove = new("Take it off the list"),
            _toolsOpen = new("Open the tools folder"), _toolsEmpty = new("Empty backups"), _gameCheck = new("Check again");
        List<GameScan> _games = new();
        GameTools _tools;

        GameTools Tools => _tools ??= new GameTools(_settings.ToolsFolder);

        Control GamesPage()
        {
            _gameList.Columns.Add("Game", 250);
            _gameList.Columns.Add("Tools", 170);
            _gameList.Columns.Add("What's left to do", 260);
            _gameList.Width = 684;
            _gameList.SelectedIndexChanged += (_, _) => RefreshGameButtons();

            _gameAdd.Click += (_, _) =>
            {
                var p = PickFolder("Pick a game folder (the one with the game's .exe and its Edi or BepInEx folder)");
                if (p == null) return;
                var g = GameTools.Scan(p);
                if (!g.IsGame) { GameSays("No EDI or CubiLink found in that folder. Pick the game's main folder, the one with its Edi or BepInEx folder.", Theme.Warn); return; }
                AddGames(new[] { g });
            };
            _gameFind.Click += (_, _) =>
            {
                var p = PickFolder("Pick a folder that has your modded games in it");
                if (p == null) return;
                var found = GameTools.FindGames(p);
                if (found.Count == 0) { GameSays("No games with EDI or CubiLink in that folder or the folders right inside it.", Theme.Warn); return; }
                AddGames(found);
            };
            _gameCheck.Click += (_, _) => { RefreshGames(); GameSays("Checked your games again."); };
            _gameSetup.Click += (_, _) => { if (SelectedGame is { } g) SetUp(Tools.PlanAll(new[] { g })); };
            _gameSetupAll.Click += (_, _) => SetUp(Tools.PlanAll(_games));
            _gameUndo.Click += (_, _) =>
            {
                if (SelectedGame is not { } g) return;
                var log = Tools.Logs(g.Folder).FirstOrDefault();
                if (log == null) return;
                var what = string.Join("\n", log.Changes.Select(c => "  " + c.Path).Distinct());
                if (MessageBox.Show(this, $"Put back what the helper changed for {g.Name} on {log.When:g}?\n\n{what}", "Game tools", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                try { GameSays(Tools.Undo(log), Theme.Good); }
                catch (LockError e) { GameSays(e.Message, Theme.Warn); }
                RefreshGames();
            };
            _gameSaveDevices.Click += (_, _) =>
            {
                if (SelectedGame is not { } g) return;
                var d = GameTools.DevicesFrom(g);
                if (d == null) { GameSays("This game has no CubiLink 3 settings file yet. Start it once with CubiLink and set up your device there first.", Theme.Warn); return; }
                Tools.SaveDevices(d);
                GameSays($"Saved your CubiLink device settings ({d.Describe()}) from {g.Name}. Set up your other CubiLink games to fill them in.", Theme.Good);
                RefreshGames();
            };
            _gameOpen.Click += (_, _) => { if (SelectedGame is { } g) OpenFolder(g.Folder); };
            _gameRemove.Click += (_, _) =>
            {
                if (SelectedGame is not { } g) return;
                _settings.GameFolders.RemoveAll(f => SamePath(f, g.Folder));
                SaveSettings(); RefreshGames();
                GameSays($"Took {g.Name} off the list. Nothing in its folder changed.");
            };
            _toolsOpen.Click += (_, _) => OpenFolder(Tools.Root);
            _toolsEmpty.Click += (_, _) =>
            {
                var size = Tools.SpaceUsed(Tools.BackupFolder) + Tools.SpaceUsed(Tools.OlderFolder);
                if (MessageBox.Show(this, $"Delete the backups and older tool copies ({GameTools.Size(size)})?\n\nAfter this, Undo can't bring back files that were only kept there.", "Game tools", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
                try { GameSays($"Freed {GameTools.Size(Tools.EmptyBackups())}.", Theme.Good); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { GameSays("Couldn't empty all of it: " + e.Message, Theme.Warn); }
                RefreshGames();
            };

            var page = Page("Game tools", "For modded games that use EDI or CubiLink. The helper keeps one copy of each tool for all your games and sets each game up to use it. You see every change first, and each setup can be undone. The helper never starts EDI or a game for you.",
                CardOf(Theme.Heading("Your shared tools"),
                    Theme.Label("Game mods talk to EDI on your PC, so one EDI is enough for every game. Each game keeps its own EdiConfig.json and Gallery, and a shortcut in its Edi folder opens the shared EDI with that game loaded. CubiLink lives inside each game, so the helper keeps the newest one here and updates your games to it.", Theme.Small, Theme.Muted, 700),
                    _toolsInfo, Row(_toolsOpen, _toolsEmpty)),
                CardOf(Theme.Heading("Your games"),
                    Theme.Label("Add your modded games here. Pick one to see what the helper would do for it, then set it up.", Theme.Small, Theme.Muted, 700),
                    Row(_gameAdd, _gameFind, _gameCheck), _gameList,
                    Row(_gameSetup, _gameSetupAll, _gameUndo),
                    Row(_gameSaveDevices, _gameOpen, _gameRemove), _gameStatus));
            RefreshGames();
            return page;
        }

        GameScan SelectedGame => _gameList.SelectedItems.Count > 0 ? _gameList.SelectedItems[0].Tag as GameScan : null;

        string PickFolder(string why)
        {
            using var dlg = new FolderBrowserDialog { Description = why, UseDescriptionForTitle = true };
            return dlg.ShowDialog(this) == DialogResult.OK ? dlg.SelectedPath : null;
        }

        void GameSays(string text, Color? color = null) { _gameStatus.Text = text; _gameStatus.ForeColor = color ?? Theme.Muted; }

        void AddGames(IEnumerable<GameScan> found)
        {
            var added = 0;
            foreach (var g in found)
                if (!_settings.GameFolders.Any(f => SamePath(f, g.Folder))) { _settings.GameFolders.Add(g.Folder); added++; }
            SaveSettings(); RefreshGames();
            GameSays(added == 0 ? "Those games are already on the list." : $"Added {added} game(s). Pick one to see what the helper would do, or press Set up all games.", Theme.Good);
        }

        void RefreshGames()
        {
            var keep = SelectedGame?.Folder;
            _games = _settings.GameFolders.Where(Directory.Exists).Select(GameTools.Scan).ToList();
            var plans = Tools.PlanAll(_games);
            _gameList.BeginUpdate();
            _gameList.Items.Clear();
            foreach (var g in _games.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var p = plans.First(x => x.Game == g);
                var tools = new List<string>();
                if (g.IsEdiOnly) tools.Add($"EDI {Short(g.EdiVersion)} (a copy of EDI)");
                else if (g.HasEdi) tools.Add(g.EdiExe != null ? $"EDI {Short(g.EdiVersion)} (own copy)" : "EDI (shared)");
                if (g.HasCubi) tools.Add($"CubiLink {Short(g.CubiVersion)}");
                var left = p.Steps.Count > 0 ? $"{p.Steps.Count} change(s) to make" : p.Notes.Any(n => n.Warn) ? "Needs a look" : "All set";
                var item = new ListViewItem(new[] { g.Name, string.Join(", ", tools), left }) { Tag = g, ToolTipText = g.Folder };
                if (p.Steps.Count == 0 && !p.Notes.Any(n => n.Warn)) item.SubItems[2].ForeColor = Theme.Good;
                _gameList.Items.Add(item);
                if (SamePath(g.Folder, keep)) item.Selected = true;
            }
            var missing = _settings.GameFolders.Count(f => !Directory.Exists(f));
            if (_games.Count == 0) _gameList.Items.Add(new ListViewItem("No games yet. Add a game folder, or find games in a folder.") { ForeColor = Theme.Faint });
            _gameList.EndUpdate();
            FitHeight(_gameList);

            var t = Tools;
            var edi = t.SharedEdiVersion; var cubi = t.SharedCubiVersion; var dev = t.LoadDevices();
            var backups = t.SpaceUsed(t.BackupFolder) + t.SpaceUsed(t.OlderFolder);
            _toolsInfo.Text = (edi != null ? $"EDI {Short(edi)}" : "EDI: none yet") + "    "
                + (cubi != null ? $"CubiLink {Short(cubi)}" : "CubiLink: none yet") + "    "
                + (dev != null ? $"CubiLink devices: {dev.Describe()} (from {dev.From})" : "CubiLink devices: not saved yet")
                + $"\nFolder: {t.Root}" + (backups > 0 ? $"    Backups: {GameTools.Size(backups)}" : "")
                + (missing > 0 ? $"\n{missing} game folder(s) on the list are gone (moved or deleted)." : "");
            _toolsEmpty.Enabled = backups > 0;
            _gameSetupAll.Enabled = plans.Any(p => p.Steps.Count > 0);
            RefreshGameButtons();
        }

        void RefreshGameButtons()
        {
            var g = SelectedGame;
            _gameSetup.Enabled = g != null;
            _gameUndo.Enabled = g != null && Tools.Logs(g.Folder).Count > 0;
            _gameSaveDevices.Enabled = g?.CubiCfg != null;
            _gameOpen.Enabled = _gameRemove.Enabled = g != null;
        }

        static string Short(Version v) => v == null ? "?" : v.Build >= 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : v.ToString();

        /// <summary>Shows every change for the games and makes the ticked ones, game by game.</summary>
        void SetUp(List<ToolPlan> plans)
        {
            if (plans.All(p => p.Steps.Count == 0))
            {
                var notes = plans.SelectMany(p => p.Notes.Select(n => (plans.Count > 1 ? p.Game.Name + ": " : "") + n.Text)).ToList();
                GameSays(notes.Count > 0 ? string.Join("\n", notes) : "Nothing to do: everything is set up.", notes.Count > 0 && plans.Any(p => p.Notes.Any(n => n.Warn)) ? Theme.Warn : Theme.Good);
                return;
            }
            using (var dlg = new SetupDialog(plans))
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var said = new List<string>();
            UseWaitCursor = true;
            try
            {
                foreach (var p in plans.Where(p => p.Steps.Any(s => s.On)))
                {
                    var who = plans.Count > 1 ? p.Game.Name + ": " : "";
                    try { said.AddRange(Tools.Apply(p).Select(s => who + s)); }
                    catch (LockError e) { said.Add(who + e.Message); }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { said.Add(who + "Something went wrong: " + e.Message); }
                }
            }
            finally { UseWaitCursor = false; }
            RefreshGames();
            GameSays(string.Join("\n", said), Theme.Good);
        }

        /// <summary>The list of changes, with a tick box for each. Nothing happens until "Make these changes".</summary>
        sealed class SetupDialog : Form
        {
            public SetupDialog(List<ToolPlan> plans)
            {
                Text = plans.Count == 1 ? "Set up " + plans[0].Game.Name : "Set up your games";
                BackColor = Theme.Bg; ForeColor = Theme.Text; Font = Theme.Body;
                FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; StartPosition = FormStartPosition.CenterParent;
                ClientSize = new Size(700, 560);
                Theme.DarkTitleBar(this);
                var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Dock = DockStyle.Fill, Padding = new Padding(18, 14, 18, 8), BackColor = Theme.Bg };
                col.Controls.Add(Theme.Label("Here is everything the helper would change. Untick anything you don't want. Files it replaces or removes are backed up first, and you can undo it later.", Theme.Small, Theme.Muted, 640));
                foreach (var p in plans.Where(p => p.Steps.Count > 0 || p.Notes.Count > 0))
                {
                    if (plans.Count > 1) col.Controls.Add(new Label { Text = p.Game.Name, Font = Theme.Bold, ForeColor = Theme.Accent, AutoSize = true, Margin = new Padding(0, 12, 0, 2) });
                    foreach (var s in p.Steps)
                    {
                        var box = new CheckBox { Text = s.Title, Checked = s.On, AutoSize = true, MaximumSize = new Size(640, 0), ForeColor = Theme.Text, Margin = new Padding(0, 6, 0, 0) };
                        box.CheckedChanged += (_, _) => s.On = box.Checked;
                        col.Controls.Add(box);
                        col.Controls.Add(new Label { Text = s.Detail, Font = Theme.Small, ForeColor = Theme.Muted, AutoSize = true, MaximumSize = new Size(620, 0), Margin = new Padding(20, 0, 0, 4) });
                    }
                    foreach (var n in p.Notes)
                        col.Controls.Add(new Label { Text = n.Text, Font = Theme.Small, ForeColor = n.Warn ? Theme.Warn : Theme.Faint, AutoSize = true, MaximumSize = new Size(640, 0), Margin = new Padding(0, 6, 0, 2) });
                }
                var ok = new PsButton("Make these changes", primary: true) { DialogResult = DialogResult.OK };
                var cancel = new PsButton("Cancel") { DialogResult = DialogResult.Cancel };
                var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 56, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(14, 10, 14, 10), BackColor = Theme.Bg2 };
                bar.Controls.Add(ok); bar.Controls.Add(cancel);
                Controls.Add(col); Controls.Add(bar);
                AcceptButton = ok; CancelButton = cancel;
            }
        }
    }
}
