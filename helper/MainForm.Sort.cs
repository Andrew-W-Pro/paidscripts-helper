// The "Sort files" page: put scripts and their videos into folders by what Paidscripts knows about them,
// in the order the user drags the levels into (for example Scripter, then Studio, then Character).
// Sort a folder, drop files on the page, or let the helper watch download folders and sort by itself.
// Anything that does not line up stays where it is and is listed under "Left as they were".

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        readonly TextBox _sortRoot = Theme.Input(460);
        readonly PsButton _sortRootBrowse = new("Browse...");
        LevelLane _lane;
        readonly FlowLayoutPanel _levelPool = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 6), MaximumSize = new Size(700, 0) };
        readonly CheckBox _sortUnknown = new() { Text = "When a script has nothing for a level, put it in an \"Unknown\" folder (otherwise that level is skipped)", AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 4, 0, 6) };
        readonly Label _sortPreview = Theme.Label("", Theme.Small, Theme.Muted, 700);
        readonly PsButton _sortFolder = new("Sort a folder...", true), _sortUndo = new("Undo the last sort");
        readonly Panel _dropZone = new() { Size = new Size(700, 74), AllowDrop = true, Margin = new Padding(0, 6, 0, 10), Cursor = Cursors.Hand };
        readonly ListView _watchList = DarkList();
        readonly PsButton _addWatch = new("Add a download folder..."), _removeWatch = new("Remove");
        readonly CheckBox _sortAuto = new() { Text = "Sort new scripts and videos in these folders by themselves", AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 4, 0, 6) };
        readonly Label _sortStatus = Theme.Label("", null, Theme.Text, 700);
        readonly ListView _leftList = DarkList();
        readonly PsButton _leftOpen = new("Show in folder"), _leftClear = new("Clear the list");
        readonly Dictionary<string, SortLeft> _left = new(StringComparer.OrdinalIgnoreCase);
        readonly List<FileSystemWatcher> _watchers = new();
        readonly System.Windows.Forms.Timer _watchTimer = new() { Interval = 8000 };
        List<string> _tagGroups = new();
        bool _sorting, _dropHover;

        string SortLogs => _data.Sub("sort-logs");

        // ---- Workflows: each has its own folder, the scripts it takes (by tags) and its own layout.
        int _flowIndex;
        readonly FlowLayoutPanel _flowPills = new() { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 6), MaximumSize = new Size(700, 0) };
        readonly TextBox _flowName = Theme.Input(260);
        readonly PsButton _flowEarlier = new("Try it earlier"), _flowLater = new("Try it later"), _flowDelete = new("Delete this workflow");
        LevelLane _onlyLane, _notLane;

        List<SortWorkflow> Flows => _settings.EnsureWorkflows();
        SortWorkflow Flow => Flows[Math.Clamp(_flowIndex, 0, Flows.Count - 1)];
        IEnumerable<string> FlowRoots => Flows.Select(f => f.Root).Where(r => !string.IsNullOrWhiteSpace(r));

        Control WorkflowCard()
        {
            _onlyLane = new LevelLane(() => Flow.OnlyTags, "level:tag") { EmptyText = "Every script (drag tags here from the tag list to take only scripts with one of them)" };
            _notLane = new LevelLane(() => Flow.NotTags, "level:tag") { EmptyText = "Nothing left out (drag tags here to skip scripts that have them)" };
            _onlyLane.Changed += () => { SaveSettings(); RefreshFlows(); };
            _notLane.Changed += () => { SaveSettings(); RefreshFlows(); };
            _flowName.Leave += (_, _) => RenameFlow();
            _flowName.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; RenameFlow(); } };
            _flowEarlier.Click += (_, _) =>
            {
                if (_flowIndex <= 0) return;
                var f = Flow; Flows.RemoveAt(_flowIndex); _flowIndex--; Flows.Insert(_flowIndex, f);
                SaveSettings(); RefreshFlows();
            };
            _flowLater.Click += (_, _) =>
            {
                if (_flowIndex >= Flows.Count - 1) return;
                var f = Flow; Flows.RemoveAt(_flowIndex); _flowIndex++; Flows.Insert(_flowIndex, f);
                SaveSettings(); RefreshFlows();
            };
            _flowDelete.Click += (_, _) =>
            {
                if (Flows.Count <= 1) return;
                if (MessageBox.Show(this, $"Delete the workflow \"{Flow.Name}\"? Files it already sorted stay where they are.", "Sort files", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                Flows.RemoveAt(_flowIndex); _flowIndex = Math.Max(0, _flowIndex - 1);
                SaveSettings(); RefreshFlows();
            };
            return CardOf(Theme.Heading("Workflows"),
                Theme.Label("Make one workflow per kind of video, like Hentai in one folder and real videos in another. They are tried in order, 1 first: a script goes to the first workflow that takes it, and if that one does not, it moves on to the next. Use Try it earlier and Try it later to change the order. Tags can be used in as many workflows as you like.", Theme.Small, Theme.Muted, 700),
                _flowPills,
                Theme.Label("Name", Theme.Bold, Theme.Text), Row(_flowName), Row(_flowEarlier, _flowLater, _flowCopy, _flowDelete),
                Theme.Label("Takes scripts with any of these tags", Theme.Bold, Theme.Text), _onlyLane,
                Theme.Label("But never scripts with these tags", Theme.Bold, Theme.Text), _notLane,
                Theme.Label("Sorts into", Theme.Bold, Theme.Text), Row(_sortRoot, _sortRootBrowse));
        }

        void RefreshFlows()
        {
            _flowPills.SuspendLayout();
            foreach (Control c in _flowPills.Controls.Cast<Control>().ToList()) c.Dispose();
            _flowPills.Controls.Clear();
            for (var i = 0; i < Flows.Count; i++)
            {
                var at = i;
                var pill = new Pill($"{i + 1}. {(Flows[i].Name.Length > 0 ? Flows[i].Name : "(no name)")}") { Selected = i == _flowIndex };
                pill.Click += (_, _) => { RenameFlow(); _flowIndex = at; RefreshFlows(); };
                _flowPills.Controls.Add(pill);
            }
            var add = new Pill("+ New workflow") { Dim = true };
            add.Click += (_, _) =>
            {
                RenameFlow();
                var n = Flows.Count + 1;
                Flows.Add(new SortWorkflow { Name = "Workflow " + n, Levels = Flow.Levels.ToList() });
                _flowIndex = Flows.Count - 1;
                SaveSettings(); RefreshFlows();
                _flowName.Focus(); _flowName.SelectAll();
            };
            _flowPills.Controls.Add(add);
            _flowPills.ResumeLayout();
            _flowName.Text = Flow.Name;
            _flowEarlier.Enabled = _flowIndex > 0;
            _flowLater.Enabled = _flowIndex < Flows.Count - 1;
            _flowDelete.Enabled = Flows.Count > 1;
            _sortRoot.Text = Flow.Root ?? "";
            _sortUnknown.Checked = Flow.Unknown;
            _onlyLane.Invalidate();
            _notLane.Invalidate();
            RefreshSortLevels();
        }

        void RenameFlow()
        {
            var name = (_flowName.Text ?? "").Trim();
            if (name.Length == 0 || name == Flow.Name) { _flowName.Text = Flow.Name; return; }
            Flow.Name = name.Length > 40 ? name[..40] : name;
            SaveSettings();
            RefreshFlows();
        }

        Control SortPage()
        {
            _lane = new LevelLane(() => Flow.Levels);
            _lane.Changed += () => { SaveSettings(); RefreshSortLevels(); };
            _sortRoot.ReadOnly = true;
            var workflows = WorkflowCard();
            _sortAuto.Checked = _settings.SortAuto;
            _watchList.Columns.Add("Download folders the helper watches", 680);
            _watchList.Width = 684;
            _leftList.Columns.Add("File", 260);
            _leftList.Columns.Add("Why it was left", 420);
            _leftList.Width = 684;
            _leftList.ShowItemToolTips = true;

            var page = Page("Sort files", "Put your scripts and their videos into folders, using what Paidscripts knows about each script.",
                workflows,
                LeftoversCard(),
                CardOf(Theme.Heading("Folder layout of this workflow"),
                    Theme.Label("Drag the levels into the order you want your folders in. Click a level below to add it, and the x on a level to take it away. A group like Series or Character uses the script's tag in that group (Series then Character makes Overwatch \\ Tracer). Single tags come from the list further down.", Theme.Small, Theme.Muted, 700),
                    _lane, _levelPool, _sortPreview, Row(_layoutClear), _sortUnknown),
                TagsCard(),
                PreviewCard(),
                CardOf(Theme.Heading("Sort now"),
                    Theme.Label("Pick a folder, or drop scripts, videos or folders below. Scripts are looked up first, then each one moves together with its video. You see what will happen before anything moves.", Theme.Small, Theme.Muted, 700),
                    Row(_sortFolder, _sortUndo), _dropZone, _sortStatus),
                StartOverCard(),
                CardOf(Theme.Heading("Sort downloads by themselves"),
                    Theme.Label("The helper watches these folders. When a script and its video are both there and done downloading, they are sorted right away.", Theme.Small, Theme.Muted, 700),
                    _watchList, Row(_addWatch, _removeWatch), _sortAuto),
                CardOf(Theme.Heading("Left as they were"),
                    Theme.Label("Files that did not line up are not touched. Here is why, so you can sort them out.", Theme.Small, Theme.Muted, 700),
                    _leftList, Row(_leftOpen, _leftClear)));

            _dropZone.Paint += (_, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Theme.BackOf(_dropZone.Parent));
                var r = new RectangleF(1, 1, _dropZone.Width - 3, _dropZone.Height - 3);
                using var path = Theme.Rounded(r, 12);
                using (var b = new SolidBrush(_dropHover ? Theme.Panel2 : Theme.Bg2)) g.FillPath(b, path);
                using (var pen = new Pen(_dropHover ? Theme.Accent : Theme.Line, 1.5f) { DashStyle = DashStyle.Dash }) g.DrawPath(pen, path);
                TextRenderer.DrawText(g, "Drop scripts, videos or folders here", Theme.Bold, Rectangle.Round(r), _dropHover ? Theme.Accent : Theme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            };
            _dropZone.DragEnter += (_, e) => { if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) { e.Effect = DragDropEffects.Move; _dropHover = true; _dropZone.Invalidate(); } };
            _dropZone.DragLeave += (_, _) => { _dropHover = false; _dropZone.Invalidate(); };
            _dropZone.DragDrop += async (_, e) =>
            {
                _dropHover = false; _dropZone.Invalidate();
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] dropped) await SortNow(FileSorter.WithPartners(dropped), true, dropped.Where(Directory.Exists));
            };
            _dropZone.Click += (_, _) => _sortFolder.PerformClick();

            _sortRootBrowse.Click += (_, _) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "Pick the folder your sorted scripts and videos go into", UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                Flow.Root = dlg.SelectedPath;
                _sortRoot.Text = dlg.SelectedPath;
                SaveSettings();
                RefreshSortLevels();
            };
            _sortUnknown.CheckedChanged += (_, _) => { if (Flow.Unknown == _sortUnknown.Checked) return; Flow.Unknown = _sortUnknown.Checked; SaveSettings(); RefreshSortLevels(); };
            _sortFolder.Click += async (_, _) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "Pick a folder to sort (its subfolders too)", UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                await SortNow(FileSorter.FilesIn(dlg.SelectedPath, true), true, new[] { dlg.SelectedPath });
            };
            _sortUndo.Click += (_, _) => UndoSort();
            WireQuickLayout();
            _addWatch.Click += (_, _) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "Pick a folder your downloads land in", UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (FlowRoots.Any(r => SamePath(dlg.SelectedPath, r))) { SortSays("That is the folder you sort into. Pick the folder your downloads land in.", Theme.Warn); return; }
                if (!_settings.SortWatch.Any(f => SamePath(f, dlg.SelectedPath))) _settings.SortWatch.Add(dlg.SelectedPath);
                if (_settings.SortWatch.Count == 1 && !_settings.SortAuto) _sortAuto.Checked = true; // first folder: they want it on
                SaveSettings();
                RefreshWatch();
            };
            _removeWatch.Click += (_, _) =>
            {
                foreach (ListViewItem it in _watchList.SelectedItems) if (it.Tag is string f) _settings.SortWatch.Remove(f);
                SaveSettings();
                RefreshWatch();
            };
            _watchList.SelectedIndexChanged += (_, _) => _removeWatch.Enabled = _watchList.SelectedItems.Count > 0 && _watchList.SelectedItems[0].Tag is string;
            _sortAuto.CheckedChanged += (_, _) => { _settings.SortAuto = _sortAuto.Checked; SaveSettings(); RefreshWatch(); };
            _watchTimer.Tick += async (_, _) => { _watchTimer.Stop(); await SortWatched(); };
            _leftList.SelectedIndexChanged += (_, _) => _leftOpen.Enabled = _leftList.SelectedItems.Count > 0;
            _leftOpen.Click += (_, _) =>
            {
                if (_leftList.SelectedItems.Count > 0 && _leftList.SelectedItems[0].Tag is string f && File.Exists(f))
                    try { System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + f + "\""); } catch { }
            };
            _leftClear.Click += (_, _) => { _left.Clear(); RefreshLeft(); };

            RefreshFlows();
            RefreshWatch();
            RefreshLeft();
            _ = LoadTagGroups();
            return page;
        }

        async Task LoadTagGroups()
        {
            try { _tagGroups = await Client.TagGroups(); } catch (LockError) { }
            RefreshSortLevels();
        }

        void RefreshSortLevels()
        {
            _lane.Invalidate();
            _levelPool.SuspendLayout();
            foreach (Control c in _levelPool.Controls.Cast<Control>().ToList()) c.Dispose();
            _levelPool.Controls.Clear();
            var all = new[] { FileSorter.Scripter, FileSorter.Post }.Concat(_tagGroups);
            foreach (var level in all.Where(l => !Flow.Levels.Any(x => string.Equals(x, l, StringComparison.OrdinalIgnoreCase))))
            {
                var pill = new Pill("+ " + FileSorter.LevelLabel(level)) { Dim = true, Tag = level };
                DragOut(pill, "level:" + level);
                pill.Click += (_, _) => { Flow.Levels.Add(level); SaveSettings(); RefreshSortLevels(); };
                _levelPool.Controls.Add(pill);
            }
            if (_tagGroups.Count == 0)
                _levelPool.Controls.Add(Theme.Label("More levels (like Studio or Character) show up here once the site has them.", Theme.Small, Theme.Faint, 600));
            _levelPool.ResumeLayout();

            var root = string.IsNullOrWhiteSpace(Flow.Root) ? "(pick the folder under Sorts into)" : Flow.Root.TrimEnd('\\');
            var levels = Flow.Levels.Select(FileSorter.LevelLabel).ToList();
            _sortPreview.Text = "Your files will go to:  " + string.Join(" \\ ", new[] { root }.Concat(levels.Count == 0 ? new[] { "(all in one folder)" } : levels)) + " \\ Video.mp4 and Video.funscript";
            _sortFolder.Enabled = FlowRoots.Any();
            _sortUndo.Enabled = FileSorter.LastLog(SortLogs) != null;
            RefreshStartOver();
        }

        void SortSays(string text, Color? color = null) { _sortStatus.ForeColor = color ?? Theme.Text; _sortStatus.Text = text; }

        /// <summary>Looks everything up, shows what will happen (when asked to), then moves the pairs.</summary>
        async Task<SortResult> SortNow(List<string> files, bool askFirst, IEnumerable<string> keepFolders = null)
        {
            if (_sorting) { if (askFirst) SortSays("A sort is running. Try again in a moment.", Theme.Warn); return null; }
            if (!FlowRoots.Any()) { SortSays("Pick the folder to sort into first (under Sorts into).", Theme.Warn); return null; }
            _sorting = true;
            _sortFolder.Enabled = false;
            try
            {
                if (askFirst) SortSays($"Looking up {files.Count} files on Paidscripts...");
                var client = Client;
                var plan = await Task.Run(() => FileSorter.Plan(files, _settings, items => client.Lookup(items), null, useLeftovers: askFirst)); // the last stop is for sorts you start yourself
                if (plan.Pairs == 0)
                {
                    AddLeft(plan.Left);
                    if (askFirst) SortSays(plan.Left.Count == 0 ? "Everything here is already sorted." : $"Nothing to move. {plan.Left.Count} file(s) did not line up: see Left as they were.", plan.Left.Count == 0 ? Theme.Good : Theme.Warn);
                    return null;
                }
                if (askFirst)
                {
                    var moves = plan.Moves.ToList();
                    var sample = string.Join("\n", plan.Groups.Take(6).Select(g => (g.Workflow != null ? $"  {g.Stem}  ->  {g.Workflow.Name}: {Rel(g.Workflow.Root, g.Target)}" : $"  {g.Stem}  ->  Last stop: {g.Leftover}")));
                    var more = plan.Groups.Count > 6 ? $"\n  and {plan.Groups.Count - 6} more" : "";
                    var leftNote = plan.Left.Count > 0 ? $"\n\n{plan.Left.Count} file(s) don't line up and stay where they are." : "";
                    if (MessageBox.Show(this, $"Move {plan.Pairs} script(s) with their videos ({moves.Count} files)?\n\n{sample}{more}{leftNote}\n\nYou can undo this afterwards.",
                        "Sort files", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) { SortSays("Nothing was moved."); return null; }
                }
                var result = await Task.Run(() => FileSorter.Run(plan, SortLogs, (keepFolders ?? Array.Empty<string>()).Concat(_settings.SortWatch).Concat(FlowRoots).Append(_settings.SortLeftovers)));
                AddLeft(result.Left);
                KeepSortedFolderFindable();
                SortSays($"Sorted {result.PairsMoved} script(s) with their videos ({result.FilesMoved} files)." + (result.Left.Count > 0 ? $" {result.Left.Count} file(s) were left as they were." : ""), Theme.Good);
                _data.Forget(); // players look again
                return result;
            }
            catch (LockError e) { if (e.SignedOut) SignedOutBySite(); SortSays(e.Message, Theme.Warn); return null; }
            finally { _sorting = false; RefreshSortLevels(); }
        }

        static string Rel(string root, string path)
        {
            try { var r = Path.GetRelativePath(root, path); return r == "." ? "(the sorted folder)" : r; } catch { return path; }
        }

        /// <summary>Players find sorted scripts: the sorted folder is one of the script folders (and on the drive, if the drive is used).</summary>
        void KeepSortedFolderFindable()
        {
            foreach (var root in FlowRoots.ToList())
            {
                if (!_settings.ScriptFolders.Any(f => SamePath(f.Path, root))) _settings.ScriptFolders.Add(new ScriptFolder { Path = root, Subfolders = true });
                else foreach (var f in _settings.ScriptFolders.Where(f => SamePath(f.Path, root))) f.Subfolders = true;
                if (_settings.DriveFolders.Count > 0 && !_settings.DriveFolders.Any(f => SamePath(f, root))) _settings.DriveFolders.Add(root);
            }
            SaveSettings();
        }

        void UndoSort()
        {
            var log = FileSorter.LastLog(SortLogs);
            if (log == null) return;
            if (MessageBox.Show(this, "Put every file from the last sort back where it was?", "Undo the last sort", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try
            {
                var (back, skipped) = FileSorter.Undo(log);
                SortSays($"Put {back} file(s) back." + (skipped > 0 ? $" {skipped} had been moved or replaced since, so they were left alone." : ""), Theme.Good);
                _data.Forget();
            }
            catch (Exception e) { SortSays("Could not undo: " + e.Message, Theme.Warn); }
            RefreshSortLevels();
        }

        void AddLeft(IEnumerable<SortLeft> items)
        {
            foreach (var l in items) _left[l.Path] = l;
            foreach (var k in _left.Keys.Where(k => !File.Exists(k)).ToList()) _left.Remove(k); // sorted or moved since
            RefreshLeft();
        }

        void RefreshLeft()
        {
            _leftList.BeginUpdate();
            _leftList.Items.Clear();
            foreach (var l in _left.Values.OrderBy(l => l.Waiting).ThenBy(l => l.Path))
            {
                var it = new ListViewItem(Path.GetFileName(l.Path)) { Tag = l.Path, ForeColor = l.Waiting ? Theme.Muted : Theme.Warn, ToolTipText = l.Path };
                it.SubItems.Add(l.Reason);
                _leftList.Items.Add(it);
            }
            if (_left.Count == 0) _leftList.Items.Add(new ListViewItem("Nothing here: everything lined up.") { ForeColor = Theme.Faint });
            _leftList.EndUpdate();
            FitHeight(_leftList);
            _leftOpen.Enabled = false;
            _leftClear.Enabled = _left.Count > 0;
        }

        // ---- Watching download folders

        void RefreshWatch()
        {
            _watchList.BeginUpdate();
            _watchList.Items.Clear();
            foreach (var f in _settings.SortWatch)
                _watchList.Items.Add(new ListViewItem(f) { Tag = f, ForeColor = Directory.Exists(f) ? Theme.Text : Theme.Bad });
            if (_settings.SortWatch.Count == 0) _watchList.Items.Add(new ListViewItem("No download folders yet") { ForeColor = Theme.Faint });
            _watchList.EndUpdate();
            FitHeight(_watchList);
            _removeWatch.Enabled = false;

            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
            if (!_settings.SortAuto || !FlowRoots.Any() || !SignedIn) return;
            foreach (var folder in _settings.SortWatch.Where(Directory.Exists))
            {
                try
                {
                    var w = new FileSystemWatcher(folder) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite };
                    w.Created += (_, _) => Poke();
                    w.Renamed += (_, _) => Poke();
                    w.Changed += (_, _) => Poke();
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch { }
            }
            Poke(); // anything already waiting there
        }

        /// <summary>Something changed in a download folder: sort a few seconds after things go quiet.</summary>
        void Poke()
        {
            if (InvokeRequired) { try { BeginInvoke(new Action(Poke)); } catch { } return; }
            _watchTimer.Stop();
            _watchTimer.Start();
        }

        async Task SortWatched()
        {
            if (!_settings.SortAuto || !SignedIn || _sorting) { if (_sorting) Poke(); return; }
            var roots = FlowRoots.Select(r => Path.GetFullPath(r).TrimEnd('\\') + "\\").ToList();
            var files = _settings.SortWatch.Where(Directory.Exists).SelectMany(f => FileSorter.FilesIn(f, true))
                .Where(f => !roots.Any(r => Path.GetFullPath(f).StartsWith(r, StringComparison.OrdinalIgnoreCase))).ToList();
            if (files.Count == 0) return;
            var result = await SortNow(files, false, _settings.SortWatch);
            if (result != null && result.PairsMoved > 0 && _tray != null && !Visible)
                _tray.ShowBalloonTip(4000, "Paidscripts Helper", $"Sorted {result.PairsMoved} new script(s) with their videos.", ToolTipIcon.Info);
            // Downloads still going: look again in a minute.
            if (_left.Values.Any(l => l.Waiting && files.Contains(l.Path))) { _watchTimer.Interval = 60000; _watchTimer.Start(); }
            else _watchTimer.Interval = 8000;
        }
    }

    /// <summary>The folder levels as chips in a row. Drag a chip to move it, drag a level in from below, click x to take it away.</summary>
    sealed class LevelLane : Control
    {
        readonly Func<List<string>> _levels;
        public event Action Changed;
        readonly List<(Rectangle chip, Rectangle x)> _boxes = new();
        int _insertAt = -1, _dragFrom = -1, _hoverX = -1;
        Point _downAt;

        readonly string _accepts, _id = Guid.NewGuid().ToString("N")[..8];
        public string EmptyText { get; set; } = "Drag levels here (or click one below). With none, everything goes into one folder.";

        /// <summary>accepts: the kind of thing that can be dragged in from outside ("level" or "tag").</summary>
        public LevelLane(Func<List<string>> levels, string accepts = "level")
        {
            _levels = levels;
            _accepts = accepts + ":";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Size = new Size(700, 52);
            Margin = new Padding(0, 6, 0, 6);
            AllowDrop = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.BackOf(Parent));
            var k = DeviceDpi / 96f;
            var lane = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var lp = Theme.Rounded(lane, 12))
            {
                using var b = new SolidBrush(Theme.Bg2); g.FillPath(b, lp);
                using var pen = new Pen(_insertAt >= 0 ? Theme.Accent : Theme.Line); g.DrawPath(pen, lp);
            }
            _boxes.Clear();
            var levels = _levels();
            var x = (int)(10 * k);
            var h = (int)(32 * k);
            var y = (Height - h) / 2;
            if (levels.Count == 0)
                TextRenderer.DrawText(g, EmptyText, Theme.Small, new Rectangle(x, 0, Width - 2 * x, Height), Theme.Faint, TextFormatFlags.VerticalCenter);
            for (var i = 0; i < levels.Count; i++)
            {
                if (i == _insertAt) DrawCaret(g, x - (int)(6 * k), y, h);
                var label = $"{i + 1}. {FileSorter.LevelLabel(levels[i])}";
                var w = TextRenderer.MeasureText(label, Theme.SmallBold).Width + (int)(44 * k);
                var chip = new Rectangle(x, y, w, h);
                var xBox = new Rectangle(chip.Right - (int)(24 * k), chip.Y + (h - (int)(18 * k)) / 2, (int)(18 * k), (int)(18 * k));
                _boxes.Add((chip, xBox));
                // Groups and Scripter/Post are filled; single tags are outlined, so you can tell them apart.
                var isTag = FileSorter.IsTagLevel(levels[i]);
                var ink = isTag ? Theme.Accent : Theme.AccentInk;
                using (var cp = Theme.Rounded(chip, h / 2f))
                {
                    if (isTag) { using var fb = new SolidBrush(Theme.Panel2); g.FillPath(fb, cp); using var op = new Pen(Theme.Accent, 1.4f * k); g.DrawPath(op, cp); }
                    else { using var cb = new SolidBrush(Theme.AccentBtn); g.FillPath(cb, cp); }
                }
                TextRenderer.DrawText(g, label, Theme.SmallBold, new Rectangle(chip.X + (int)(12 * k), chip.Y, w - (int)(36 * k), h), ink, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                using (var xp = new Pen(Color.FromArgb(_hoverX == i ? 255 : 150, ink), 1.6f * k))
                {
                    var c = new PointF(xBox.X + xBox.Width / 2f, xBox.Y + xBox.Height / 2f); var d = 4 * k;
                    g.DrawLine(xp, c.X - d, c.Y - d, c.X + d, c.Y + d); g.DrawLine(xp, c.X - d, c.Y + d, c.X + d, c.Y - d);
                }
                x = chip.Right + (int)(8 * k);
                if (i < levels.Count - 1)
                {
                    TextRenderer.DrawText(g, "\\", Theme.Bold, new Rectangle(x, y, (int)(12 * k), h), Theme.Faint, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                    x += (int)(20 * k);
                }
            }
            if (_insertAt >= 0 && _insertAt >= levels.Count) DrawCaret(g, x + (int)(2 * k), y, h);
        }

        static void DrawCaret(Graphics g, int x, int y, int h)
        {
            using var b = new SolidBrush(Theme.Accent);
            g.FillRectangle(b, x, y, 3, h);
        }

        int InsertIndexAt(Point p)
        {
            for (var i = 0; i < _boxes.Count; i++)
                if (p.X < _boxes[i].chip.X + _boxes[i].chip.Width / 2) return i;
            return _boxes.Count;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            _dragFrom = _boxes.FindIndex(b => b.chip.Contains(e.Location) && !b.x.Contains(e.Location));
            _downAt = e.Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var hx = _boxes.FindIndex(b => b.x.Contains(e.Location));
            if (hx != _hoverX) { _hoverX = hx; Invalidate(); }
            Cursor = hx >= 0 ? Cursors.Hand : _boxes.Any(b => b.chip.Contains(e.Location)) ? Cursors.SizeWE : Cursors.Default;
            if (_dragFrom >= 0 && e.Button == MouseButtons.Left && Math.Abs(e.X - _downAt.X) + Math.Abs(e.Y - _downAt.Y) > 6)
            {
                var from = _dragFrom;
                _dragFrom = -1;
                DoDragDrop($"lane:{_id}:{from}", DragDropEffects.Move);
            }
        }

        /// <summary>A chip was double clicked (its index).</summary>
        public event Action<int> ChipDoubleClick;

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            var i = _boxes.FindIndex(b => b.chip.Contains(e.Location) && !b.x.Contains(e.Location));
            if (i >= 0) ChipDoubleClick?.Invoke(i);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            var i = _boxes.FindIndex(b => b.x.Contains(e.Location));
            _dragFrom = -1;
            if (i < 0) return;
            _levels().RemoveAt(i);
            Changed?.Invoke();
        }

        protected override void OnMouseLeave(EventArgs e) { _hoverX = -1; Invalidate(); }

        static string DragText(DragEventArgs e) => e.Data?.GetDataPresent(DataFormats.StringFormat) == true ? e.Data.GetData(DataFormats.StringFormat) as string : null;

        protected override void OnDragOver(DragEventArgs e)
        {
            var t = DragText(e);
            var mine = t != null && t.StartsWith($"lane:{_id}:");
            if (t == null || !(mine || t.StartsWith(_accepts))) { e.Effect = DragDropEffects.None; return; }
            e.Effect = mine ? DragDropEffects.Move : DragDropEffects.Copy;
            var at = InsertIndexAt(PointToClient(new Point(e.X, e.Y)));
            if (at != _insertAt) { _insertAt = at; Invalidate(); }
        }

        protected override void OnDragLeave(EventArgs e) { _insertAt = -1; Invalidate(); }

        protected override void OnDragDrop(DragEventArgs e)
        {
            var t = DragText(e);
            var at = InsertIndexAt(PointToClient(new Point(e.X, e.Y)));
            _insertAt = -1;
            var levels = _levels();
            var lanePrefix = $"lane:{_id}:";
            if (t != null && t.StartsWith(lanePrefix) && int.TryParse(t[lanePrefix.Length..], out var from) && from >= 0 && from < levels.Count)
            {
                var item = levels[from];
                levels.RemoveAt(from);
                if (at > from) at--;
                levels.Insert(Math.Clamp(at, 0, levels.Count), item);
            }
            else if (t != null && t.StartsWith(_accepts))
            {
                var level = t[_accepts.Length..];
                bool Same(string a, string b) => string.Equals(FileSorter.TagOf(a) ?? a, FileSorter.TagOf(b) ?? b, StringComparison.OrdinalIgnoreCase)
                    && FileSorter.IsTagLevel(a) == FileSorter.IsTagLevel(b);
                if (!levels.Any(l => Same(l, level))) levels.Insert(Math.Clamp(at, 0, levels.Count), level);
            }
            Invalidate();
            Changed?.Invoke();
        }
    }
}
