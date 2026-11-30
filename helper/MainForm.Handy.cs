// The Players page part for the Handy: its connection key, a connection check, and the built-in player.

using System;
using System.Drawing;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        readonly FlowLayoutPanel _handyPanel = Stack();
        readonly TextBox _handyKey = Theme.Input(260);
        readonly PsButton _handyCheck = new("Check connection"), _handyOpen = new("Open the Handy player", true);
        readonly Label _handyStatus = Theme.Label("", null, Theme.Text, 520);

        Control HandyPanel()
        {
            _handyPanel.Controls.Add(Theme.Label("Your Handy's connection key", Theme.Bold, Theme.Text));
            _handyPanel.Controls.Add(Theme.Label("You find it in the Handy's app or on handyfeeling.com, under connection. The helper keeps it on this PC only.", Theme.Small, Theme.Muted, 520));
            _handyPanel.Controls.Add(Row(_handyKey, _handyCheck));
            _handyPanel.Controls.Add(_handyStatus);
            _handyPanel.Controls.Add(Row(_handyOpen));
            _handyPanel.Controls.Add(Theme.Heading("Good to know"));
            _handyPanel.Controls.Add(Theme.Label(
                "Online sync works by giving the Handy the script through the Handy's own temporary script hosting. So for each video you play, your secure copy of the script is put there for a short time, at a random one-time address only your Handy is told about.\n\n" +
                "If you play in MultiFunPlayer or Stash instead, set those up from their entries in this list. They can drive the Handy too.\n\n" +
                "The Handy's own website player can't open locked scripts.",
                null, Theme.Muted, 520));
            _handyPanel.Visible = false;

            _handyKey.Text = _settings.HandyKey ?? "";
            _handyKey.TextChanged += (_, _) => { _settings.HandyKey = _handyKey.Text.Trim(); SaveSettings(); };
            _handyCheck.Click += async (_, _) =>
            {
                _handyCheck.Enabled = false;
                _handyStatus.ForeColor = Theme.Text;
                _handyStatus.Text = "Checking...";
                try
                {
                    var on = await new HandyClient(_settings.HandyKey).Connected();
                    _handyStatus.ForeColor = on ? Theme.Good : Theme.Warn;
                    _handyStatus.Text = on ? "Your Handy is online and ready." : "Your Handy is not online. Turn it on and connect it to Wi-Fi (the light should be blue).";
                }
                catch (LockError e) { _handyStatus.ForeColor = Theme.Warn; _handyStatus.Text = e.Message; }
                finally { _handyCheck.Enabled = true; }
            };
            _handyOpen.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(_settings.HandyKey)) { _handyStatus.ForeColor = Theme.Warn; _handyStatus.Text = "Add your Handy's connection key first."; return; }
                var player = new HandyPlayer(_data, _settings, () => { SaveSettings(); if (_data.HasPass) _ = SendPlaysQuietly(); });
                player.Show(this);
            };
            return _handyPanel;
        }

        async System.Threading.Tasks.Task SendPlaysQuietly()
        {
            try { await Client.SendPlays(); } catch { }
        }
    }
}
