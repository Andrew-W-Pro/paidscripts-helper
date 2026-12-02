// "Last stop" on the Sort files page: one folder for what none of the workflows can sort, split into
// subfolders by reason, so a sorted-out folder is left clean. Only for sorts the user starts (not the
// download watcher, where a script's video may simply not be done yet).

using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        readonly TextBox _leftoversPath = Theme.Input(460);
        readonly PsButton _leftoversBrowse = new("Browse..."), _leftoversOff = new("Turn it off");
        readonly Label _leftoversNote = Theme.Label("", Theme.Small, Theme.Muted, 700);

        Control LeftoversCard()
        {
            _leftoversPath.ReadOnly = true;
            _leftoversBrowse.Click += (_, _) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "Pick the folder for scripts and videos no workflow can sort", UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var p = dlg.SelectedPath;
                if (FlowRoots.Any(r => SamePath(r, p))) { SortSays("That folder is already used by a workflow. Pick another one (a folder inside it is fine).", Theme.Warn); return; }
                if (_settings.SortWatch.Any(w => SamePath(w, p))) { SortSays("That folder is watched for downloads. Pick another one.", Theme.Warn); return; }
                _settings.SortLeftovers = p;
                if (!_settings.ScriptFolders.Any(f => SamePath(f.Path, p))) _settings.ScriptFolders.Add(new ScriptFolder { Path = p, Subfolders = true }); // players still find these scripts
                SaveSettings(); RefreshLeftovers();
                SortSays("The last stop is on. Use Re-sort with my current layout or Sort a folder to tidy up.", Theme.Good);
            };
            _leftoversOff.Click += (_, _) =>
            {
                _settings.SortLeftovers = "";
                SaveSettings(); RefreshLeftovers();
                SortSays("The last stop is off. Files with no home stay where they are. Files already in that folder stay there.");
            };
            RefreshLeftovers();
            return CardOf(Theme.Heading("Last stop: a home for leftovers"),
                Theme.Label("After every workflow has had its turn, anything still without a home can go here to clear things up. It is split by why: "
                    + $"\"{FileSorter.LeftUnknown}\", \"{FileSorter.LeftNoFlow}\", \"{FileSorter.LeftNoScript}\" and \"{FileSorter.LeftNoVideo}\". "
                    + "Scripts still go with their videos. Leave it off and those files stay where they are.", Theme.Small, Theme.Muted, 700),
                Row(_leftoversPath, _leftoversBrowse, _leftoversOff), _leftoversNote);
        }

        void RefreshLeftovers()
        {
            var on = !string.IsNullOrWhiteSpace(_settings.SortLeftovers);
            _leftoversPath.Text = on ? _settings.SortLeftovers : "Off";
            _leftoversPath.ForeColor = on ? Theme.Text : Theme.Faint;
            _leftoversOff.Enabled = on;
            _leftoversNote.Text = on
                ? "Used when you sort a folder, drop files or re-sort. Download folders the helper watches skip it, because a script's video may still be on its way. Re-sort gives these files another try, so they move out once a workflow takes them."
                : "Off: files with no home stay where they are and show up under Left as they were.";
        }
    }
}
