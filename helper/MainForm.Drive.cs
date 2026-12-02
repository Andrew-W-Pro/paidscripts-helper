// The Players page part for players that use the Paidscripts drive, the drive's start and stop,
// and keeping the helper running by the clock while the drive is on.

using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        DriveModel _driveModel;
        NotifyIcon _tray;
        bool _quitting, _toldAboutTray;
        PlayerInfo _drivePlayer;

        readonly FlowLayoutPanel _drivePanel = Stack();
        readonly Label _driveStatus = Theme.Label("", null, Theme.Text, 520);
        readonly PsButton _installWinFsp = new("Get WinFsp (free)", true), _openDrive = new("Open the drive");
        readonly ListView _driveFolders = DarkList();
        readonly PsButton _addVideoFolder = new("Add a video folder..."), _removeVideoFolder = new("Remove");
        readonly Label _allowHeading = Theme.Heading("");
        readonly TextBox _playerPath = Theme.Input(400);
        readonly PsButton _findPlayer = new("Find it for me"), _browsePlayer = new("Browse..."), _allowPlayer = new("Allow it", true), _stopPlayer = new("Stop allowing");
        readonly Label _playerStatus = Theme.Label("", null, Theme.Text, 520);
        readonly Label _howToHeading = Theme.Heading("");
        readonly Label _howTo = Theme.Label("", null, Theme.Muted, 520);
        readonly Label _allowedList = Theme.Label("", Theme.Small, Theme.Faint, 520);
        readonly CheckBox _startWithWindows = new() { Text = "Start the helper with Windows, so the drive is always ready", AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 6, 0, 6) };

        Control DrivePanel()
        {
            _driveFolders.Columns.Add("Video folders on the drive", 500);
            _driveFolders.Width = 504;

            _drivePanel.Controls.Add(Theme.Heading("1. The Paidscripts drive"));
            _drivePanel.Controls.Add(Theme.Label("A drive that shows your video folders, with your locked scripts as normal script files right next to each video. The scripts are only made in memory, and only the players you allow below can read them.", Theme.Small, Theme.Muted, 520));
            _drivePanel.Controls.Add(_driveStatus);
            _drivePanel.Controls.Add(Row(_installWinFsp, _openDrive));
            _drivePanel.Controls.Add(_driveFolders);
            _drivePanel.Controls.Add(Row(_addVideoFolder, _removeVideoFolder));
            _drivePanel.Controls.Add(_startWithWindows);
            _drivePanel.Controls.Add(_allowHeading);
            _drivePanel.Controls.Add(Row(_playerPath));
            _drivePanel.Controls.Add(Row(_findPlayer, _browsePlayer));
            _drivePanel.Controls.Add(Row(_allowPlayer, _stopPlayer));
            _drivePanel.Controls.Add(_playerStatus);
            _drivePanel.Controls.Add(_allowedList);
            _drivePanel.Controls.Add(_howToHeading);
            _drivePanel.Controls.Add(_howTo);
            _drivePanel.Visible = false;

            _installWinFsp.Click += (_, _) => OpenLink(DriveHost.WinFspDownload);
            _openDrive.Click += (_, _) => { if (DriveHost.MountedAt != null) OpenLink(DriveHost.MountedAt); };
            _addVideoFolder.Click += (_, _) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "Pick a folder with your videos", UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                if (!_settings.DriveFolders.Any(f => string.Equals(f, dlg.SelectedPath, StringComparison.OrdinalIgnoreCase)))
                    _settings.DriveFolders.Add(dlg.SelectedPath);
                SaveSettings();
                _driveModel?.Forget();
                StartDrive();
                RefreshDrivePlayer(_drivePlayer);
            };
            _driveFolders.SelectedIndexChanged += (_, _) => _removeVideoFolder.Enabled = _driveFolders.SelectedItems.Count > 0;
            _removeVideoFolder.Click += (_, _) =>
            {
                foreach (ListViewItem it in _driveFolders.SelectedItems) _settings.DriveFolders.Remove((string)it.Tag);
                SaveSettings();
                _driveModel?.Forget();
                if (_settings.DriveFolders.Count == 0) DriveHost.Stop();
                RefreshDrivePlayer(_drivePlayer);
            };
            _startWithWindows.Checked = _settings.StartWithWindows;
            _startWithWindows.CheckedChanged += (_, _) =>
            {
                _settings.StartWithWindows = _startWithWindows.Checked;
                SaveSettings();
                StartWithWindows(_startWithWindows.Checked);
            };
            _findPlayer.Click += async (_, _) =>
            {
                if (_drivePlayer == null || _drivePlayer.Exes.Length == 0) return;
                _playerStatus.ForeColor = Theme.Muted;
                _playerStatus.Text = $"Looking for {_drivePlayer.Name}...";
                _findPlayer.Enabled = false;
                var exes = _drivePlayer.Exes;
                var found = await Task.Run(() => Players.Find(exes));
                _findPlayer.Enabled = true;
                if (found == null) { _playerStatus.Text = $"Could not find {_drivePlayer.Name}. Click Browse and pick {exes[0]} yourself."; return; }
                _playerPath.Text = found;
                RefreshAllowButtons();
                _playerStatus.Text = "Found it. Click Allow it.";
            };
            _browsePlayer.Click += (_, _) =>
            {
                var names = _drivePlayer?.Exes ?? Array.Empty<string>();
                var filter = names.Length > 0 ? $"{_drivePlayer.Name}|{string.Join(";", names)}|Programs|*.exe" : "Programs|*.exe";
                using var dlg = new OpenFileDialog { Filter = filter, Title = "Pick the player's program" };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _playerPath.Text = dlg.FileName;
                RefreshAllowButtons();
            };
            _playerPath.TextChanged += (_, _) => RefreshAllowButtons();
            _allowPlayer.Click += (_, _) =>
            {
                var exe = _playerPath.Text.Trim().Trim('"');
                if (!File.Exists(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { _playerStatus.ForeColor = Theme.Warn; _playerStatus.Text = "That is not a program (.exe) on this PC."; return; }
                if (LooksLikeAnEditor(exe)) { _playerStatus.ForeColor = Theme.Warn; _playerStatus.Text = "That looks like a script editor or a file tool, which could save open copies of scripts, so it cannot be allowed."; return; }
                if (!_settings.DrivePlayers.Any(p => SamePath(p, exe))) _settings.DrivePlayers.Add(exe);
                if (!_settings.StartWithWindows && !_startWithWindows.Checked) _startWithWindows.Checked = true; // the drive should be there when the player is
                SaveSettings();
                StartDrive();
                RefreshDrivePlayer(_drivePlayer);
            };
            _stopPlayer.Click += (_, _) =>
            {
                var exe = _playerPath.Text.Trim().Trim('"');
                _settings.DrivePlayers.RemoveAll(p => SamePath(p, exe));
                SaveSettings();
                RefreshDrivePlayer(_drivePlayer);
            };
            return _drivePanel;
        }

        static bool LooksLikeAnEditor(string exe)
        {
            var n = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
            string[] no = { "openfunscripter", "ofs", "funscripteditor", "joyfunscripter", "notepad", "code", "explorer", "cmd", "powershell", "pwsh",
                            "totalcmd", "totalcmd64", "doublecmd", "7zfm", "winrar", "robocopy", "xcopy", "python", "pythonw", "node", "devenv", "sublime_text" };
            return no.Contains(n) || n.Contains("scripter") || n.Contains("editor");
        }

        void RefreshAllowButtons()
        {
            var exe = _playerPath.Text.Trim().Trim('"');
            var allowed = _settings.DrivePlayers.Any(p => SamePath(p, exe));
            _allowPlayer.Enabled = !allowed && File.Exists(exe);
            _stopPlayer.Enabled = allowed;
        }

        void RefreshDrivePlayer(PlayerInfo p)
        {
            if (p == null) return;
            _drivePlayer = p;
            var winFsp = DriveHost.WinFspInstalled();

            // The drive.
            _installWinFsp.Visible = !winFsp;
            _openDrive.Visible = DriveHost.Running;
            if (!winFsp)
            {
                _driveStatus.ForeColor = Theme.Warn;
                _driveStatus.Text = "The drive needs WinFsp, a free and widely used Windows add-on (rclone and others use it). Click Get WinFsp, download the .msi, install it, then close and open the helper again.";
            }
            else if (DriveHost.Running)
            {
                _driveStatus.ForeColor = Theme.Good;
                _driveStatus.Text = $"The Paidscripts drive is ready at {DriveHost.MountedAt}";
            }
            else
            {
                _driveStatus.ForeColor = Theme.Text;
                _driveStatus.Text = DriveHost.Problem ?? "Add the folders where your videos are, and the drive starts.";
            }
            _driveFolders.BeginUpdate();
            _driveFolders.Items.Clear();
            foreach (var f in _settings.DriveFolders)
                _driveFolders.Items.Add(new ListViewItem(f) { Tag = f, ForeColor = Directory.Exists(f) ? Theme.Text : Theme.Bad });
            if (_settings.DriveFolders.Count == 0)
                _driveFolders.Items.Add(new ListViewItem("No video folders yet") { ForeColor = Theme.Faint });
            _driveFolders.EndUpdate();
            FitHeight(_driveFolders);
            _removeVideoFolder.Enabled = false;

            // The player.
            var named = p.Kind == PlayerKind.Drive;
            _allowHeading.Text = named ? $"2. Allow {p.Name}" : "2. Allow your player";
            _findPlayer.Visible = named;
            var current = named ? _settings.DrivePlayers.FirstOrDefault(x => p.Exes.Any(e => string.Equals(Path.GetFileName(x), e, StringComparison.OrdinalIgnoreCase))) : null;
            if (named && current != null) _playerPath.Text = current;
            else if (named && !p.Exes.Any(e => string.Equals(Path.GetFileName(_playerPath.Text.Trim()), e, StringComparison.OrdinalIgnoreCase))) _playerPath.Text = "";
            RefreshAllowButtons();
            var allowed = _settings.DrivePlayers.Any(x => SamePath(x, _playerPath.Text.Trim()));
            _playerStatus.ForeColor = allowed ? Theme.Good : Theme.Text;
            _playerStatus.Text = allowed ? $"Allowed. {(named ? p.Name : "This player")} can read scripts on the drive."
                               : named ? $"Click \"Find it for me\", or Browse to {p.Exes[0]}." : "Browse to the player's program (.exe), then click Allow it.";
            _allowedList.Text = _settings.DrivePlayers.Count == 0 ? "" : "Allowed on the drive: " + string.Join(", ", _settings.DrivePlayers.Select(Path.GetFileName));
            _howToHeading.Text = $"3. In {(named ? p.Name : "your player")}";
            _howTo.Text = string.Format(p.HowTo ?? "", DriveHost.MountedAt ?? "the Paidscripts drive");
        }

        // ------------------------------------------------------------------ the drive

        void StartDrive()
        {
            _driveModel ??= new DriveModel(_data, () => _settings);
            if (_settings.DriveFolders.Count == 0 || !SignedIn || DriveHost.Running) return;
            if (DriveHost.Start(_driveModel, () => _settings, OnDriveScriptOpened))
            {
                SaveSettings(); // keeps the drive letter it got
                if (_tray != null) _tray.Text = $"Paidscripts Helper: drive ready at {DriveHost.MountedAt}";
            }
        }

        void OnDriveScriptOpened(DriveEntry e, string exe)
        {
            // A player opened a script on the drive. The drive cannot see how much is played, so this
            // counts as a load ("other"), which the site weighs as half a play.
            if (!_settings.SharePlays) return;
            try
            {
                var h = LockedFile.Load(e.LockedPath).Header;
                PlayLog.Record(_data, h, "other");
                _ = Client.SendPlays();
            }
            catch { }
        }

        // ------------------------------------------------------------------ by the clock

        void SetUpTray(bool startHidden)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Open Paidscripts Helper", null, (_, _) => ShowFromTray());
            menu.Items.Add("Quit (stops the Paidscripts drive)", null, (_, _) => { _quitting = true; Close(); });
            _tray = new NotifyIcon { Icon = Icon, Text = "Paidscripts Helper", ContextMenuStrip = menu, Visible = true };
            _tray.DoubleClick += (_, _) => ShowFromTray();
            if (startHidden)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = false;
                Load += (_, _) => { BeginInvoke(new Action(() => { StartDrive(); Hide(); })); };
                _toldAboutTray = true;
            }
        }

        void HideToTray()
        {
            Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                _tray.ShowBalloonTip(4000, "Paidscripts Helper", "Still running here, so the Paidscripts drive stays ready. Right click this icon to quit.", ToolTipIcon.Info);
            }
        }

        void ShowFromTray()
        {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        static void StartWithWindows(bool on)
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                if (on) k.SetValue("PaidscriptsHelper", $"\"{Application.ExecutablePath}\" --tray");
                else k.DeleteValue("PaidscriptsHelper", false);
            }
            catch { }
        }

        static void OpenLink(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
        }
    }
}
