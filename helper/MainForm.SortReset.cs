// "Start over or change your sorting" on the Sort files page: re-sort everything with the current layout,
// gather everything back into one plain folder to sort again from the top, or undo every sort.
// Plus quick layout changes: clear a layout, copy a workflow.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        readonly PsButton _resort = new("Re-sort with my current layout", true), _gather = new("Unsort into one folder..."), _undoAll = new("Put everything back where it came from");
        readonly PsButton _layoutClear = new("Clear this layout", small: true), _flowCopy = new("Copy this workflow");

        Control StartOverCard()
        {
            _resort.Click += async (_, _) => await Resort();
            _gather.Click += async (_, _) => await Gather();
            _undoAll.Click += (_, _) => UndoEverything();
            return CardOf(Theme.Heading("Start over or change your sorting"),
                Theme.Label("Changed your mind about the folders? Pick one. Each one shows what will happen first, and Undo the last sort takes it back.", Theme.Small, Theme.Muted, 700),
                Row(_resort),
                Theme.Label("Moves everything already in your sorted folders (and the last stop folder) straight into the layout above. Use it after you change levels, tags or workflows. Old folders that end up empty are removed.", Theme.Small, Theme.Faint, 700),
                Row(_gather),
                Theme.Label("A clean slate: takes every script and its video out of the sorted folders and puts them together in one plain folder you pick. Then set up your layout from the top and sort that folder again.", Theme.Small, Theme.Faint, 700),
                Row(_undoAll),
                Theme.Label("Undoes every sort the helper did, newest first, so files go back to the folders they were in before (for example your downloads). Files you moved yourself since are left alone.", Theme.Small, Theme.Faint, 700));
        }

        void WireQuickLayout()
        {
            _layoutClear.Click += (_, _) =>
            {
                if (Flow.Levels.Count == 0) return;
                if (MessageBox.Show(this, $"Take every level out of \"{Flow.Name}\" so you can build it again from the top? Nothing moves until you sort.", "Clear this layout", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                Flow.Levels.Clear();
                SaveSettings(); _lane.Invalidate(); RefreshSortLevels();
                SortSays("Layout cleared. Add levels, then click Re-sort with my current layout to move your sorted files.");
            };
            _flowCopy.Click += (_, _) =>
            {
                RenameFlow();
                var f = Flow;
                Flows.Insert(_flowIndex + 1, new SortWorkflow
                {
                    Name = (f.Name + " copy").Length > 40 ? (f.Name + " copy")[..40] : f.Name + " copy",
                    Root = "", Levels = f.Levels.ToList(), Unknown = f.Unknown, OnlyTags = f.OnlyTags.ToList(), NotTags = f.NotTags.ToList(),
                });
                _flowIndex++;
                SaveSettings(); RefreshFlows();
                SortSays("Copied. Pick a folder for it under Sorts into, then change what you like.");
            };
        }

        void RefreshStartOver()
        {
            var roots = FlowRoots.Where(Directory.Exists).Any();
            _resort.Enabled = roots && !_sorting;
            _gather.Enabled = roots && !_sorting;
            _undoAll.Enabled = FileSorter.AllLogs(SortLogs).Count > 0 && !_sorting;
            _layoutClear.Enabled = Flow.Levels.Count > 0;
        }

        List<string> SortedFiles() =>
            FlowRoots.Append(_settings.SortLeftovers).Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(r => FileSorter.FilesIn(r, true)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        async Task Resort()
        {
            var files = SortedFiles();
            if (files.Count == 0) { SortSays("Your sorted folders are empty, so there is nothing to re-sort."); return; }
            await SortNow(files, true, FlowRoots.Append(_settings.SortLeftovers).Where(r => !string.IsNullOrWhiteSpace(r)));
        }

        async Task Gather()
        {
            if (_sorting) return;
            using var dlg = new FolderBrowserDialog { Description = "Pick the plain folder to gather everything into (a new empty folder works best)", UseDescriptionForTitle = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var into = dlg.SelectedPath;
            if (_settings.SortWatch.Any(w => SamePath(w, into)))
            { SortSays("That folder is watched for downloads, so the helper would sort it again right away. Pick another folder.", Theme.Warn); return; }
            var inside = FlowRoots.FirstOrDefault(r => SamePath(r, into) || Path.GetFullPath(into).StartsWith(Path.GetFullPath(r).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
            if (inside != null && SamePath(inside, into))
            { SortSays("That is a folder you sort into. Pick a different folder to gather into.", Theme.Warn); return; }

            _sorting = true; RefreshStartOver();
            try
            {
                SortSays("Looking through your sorted folders...");
                var files = SortedFiles();
                var plan = await Task.Run(() => FileSorter.GatherPlan(files, into));
                if (plan.Pairs == 0)
                {
                    AddLeft(plan.Left);
                    SortSays(plan.Left.Count == 0 ? "There is nothing in your sorted folders to gather." : $"Nothing could be gathered. {plan.Left.Count} file(s) have names already in that folder: see Left as they were.", Theme.Warn);
                    return;
                }
                var count = plan.Moves.Count();
                var leftNote = plan.Left.Count > 0 ? $"\n\n{plan.Left.Count} file(s) have a name that is already there, so they stay where they are." : "";
                if (MessageBox.Show(this, $"Move {count} files ({plan.Pairs} script(s) and videos) out of your sorted folders into:\n\n  {into}\n\nEach script stays with its video. Folders that end up empty are removed.{leftNote}\n\nYou can undo this afterwards.",
                    "Unsort into one folder", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) { SortSays("Nothing was moved."); return; }
                var result = await Task.Run(() => FileSorter.Run(plan, SortLogs, FlowRoots.Concat(_settings.SortWatch).Append(_settings.SortLeftovers).Append(into)));
                AddLeft(result.Left);
                if (!_settings.ScriptFolders.Any(f => SamePath(f.Path, into))) { _settings.ScriptFolders.Add(new ScriptFolder { Path = into, Subfolders = true }); SaveSettings(); } // players still find them
                SortSays($"Gathered {result.FilesMoved} files into {into}. Set up your layout, then use Sort a folder on it to sort it again." + (result.Left.Count > 0 ? $" {result.Left.Count} file(s) were left as they were." : ""), Theme.Good);
                _data.Forget();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { SortSays("Could not gather: " + e.Message, Theme.Warn); }
            finally { _sorting = false; RefreshSortLevels(); }
        }

        void UndoEverything()
        {
            var logs = FileSorter.AllLogs(SortLogs);
            if (logs.Count == 0) return;
            if (MessageBox.Show(this, $"Undo all {logs.Count} sort(s) the helper did, newest first?\n\nFiles go back to the folders they were in before they were sorted. Files you moved or replaced yourself since are left alone.",
                "Put everything back", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try
            {
                var (back, skipped, sorts) = FileSorter.UndoAll(SortLogs);
                SortSays($"Undid {sorts} sort(s) and put {back} file(s) back." + (skipped > 0 ? $" {skipped} had been moved or replaced since, so they were left alone." : ""), Theme.Good);
                _data.Forget();
            }
            catch (Exception e) { SortSays("Could not undo everything: " + e.Message, Theme.Warn); }
            RefreshSortLevels();
        }
    }
}
