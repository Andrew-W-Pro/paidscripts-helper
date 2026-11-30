// Keeping the helper and its players up to date, so a change on the site never strands anyone:
// the MultiFunPlayer plugin is updated by itself when the helper carries a newer one,
// and the site can say when a newer helper is out.

using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        readonly PsButton _newHelper = new("A new helper is out", true, small: true) { Visible = false, Height = 28 };
        string _newHelperLink;

        static string HelperVersion
        {
            get { var v = Assembly.GetExecutingAssembly().GetName().Version; return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}"; }
        }

        /// <summary>If MultiFunPlayer already has the plugin but an older one, put the new one in.
        /// MultiFunPlayer picks it up the next time it starts.</summary>
        void UpdatePluginQuietly()
        {
            try
            {
                var exe = _settings.MultiFunPlayerPath;
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;
                var have = MultiFunPlayer.InstalledVersion(exe);
                if (have > 0 && have < MultiFunPlayer.VersionOf(MultiFunPlayer.EmbeddedPlugin())) MultiFunPlayer.Install(exe);
            }
            catch { } // a locked or read-only folder: the Players page still offers Update
        }

        async Task CheckForNewHelper()
        {
            var latest = await Client.Latest();
            if (latest == null || !latest.HelperIsNewerThan(HelperVersion)) return;
            _newHelperLink = latest.Download ?? _settings.SiteUrl;
            _newHelper.Text = $"Get helper {latest.Helper}";
            _newHelper.Visible = true;
            _tip.SetToolTip(_newHelper, (latest.Note ?? "A newer helper is out.") + " Your scripts keep working until you update.");
        }

        readonly ToolTip _tip = new();

        void SetUpUpdateButton(Control foot)
        {
            _newHelper.Dock = DockStyle.Top;
            _newHelper.Click += (_, _) => { if (_newHelperLink != null) OpenLink(_newHelperLink); };
            foot.Controls.Add(_newHelper);
        }
    }
}
