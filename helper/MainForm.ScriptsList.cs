// My scripts list, built for people with hundreds or thousands of scripts (AIR 2026-12-02):
// the files are read in the background (and only re-read when they change), the list only draws the rows
// on screen, it has a search box, and clicking a column sorts by it.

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
        sealed class ScriptRow
        {
            public string Title, Files, Until, Where, Path, Creator;
            public double SortUntil;
            public bool NeedsSync;
        }

        readonly TextBox _search = Theme.Input(360);
        readonly Label _count = Theme.Label("", Theme.Small, Theme.Muted, 420);
        readonly Timer _searchWait = new() { Interval = 250 };
        List<ScriptRow> _rows = new(), _view = new();
        int _sortColumn, _loadGeneration;
        bool _sortDown, _loading;
        const int MaxRowsShown = 16;

        Control ScriptSearchRow()
        {
            _search.PlaceholderText = "Search your scripts (name, scripter or folder)";
            _search.TextChanged += (_, _) => { _searchWait.Stop(); _searchWait.Start(); };
            _searchWait.Tick += (_, _) => { _searchWait.Stop(); ApplyScriptView(); };
            _count.Margin = new Padding(12, 8, 0, 0);

            _list.VirtualMode = true;
            _list.HeaderStyle = ColumnHeaderStyle.Clickable;
            _list.RetrieveVirtualItem += (_, e) =>
            {
                var r = e.ItemIndex >= 0 && e.ItemIndex < _view.Count ? _view[e.ItemIndex] : null;
                e.Item = r == null
                    ? new ListViewItem(new[] { "", "", "", "" })
                    : new ListViewItem(new[] { r.Title, r.Files, r.Until, r.Where }) { ForeColor = r.NeedsSync ? Theme.Warn : Theme.Text, ToolTipText = r.Path };
            };
            _list.ColumnClick += (_, e) =>
            {
                if (_sortColumn == e.Column) _sortDown = !_sortDown;
                else { _sortColumn = e.Column; _sortDown = false; }
                ApplyScriptView();
            };
            return Row(_search, _count);
        }

        /// <summary>Reads the folder being shown in the background, then shows it.</summary>
        void LoadScriptRows()
        {
            var gen = ++_loadGeneration;
            var showing = _showing;
            var root = Path.GetFullPath(showing?.Path ?? _data.LibraryFolder);
            _loading = true;
            _count.Text = "Reading your scripts...";
            Task.Run(() =>
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var entries = showing == null ? _data.Library() : _data.Library(new[] { showing }, includeLibrary: false);
                return entries.Select(e =>
                {
                    var rel = Path.GetRelativePath(root, Path.GetDirectoryName(Path.GetFullPath(e.Path)));
                    var ok = e.UnlockedForGood || (e.OfflineUntil ?? 0) > now;
                    return new ScriptRow
                    {
                        Title = e.Header.Title ?? Path.GetFileName(e.Path),
                        Creator = e.Header.Creator ?? "",
                        Files = e.Header.IsMulti ? "every axis (" + (1 + e.Header.Axes.Count) + ")" : "stroke only",
                        Until = e.UnlockedForGood ? "unlocked for good"
                              : e.OfflineUntil == null ? "no license yet, Sync"
                              : e.OfflineUntil <= now ? "ran out, Sync to renew"
                              : e.OfflineUntilText,
                        SortUntil = e.UnlockedForGood ? double.MaxValue : e.OfflineUntil ?? 0,
                        Where = rel == "." ? "(top of the folder)" : rel,
                        Path = e.Path,
                        NeedsSync = !ok,
                    };
                }).ToList();
            }).ContinueWith(t =>
            {
                if (IsDisposed || gen != _loadGeneration) return;
                BeginInvoke(new Action(() =>
                {
                    if (gen != _loadGeneration) return;
                    _loading = false;
                    _rows = t.IsCompletedSuccessfully ? t.Result : new List<ScriptRow>();
                    ApplyScriptView();
                }));
            });
        }

        /// <summary>Search, sort and size the list. Only the rows on screen are ever drawn.</summary>
        void ApplyScriptView()
        {
            if (_loading) return;
            var words = (_search.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            IEnumerable<ScriptRow> q = _rows;
            if (words.Length > 0)
                q = q.Where(r => words.All(w => r.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
                                             || r.Creator.Contains(w, StringComparison.OrdinalIgnoreCase)
                                             || r.Where.Contains(w, StringComparison.OrdinalIgnoreCase)));
            Func<ScriptRow, IComparable> key = _sortColumn switch
            {
                1 => r => r.Files,
                2 => r => r.SortUntil,
                3 => r => r.Where,
                _ => r => r.Title,
            };
            var sorted = _sortColumn == 2
                ? (_sortDown ? q.OrderByDescending(r => r.SortUntil) : q.OrderBy(r => r.SortUntil))
                : (_sortDown ? q.OrderByDescending(r => (string)key(r), StringComparer.CurrentCultureIgnoreCase) : q.OrderBy(r => (string)key(r), StringComparer.CurrentCultureIgnoreCase));
            _view = sorted.ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

            string[] names = { "Script", "Files", "Works offline until", "In folder" };
            for (var i = 0; i < _list.Columns.Count && i < names.Length; i++)
                _list.Columns[i].Text = names[i] + (i == _sortColumn ? (_sortDown ? "  ▼" : "  ▲") : "");

            _list.BeginUpdate();
            _list.VirtualListSize = _view.Count;
            _list.EndUpdate();
            _list.Invalidate();

            // As tall as its rows, up to about 16 rows; past that the list scrolls by itself.
            var rowH = 30;
            try { if (_list.IsHandleCreated && _view.Count > 0) rowH = _list.GetItemRect(0).Height; } catch { }
            var headH = 30;
            try { if (_list.IsHandleCreated && _view.Count > 0) headH = _list.GetItemRect(0).Top; } catch { }
            _list.Height = Math.Max(34, headH + Math.Min(_view.Count, MaxRowsShown) * rowH + 2);

            var needSync = _rows.Count(r => r.NeedsSync);
            _count.Text = _rows.Count == 0 ? ""
                        : (words.Length > 0 ? $"{_view.Count:N0} of {_rows.Count:N0} scripts" : $"{_rows.Count:N0} script{(_rows.Count == 1 ? "" : "s")}")
                          + (needSync > 0 ? $"  ·  {needSync:N0} need Sync" : "");
            _list.Visible = _view.Count > 0;
            _listEmpty.Visible = _view.Count == 0;
            _listEmpty.Text = _rows.Count > 0 ? "Nothing matches that search."
                            : _showing != null && !Directory.Exists(_showing.Path) ? "This folder is not there right now. Is the drive plugged in?"
                            : _showing != null ? "No locked scripts in this folder" + (_showing.Subfolders ? " or its subfolders." : ".")
                            : _data.HasPass ? "Nothing in your library yet. Press Sync now to fetch your scripts."
                            : "Nothing here yet. Sign in, and your locked scripts come here by themselves.";
        }
    }
}
