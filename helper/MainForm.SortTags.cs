// More of the "Sort files" page: the site's full tag list (any tag can be a folder level: a folder only for
// scripts that have it), and a preview of the folders using a random handful of the user's files (nothing moves).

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
        readonly TextBox _tagSearch = Theme.Input(300);
        readonly ListView _tagList = DarkList();
        List<(string Name, string Group, int Uses)> _allTags = new();

        readonly PsButton _previewPick = new("Preview with my files...", true), _previewAgain = new("Try other files");
        readonly TreeView _previewTree = new()
        {
            Size = new Size(700, 300), BackColor = Theme.Bg2, ForeColor = Theme.Text, BorderStyle = BorderStyle.None, Font = Theme.Body,
            ShowLines = true, ShowRootLines = false, ItemHeight = 24, LineColor = Theme.Line, Margin = new Padding(0, 6, 0, 6), Visible = false,
        };
        readonly Label _previewNote = Theme.Label("", Theme.Small, Theme.Muted, 700);
        string _previewFolder;

        /// <summary>Starts a drag only once the mouse really moves, so a plain click still works.</summary>
        static void DragOut(Control c, string data)
        {
            Point? down = null;
            c.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) down = e.Location; };
            c.MouseUp += (_, _) => down = null;
            c.MouseMove += (_, e) =>
            {
                if (down is Point d && e.Button == MouseButtons.Left && Math.Abs(e.X - d.X) + Math.Abs(e.Y - d.Y) > 6)
                {
                    down = null;
                    c.DoDragDrop(data, DragDropEffects.Copy);
                }
            };
        }

        Control TagsCard()
        {
            _tagList.Columns.Add("Tag", 360);
            _tagList.Columns.Add("Group", 170);
            _tagList.Columns.Add("Posts", 130);
            _tagList.Width = 684;
            _tagList.Height = 260;
            _tagList.MultiSelect = true;
            _tagSearch.PlaceholderText = "Search all tags";
            _tagSearch.TextChanged += (_, _) => FillTags();
            _tagList.ItemDrag += (_, e) =>
            {
                if (e.Item is ListViewItem it && it.Tag is string name) _tagList.DoDragDrop("level:" + FileSorter.TagPrefix + name, DragDropEffects.Copy);
            };
            _tagList.DoubleClick += (_, _) =>
            {
                foreach (ListViewItem it in _tagList.SelectedItems)
                    if (it.Tag is string name && !Flow.Levels.Any(l => string.Equals(FileSorter.TagOf(l), name, StringComparison.OrdinalIgnoreCase)))
                        Flow.Levels.Add(FileSorter.TagPrefix + name);
                SaveSettings();
                RefreshSortLevels();
            };
            _ = LoadAllTags();
            return CardOf(Theme.Heading("Tags as folders"),
                Theme.Label("Any tag can be a level. Drag it into the folder layout above (or double click it), or into a workflow's tags. A tag makes a folder only for scripts that have it, and is skipped for the rest. " +
                    "For example Hentai then VR: a VR hentai script goes in Hentai \\ VR, a hentai script that is not VR stays in Hentai, and a VR script that is not hentai goes in VR.", Theme.Small, Theme.Muted, 700),
                Row(_tagSearch), _tagList);
        }

        async Task LoadAllTags()
        {
            try { _allTags = await Client.AllTags(); } catch (LockError) { _allTags = new(); }
            FillTags();
        }

        void FillTags()
        {
            var q = (_tagSearch.Text ?? "").Trim();
            var shown = _allTags.Where(t => q.Length == 0 || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || (t.Group ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)).Take(500).ToList();
            _tagList.BeginUpdate();
            _tagList.Items.Clear();
            foreach (var t in shown)
            {
                var it = new ListViewItem(t.Name) { Tag = t.Name, ForeColor = Theme.Text };
                it.SubItems.Add(t.Group ?? "");
                it.SubItems.Add(t.Uses == 0 ? "" : t.Uses.ToString());
                _tagList.Items.Add(it);
            }
            if (_allTags.Count == 0) _tagList.Items.Add(new ListViewItem("Could not get the tags from the site. Check the site address under Settings.") { ForeColor = Theme.Faint });
            else if (shown.Count == 0) _tagList.Items.Add(new ListViewItem("No tag matches that.") { ForeColor = Theme.Faint });
            _tagList.EndUpdate();
        }

        // ---- Preview

        Control PreviewCard()
        {
            _previewPick.Click += async (_, _) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "Pick a folder with your scripts and videos (nothing is moved)", UseDescriptionForTitle = true };
                if (_previewFolder != null) dlg.SelectedPath = _previewFolder;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _previewFolder = dlg.SelectedPath;
                await Preview();
            };
            _previewAgain.Click += async (_, _) => await Preview();
            _previewAgain.Enabled = false;
            return CardOf(Theme.Heading("See how it will look"),
                Theme.Label("Picks a handful of random scripts with their videos from a folder and shows where they would go with the layout above. Nothing is moved.", Theme.Small, Theme.Muted, 700),
                Row(_previewPick, _previewAgain), _previewNote, _previewTree);
        }

        async Task Preview()
        {
            if (_previewFolder == null) return;
            _previewPick.Enabled = _previewAgain.Enabled = false;
            _previewNote.ForeColor = Theme.Muted;
            _previewNote.Text = "Looking up a few of your scripts...";
            try
            {
                var folder = _previewFolder;
                // Every workflow as it is set up now (one without a folder yet shows under "Sorted <name>").
                var flows = Flows.Select(w => new SortWorkflow
                {
                    Name = w.Name, Levels = w.Levels.ToList(), Unknown = w.Unknown, OnlyTags = w.OnlyTags.ToList(), NotTags = w.NotTags.ToList(),
                    Root = string.IsNullOrWhiteSpace(w.Root) ? Path.Combine(folder, "Sorted " + FileSorter.SafeFolder(w.Name)) : w.Root,
                }).ToList();
                var client = Client;
                var plan = await Task.Run(async () =>
                {
                    var sample = FileSorter.Sample(FileSorter.FilesIn(folder, true), 12);
                    return await FileSorter.Plan(sample, flows, items => client.Lookup(items), _ => true, _settings.SortLeftovers);
                });
                ShowPreview(plan);
            }
            catch (LockError e) { if (e.SignedOut) SignedOutBySite(); _previewNote.ForeColor = Theme.Warn; _previewNote.Text = e.Message; }
            finally { _previewPick.Enabled = true; _previewAgain.Enabled = _previewFolder != null; }
        }

        void ShowPreview(SortPlan plan)
        {
            _previewTree.BeginUpdate();
            _previewTree.Nodes.Clear();
            var placed = 0;
            foreach (var g in plan.Groups.Concat(plan.InPlace).OrderBy(g => g.Leftover != null).ThenBy(g => g.Workflow?.Name).ThenBy(g => g.Target))
            {
                var root = g.Workflow?.Root ?? _settings.SortLeftovers;
                var topText = g.Workflow != null ? $"{g.Workflow.Name}:  {root.TrimEnd('\\')}" : $"Last stop (leftovers):  {root.TrimEnd('\\')}";
                var top = _previewTree.Nodes.Cast<TreeNode>().FirstOrDefault(n => n.Text == topText);
                if (top == null) { top = _previewTree.Nodes.Add(topText); top.ForeColor = Theme.Muted; }
                var node = top;
                foreach (var part in Path.GetRelativePath(root, g.Target).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."))
                {
                    var next = node.Nodes.Cast<TreeNode>().FirstOrDefault(n => n.Text == part && n.Tag == null);
                    node = next ?? node.Nodes.Add(part);
                }
                foreach (var f in g.Scripts.Concat(g.Videos).OrderBy(f => f))
                    node.Nodes.Add(new TreeNode(Path.GetFileName(f)) { Tag = f, ForeColor = Theme.Muted });
                placed++;
            }
            var stay = plan.Left.Where(l => !l.Waiting).ToList();
            if (stay.Count > 0)
            {
                var left = _previewTree.Nodes.Add("Would stay where they are");
                left.ForeColor = Theme.Warn;
                foreach (var l in stay.GroupBy(l => l.Reason))
                {
                    var why = left.Nodes.Add(l.Key);
                    why.ForeColor = Theme.Muted;
                    foreach (var f in l.Take(8)) why.Nodes.Add(new TreeNode(Path.GetFileName(f.Path)) { ForeColor = Theme.Faint });
                }
            }
            _previewTree.ExpandAll();
            _previewTree.EndUpdate();
            if (_previewTree.Nodes.Count > 0) _previewTree.Nodes[0].EnsureVisible();
            _previewTree.Visible = true;
            _previewNote.ForeColor = placed > 0 ? Theme.Good : Theme.Warn;
            _previewNote.Text = placed > 0
                ? $"Here is where {placed} of your scripts would go. Change the layout and press Try other files to see it again."
                : plan.Left.Count > 0 ? "None of these could be placed. See why below." : "No scripts with their videos were found in that folder.";
        }
    }
}
