// "Open <player>" on the Players page (AIR 2026-12-02): a quick way to start a player from the helper.
// Also double-click a player in the list. If the player is already open, it is brought to the front.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        readonly PsButton _openPlayer = new("Open", true) { Margin = new Padding(0, 4, 0, 10) };
        readonly Label _openSays = Theme.Label("", Theme.Small, Theme.Muted, 520);

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);

        Control OpenPlayerRow()
        {
            _openPlayer.Click += async (_, _) => await OpenSelectedPlayer();
            _players.DoubleClick += async (_, _) => await OpenSelectedPlayer();
            return Row(_openPlayer, _openSays);
        }

        /// <summary>Shows the Open button only for players the helper can start.</summary>
        void RefreshOpenButton(PlayerInfo p)
        {
            _openSays.Text = "";
            switch (p.Kind)
            {
                case PlayerKind.Plugin:
                case PlayerKind.Drive:
                    _openPlayer.Text = "Open " + p.Name;
                    _openPlayer.Visible = true;
                    break;
                case PlayerKind.AnyDrive:
                    _openPlayer.Text = "Open this player";
                    _openPlayer.Visible = true;
                    break;
                case PlayerKind.Handy:
                    _openPlayer.Text = "Open the Handy player";
                    _openPlayer.Visible = true;
                    break;
                default:
                    _openPlayer.Visible = false;
                    break;
            }
        }

        async Task OpenSelectedPlayer()
        {
            if (_players.SelectedItem is not PlayerInfo p || !_openPlayer.Visible) return;
            if (p.Kind == PlayerKind.Handy) { _handyOpen.PerformClick(); return; }

            string exe = null;
            if (p.Kind == PlayerKind.Plugin)
                exe = _settings.MultiFunPlayerPath;
            else if (p.Kind == PlayerKind.Drive)
                exe = _settings.DrivePlayers.FirstOrDefault(x => p.Exes.Any(e => string.Equals(Path.GetFileName(x), e, StringComparison.OrdinalIgnoreCase)));
            else if (p.Kind == PlayerKind.AnyDrive)
                exe = _playerPath.Text.Trim().Trim('"');

            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                if (p.Kind == PlayerKind.AnyDrive) { Says("Pick the player's program below first.", true); return; }
                Says($"Looking for {p.Name}...", false);
                _openPlayer.Enabled = false;
                exe = await Task.Run(() => p.Kind == PlayerKind.Plugin ? MultiFunPlayer.Find() : Players.Find(p.Exes));
                _openPlayer.Enabled = true;
                if (exe == null) { Says($"Could not find {p.Name} on this PC. Use \"Find it for me\" or Browse below to show the helper where it is.", true); return; }
                if (p.Kind == PlayerKind.Plugin) { _settings.MultiFunPlayerPath = exe; _mfpPath.Text = exe; SaveSettings(); RefreshMfp(); }
            }

            try
            {
                // Already open: bring it to the front instead of starting a second copy.
                var running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe));
                try
                {
                    var win = running.Select(x => { try { return x.MainWindowHandle; } catch { return IntPtr.Zero; } }).FirstOrDefault(h => h != IntPtr.Zero);
                    if (win != IntPtr.Zero)
                    {
                        if (IsIconic(win)) ShowWindow(win, 9); // restore
                        SetForegroundWindow(win);
                        Says($"{p.Name} is already open.", false);
                        return;
                    }
                }
                finally { foreach (var x in running) x.Dispose(); }

                // Start it from its own folder (MultiFunPlayer looks for its Plugins folder there).
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
                Says(p.Kind == PlayerKind.Plugin ? "Opening MultiFunPlayer. The Paidscripts plugin starts by itself." : $"Opening {p.Name}.", false);
            }
            catch (Exception e) { Says($"Could not open {p.Name}: {e.Message}", true); }

            void Says(string text, bool problem)
            {
                _openSays.Text = text;
                _openSays.ForeColor = problem ? Theme.Warn : Theme.Muted;
            }
        }
    }
}
