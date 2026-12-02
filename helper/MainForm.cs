// The Paidscripts Helper window. Windows Forms built in code (no designer files),
// styled like the website (see Theme.cs).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            using var single = new Mutex(true, "Paidscripts.Helper.SingleInstance", out var first);
            if (!first)
            {
                if (!args.Contains("--tray"))
                    MessageBox.Show("The Paidscripts Helper is already open. Look for it in the taskbar, or the Paidscripts icon by the clock.", "Paidscripts Helper");
                return;
            }
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.AddMessageFilter(new WheelToPage());
            Application.Run(new MainForm(args.Contains("--tray")));
        }
    }

    public sealed partial class MainForm : Form
    {
        readonly PlayerData _data;
        readonly SharedSettings _settings;
        CancellationTokenSource _signInCts;
        bool? _testMode;

        readonly Panel _content = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        readonly List<(NavItem nav, Control page)> _pages = new();
        readonly Label _sideWho = Theme.Label("", Theme.Small, Theme.Faint, 180);

        // Sign in
        readonly Label _who = Theme.Heading(""), _whoDetail = Theme.Label(""), _mode = Theme.Label(""), _signStatus = Theme.Label("", null, Theme.Text);
        readonly TextBox _name = Theme.Input(220);
        readonly Label _nameLabel = Inline("Test name");
        readonly PsButton _signIn = new("Sign in with Paidscripts", true), _cancel = new("Cancel"), _signOut = new("Sign out on this PC");
        readonly NumericUpDown _days = new() { Minimum = 7, Maximum = 30, Value = 30, Width = 64, BackColor = Theme.Panel2, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle };
        readonly FlowLayoutPanel _nameRow = Row();

        // Players
        readonly ListBox _players = new() { Width = 270, Height = 380, BorderStyle = BorderStyle.None, BackColor = Theme.Panel, ForeColor = Theme.Text, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 46, IntegralHeight = false };
        readonly Label _playerName = Theme.Heading(""), _playerAbout = Theme.Label("", null, null, 520), _mfpStatus = Theme.Label("", null, Theme.Text, 520);
        readonly TextBox _mfpPath = Theme.Input(400);
        readonly PsButton _find = new("Find it for me"), _browse = new("Browse..."), _setUp = new("Set up", true), _remove = new("Remove");
        readonly FlowLayoutPanel _mfpPanel = Stack();

        // My scripts
        readonly ListView _list = DarkList();
        readonly FlowLayoutPanel _pills = PillRow();
        static FlowLayoutPanel PillRow() { var r = Row(); r.MaximumSize = new Size(840, 0); return r; }
        readonly Label _listEmpty = Theme.Label("", null, Theme.Muted, 760);
        readonly PsButton _sync = new("Sync now", true, small: true);
        readonly Label _syncStatus = Theme.Label("", Theme.Small, Theme.Muted, 760);
        ScriptFolder _showing;          // null means the Paidscripts library
        ScriptFolder _unsaved;          // a folder picked on My scripts but not saved

        // Settings: script folders
        readonly ListView _folders = DarkList();
        readonly CheckBox _subfolders = new() { Text = "Include subfolders", Checked = true, AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(4, 12, 14, 4) };
        readonly PsButton _addFolder = new("Add a folder..."), _removeFolder = new("Remove folder");

        // Settings
        readonly TextBox _site = Theme.Input(380);
        readonly CheckBox _sharePlays = new() { Text = "Help rank popular scripts", AutoSize = true, ForeColor = Theme.Text, Font = Theme.Bold, Margin = new Padding(0, 2, 0, 6) };
        readonly Label _playsWaiting = Theme.Label("", Theme.Small, Theme.Faint, 680);
        readonly ComboBox _want = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 380, FlatStyle = FlatStyle.Flat, BackColor = Theme.Panel2, ForeColor = Theme.Text };

        public MainForm(bool startHidden = false)
        {
            Text = "Paidscripts Helper";
            Font = Theme.Body;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            ClientSize = new Size(1020, 680);
            MinimumSize = new Size(860, 560);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            _data = new PlayerData(PlayerData.DefaultFolder);
            _settings = SharedSettings.Load(_data.Root);
            _settings.HelperPath = Application.ExecutablePath;
            _settings.Save(_data.Root);
            _days.Value = Math.Clamp(_settings.PassDays, 7, 30);

            Controls.Add(_content);
            Controls.Add(Sidebar());
            AddPage("Sign in", SignInPage());
            AddPage("Players", PlayersPage());
            AddPage("My scripts", ScriptsPage());
            AddPage("Sort files", SortPage());
            AddPage("Game tools", GamesPage());
            AddPage("Mod tools", ModsPage());   // scripters only, shown once the site says so
            AddPage("Settings", SettingsPage());
            var modNav = _pages.First(p => p.nav.Text == "Mod tools").nav;
            modNav.Sub = true;          // drawn under Game tools in the scripter color, so they read as one group
            modNav.Height = 36;
            modNav.Visible = false;
            FitNav(modNav.Parent);
            Show(0);
            // The pass can run out while the helper is open: check now and then.
            var gateTimer = new System.Windows.Forms.Timer { Interval = 5 * 60 * 1000 };
            gateTimer.Tick += (_, _) => { if (SignedIn != _wasSignedIn) RefreshAccount(); };
            gateTimer.Start();

            HandleCreated += (_, _) => Theme.DarkTitleBar(this);
            SetUpTray(startHidden);
            Shown += async (_, _) =>
            {
                UpdatePluginQuietly();
                StartDrive();
                RefreshAccount();
                RefreshScripts();
                await CheckSite();
                if (_data.HasPass) await SyncNow(quiet: true);
                await CheckForNewHelper();
            };
            FormClosing += (_, e) =>
            {
                if (Visible) RememberWindow();
                // While the drive is on, closing the window keeps the helper running by the clock.
                if (!_quitting && e.CloseReason == CloseReason.UserClosing && DriveHost.Running)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
                _signInCts?.Cancel();
                DriveHost.Stop();
                _tray?.Dispose();
                _data.Forget();
            };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FitToScreen();
        }

        /// <summary>Opens where and how big it was when it last closed (AIR 2026-12-02). The first time, it opens wide
        /// enough for every page (measured at this screen's text size) and about half as tall, never bigger than the screen.</summary>
        void FitToScreen()
        {
            try
            {
                var saved = _settings.HelperWindow;
                if (saved is { Count: >= 4 } && saved[2] >= MinimumSize.Width && saved[3] >= MinimumSize.Height)
                {
                    var r = new Rectangle(saved[0], saved[1], saved[2], saved[3]);
                    // Only if a good part of it is still on a screen (a monitor may have been unplugged).
                    if (Screen.AllScreens.Any(s => { var i = Rectangle.Intersect(s.WorkingArea, r); return i.Width >= 200 && i.Height >= 120; }))
                    {
                        StartPosition = FormStartPosition.Manual;
                        Bounds = r;
                        if (saved.Count >= 5 && saved[4] == 1) WindowState = FormWindowState.Maximized;
                        return;
                    }
                }

                var area = Screen.FromPoint(Cursor.Position).WorkingArea;
                var k = DeviceDpi / 96f;
                var side = Controls.OfType<Panel>().First(p => p.Dock == DockStyle.Left);
                int needW = 0, needH = 0;
                foreach (var (_, page) in _pages)
                {
                    var c = page is ScrollHost host ? host.Content : page;
                    var s = c.GetPreferredSize(Size.Empty);
                    needW = Math.Max(needW, page is ScrollHost h2 ? h2.NaturalWidth() : s.Width);
                    needH = Math.Max(needH, s.Height);
                }
                var sideH = side.Controls.Cast<Control>().Sum(c => c.Height) + (int)(40 * k);
                // Page margins (30 left, 24 top and bottom), room on the right and the scroll bar.
                var w = Math.Max(side.Width + needW + (int)(30 * k + 60 * k), (int)(1020 * k));
                var h = Math.Max(Math.Max(needH + (int)(48 * k + 16 * k), sideH), (int)(680 * k)) / 2;
                h = Math.Max(h, Math.Max(sideH, MinimumSize.Height));
                var frame = Size - ClientSize;
                w = Math.Min(w + frame.Width, area.Width);
                h = Math.Min(h + frame.Height, area.Height * 3 / 4);
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2, w, h);
            }
            catch { }
        }

        /// <summary>Keeps the window's place and size for next time.</summary>
        void RememberWindow()
        {
            try
            {
                if (WindowState == FormWindowState.Minimized && RestoreBounds.Width <= 0) return;
                var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                _settings.HelperWindow = new List<int> { r.X, r.Y, r.Width, r.Height, WindowState == FormWindowState.Maximized ? 1 : 0 };
                SaveSettings();
            }
            catch { }
        }

        SiteClient Client => new(_settings.SiteUrl, _data);
        void SaveSettings() => _settings.Save(_data.Root);

        // ---------------------------------------------------------------- Frame

        Control Sidebar()
        {
            var side = new Panel { Dock = DockStyle.Left, Width = 230, BackColor = Theme.Bg2 };
            side.Paint += (_, e) => { using var p = new Pen(Theme.Line); e.Graphics.DrawLine(p, side.Width - 1, 0, side.Width - 1, side.Height); };

            var brand = new Panel { Dock = DockStyle.Top, Height = 86, BackColor = Theme.Bg2 };
            // The logo and "paidscripts.fun" exactly as the site header shows them (drawn from the site, 4x size).
            var mark = LoadImage("brand.png");
            brand.Paint += (_, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                var k = DeviceDpi / 96f;
                if (mark != null)
                {
                    var w = Math.Min(brand.Width - 36 * k, mark.Width / 4f * k);
                    var h = w * mark.Height / mark.Width;
                    g.DrawImage(mark, new RectangleF(18 * k, 20 * k, w, h));
                }
                TextRenderer.DrawText(g, "Helper", Theme.Small, new Point((int)(60 * k), (int)(56 * k)), Theme.Faint);
            };

            var nav = new Panel { Dock = DockStyle.Top, Height = 10, BackColor = Theme.Bg2, Padding = new Padding(0, 6, 0, 0) };
            var foot = new Panel { Dock = DockStyle.Bottom, Height = 106, BackColor = Theme.Bg2, Padding = new Padding(22, 8, 12, 8) };
            _sideWho.Dock = DockStyle.Fill;
            foot.Controls.Add(_sideWho);
            SetUpUpdateButton(foot);

            side.Controls.Add(foot);
            side.Controls.Add(nav);
            side.Controls.Add(brand);
            side.Tag = nav;
            return side;
        }

        static Image LoadImage(string name)
        {
            try
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
                return s == null ? null : new Bitmap(s);
            }
            catch { return null; }
        }

        /// <summary>Makes the sidebar list exactly as tall as its visible rows.</summary>
        void FitNav(Control navPanel) =>
            navPanel.Height = _pages.Where(p => p.nav.Visible).Sum(p => p.nav.Height + 2) + 10;

        void AddPage(string title, Control page)
        {
            var navPanel = (Panel)Controls.OfType<Panel>().First(p => p.Dock == DockStyle.Left).Tag;
            var item = new NavItem(title);
            var index = _pages.Count;
            item.Click += (_, _) => Show(index);
            navPanel.Controls.Add(item);
            item.BringToFront();
            FitNav(navPanel); // one row per page, so a new page never pushes another one out of sight
            page.Visible = false;
            _content.Controls.Add(page);
            _pages.Add((item, page));
        }

        // Everything except Sign in and Settings works only while this PC is signed in (AIR 2026-12-02),
        // so the helper's extras (sorting, game tools, the drive...) can't be used on their own.
        static readonly HashSet<string> OpenWithoutSignIn = new() { "Sign in", "Settings" };

        bool SignedIn
        {
            get { try { _data.CurrentPass(); return true; } catch (LockError) { return false; } }
        }

        bool Gated(int index) => !OpenWithoutSignIn.Contains(_pages[index].nav.Text);

        /// <summary>Locks or unlocks the pages, the download watcher and the drive to match the sign-in.</summary>
        void ApplySignInGate()
        {
            var ok = SignedIn;
            foreach (var (nav, _) in _pages) { nav.Locked = !ok && !OpenWithoutSignIn.Contains(nav.Text); nav.Invalidate(); }
            var current = _pages.FindIndex(p => p.page.Visible);
            if (!ok && current >= 0 && Gated(current)) Show(0);
            RefreshWatch();
            if (ok) StartDrive();
            else if (DriveHost.Running) DriveHost.Stop();
            _wasSignedIn = ok;
        }

        bool _wasSignedIn;

        void Show(int index)
        {
            if (_pages[index].nav.Text == "Mod tools" && !ScripterTools) index = 0;
            if (Gated(index) && !SignedIn)
            {
                index = 0;
                _signStatus.Text = "Sign in first. The rest of the helper works once this PC is signed in to Paidscripts.";
                _signStatus.ForeColor = Theme.Warn;
            }
            for (var i = 0; i < _pages.Count; i++)
            {
                _pages[i].page.Visible = i == index;
                _pages[i].nav.Selected = i == index;
                _pages[i].nav.Invalidate();
            }
        }

        static ScrollHost Page(string title, string intro, params Control[] items)
        {
            var col = Stack();
            col.Controls.Add(Theme.Heading(title, big: true));
            if (intro != null) col.Controls.Add(Theme.Label(intro, null, Theme.Muted, 640));
            col.Controls.AddRange(items);
            return new ScrollHost(col);
        }

        static Card CardOf(params Control[] items)
        {
            var c = new Card();
            c.Controls.AddRange(items);
            c.MinimumSize = new Size(720, 0);
            return c;
        }

        // ---------------------------------------------------------------- Sign in

        Control SignInPage()
        {
            _nameRow.Controls.AddRange(new Control[] { _nameLabel, _name });
            var page = Page("Sign in", "Sign in once, then your scripts work offline. Every player you set up here uses this sign-in, so you never sign in inside a player.",
                CardOf(_who, _whoDetail),
                CardOf(Theme.Heading("Sign in"), _mode, _nameRow,
                    Row(Inline("Stay signed in for"), _days, Inline("days (7 to 30). After that, signing in again takes one click.")),
                    Row(_signIn, _cancel, _signOut), _signStatus),
                CardOf(Theme.Label("Your privacy", Theme.Bold, Theme.Text),
                    Theme.Label("Your password never goes through this helper. You type a short code on paidscripts.fun while you are signed in there, and this PC gets its own pass.", Theme.Small, Theme.Muted, 680),
                    Theme.Label("This PC's own key is sealed by Windows to your Windows account, so your sign-in cannot be copied to another PC.", Theme.Small, Theme.Muted, 680)));

            _cancel.Visible = false;
            _days.ValueChanged += (_, _) => { _settings.PassDays = (int)_days.Value; SaveSettings(); };
            _name.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; _signIn.PerformClick(); } };
            _signIn.Click += async (_, _) => await SignIn();
            _cancel.Click += (_, _) => _signInCts?.Cancel();
            _signOut.Click += async (_, _) =>
            {
                await Busy(_signStatus, "Signing out...", async () =>
                {
                    await Client.SignOut();
                    return "Signed out on this PC. Your locked files stay where they are and open again after you sign in.";
                });
                RefreshAccount();
                RefreshScripts();
            };
            return page;
        }

        async Task CheckSite()
        {
            try { _testMode = await Client.IsTestMode(); }
            catch (LockError) { _testMode = null; }
            string moved = null;
            if (_testMode == null && !string.Equals(_settings.SiteUrl?.Trim().TrimEnd('/'), SharedSettings.DefaultSite, StringComparison.OrdinalIgnoreCase))
            {
                // An old site address (like the local test site) that no longer answers: use paidscripts.fun when it does.
                try
                {
                    var live = await new SiteClient(SharedSettings.DefaultSite, _data).IsTestMode();
                    moved = _settings.SiteUrl;
                    _settings.SiteUrl = SharedSettings.DefaultSite;
                    SaveSettings();
                    _site.Text = _settings.SiteUrl;
                    _testMode = live;
                }
                catch (LockError) { }
            }
            if (_testMode == true)
                _mode.Text = "The site is in test mode: type any test name and you are signed in as that person.";
            else if (_testMode == false)
                _mode.Text = "Clicking Sign in shows a short code and opens paidscripts.fun/pair in your browser. Type the code there (signed in on the site), and this PC signs in by itself.";
            else
                _mode.Text = $"Could not reach the site at {_settings.SiteUrl}. Scripts you already have still play. Check the site address under Settings.";
            if (moved != null) _mode.Text = $"{moved} didn't answer, so the helper now uses {SharedSettings.DefaultSite}. " + _mode.Text;
            _nameRow.Visible = _testMode == true;
        }

        async Task SignIn()
        {
            if (_testMode == null) await CheckSite();
            _signInCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var ct = _signInCts.Token;
            _cancel.Visible = _testMode == false;
            await Busy(_signStatus, _testMode == false ? "Getting a sign-in code..." : "Signing in...", async () =>
            {
                PassInfo p;
                if (_testMode == false)
                    p = await Client.SignInWithCode((int)_days.Value, "Paidscripts Helper", (code, link) =>
                    {
                        _signStatus.Text = $"Your code: {code}\nType it at {link.Split('?')[0]} (it just opened in your browser). Waiting...";
                        _signStatus.ForeColor = Theme.Text;
                        OpenBrowser(link);
                    }, ct);
                else
                {
                    if (string.IsNullOrWhiteSpace(_name.Text))
                        throw new LockError("Type a test name first, for example DemoFan.");
                    p = await Client.SignInTestMode(_name.Text.Trim(), (int)_days.Value, ct);
                }
                var r = await Client.Sync(_settings.Want, ct);
                return $"Signed in. " + Describe(r);
            });
            _cancel.Visible = false;
            RefreshAccount();
            RefreshScripts();
        }

        static void OpenBrowser(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { Clipboard.SetText(url); MessageBox.Show("Your browser did not open. The sign-in address is copied: paste it into your browser."); }
        }

        /// <summary>The site said this PC is signed out (or the account is banned): the pass is already dropped,
        /// so show it everywhere. Background syncs stop by themselves, since they only run with a pass.</summary>
        void SignedOutBySite()
        {
            if (InvokeRequired) { BeginInvoke(SignedOutBySite); return; }
            RefreshAccount();
            _signStatus.ForeColor = Theme.Warn;
            _signStatus.Text = _data.SignedOutNote ?? "Please sign in again.";
            RefreshScripts();
        }

        void RefreshAccount()
        {
            try
            {
                var p = _data.CurrentPass();
                _who.Text = $"Signed in as {p.Username}";
                _who.ForeColor = Theme.Text;
                _whoDetail.Text = $"Paidscripts account {p.Account}. This PC works offline until {p.ExpiresText}.";
                _sideWho.Text = $"Signed in as {p.Username}\nOffline until {p.ExpiresText}";
                _signOut.Enabled = true;
            }
            catch (LockError e)
            {
                // Signed out by the site (from the website's Account page, a pass that is no longer valid, or a ban).
                var note = _data.SignedOutNote;
                _who.Text = _data.HasPass || note != null ? "Please sign in again" : "Not signed in";
                _who.ForeColor = Theme.Warn;
                _whoDetail.Text = e.Message;
                _sideWho.Text = note != null ? "Please sign in again" : "Not signed in";
                _signOut.Enabled = _data.HasPass;
            }
            ApplySignInGate();
            _ = RefreshMe();
        }

        // ---------------------------------------------------------------- Players

        Control PlayersPage()
        {
            _mfpPanel.Controls.Add(Theme.Label("Where is MultiFunPlayer.exe?", Theme.Bold, Theme.Text));
            _mfpPanel.Controls.Add(Row(_mfpPath));
            _mfpPanel.Controls.Add(Row(_find, _browse));
            _mfpPanel.Controls.Add(Row(_setUp, _remove));
            _mfpPanel.Controls.Add(_mfpStatus);

            var detail = new Card { MinimumSize = new Size(560, 380) };
            detail.Controls.AddRange(new Control[] { _playerName, _playerAbout, OpenPlayerRow(), _mfpPanel, DrivePanel(), HandyPanel(), AskPanel() });

            var listCard = new Card { Padding = new Padding(6), Margin = new Padding(0, 0, 16, 14) };
            listCard.Controls.Add(_players);

            var row = Row(listCard, detail);
            row.WrapContents = false;
            var page = Page("Players", "Which player do you use? Pick it, and the helper sets it up to play your locked scripts.", row);

            foreach (var p in Players.All) _players.Items.Add(p);
            Theme.DarkScrollbars(_players);
            _players.DrawItem += (_, e) =>
            {
                if (e.Index < 0) return;
                var p = (PlayerInfo)_players.Items[e.Index];
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bg = new SolidBrush(Theme.Panel)) g.FillRectangle(bg, e.Bounds);
                var r = new RectangleF(e.Bounds.X + 2, e.Bounds.Y + 3, e.Bounds.Width - 4, e.Bounds.Height - 6);
                if ((e.State & DrawItemState.Selected) != 0)
                {
                    using var path = Theme.Rounded(r, 9);
                    using var sel = new SolidBrush(Theme.Panel2);
                    g.FillPath(sel, path);
                    using var pen = new Pen(Theme.Accent);
                    g.DrawPath(pen, path);
                }
                TextRenderer.DrawText(g, p.Name, Theme.Bold, new Rectangle(e.Bounds.X + 14, e.Bounds.Y, e.Bounds.Width - 100, e.Bounds.Height),
                    Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                var ask = p.Kind == PlayerKind.Ask;
                // "Working" (green) while the player is actually running with Paidscripts; "Ready" (blue) when it can be used.
                var working = _working.Contains(p.Name);
                var tag = ask ? "Ask" : working ? "\u25CF Working" : p.Supported ? "Ready" : "Coming";
                var tagColor = ask ? Theme.Muted : working ? Theme.Good : p.Supported ? Theme.Accent : Theme.Faint;
                var tagSize = TextRenderer.MeasureText(tag, Theme.Small);
                var tr = new RectangleF(e.Bounds.Right - tagSize.Width - 22, e.Bounds.Y + (e.Bounds.Height - 22) / 2f, tagSize.Width + 12, 22);
                using (var tp = Theme.Rounded(tr, 11))
                using (var tb = new SolidBrush(Color.FromArgb(working ? 55 : ask ? 30 : p.Supported ? 40 : 30, tagColor)))
                    g.FillPath(tb, tp);
                TextRenderer.DrawText(g, tag, Theme.Small, Rectangle.Round(tr), tagColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            };
            _players.SelectedIndexChanged += (_, _) => { ShowPlayer(); _players.Invalidate(); };
            var workingTimer = new System.Windows.Forms.Timer { Interval = 4000 };
            workingTimer.Tick += (_, _) => RefreshWorking();
            workingTimer.Start();
            RefreshWorking();
            _players.SelectedIndex = 0;

            _mfpPath.Text = _settings.MultiFunPlayerPath ?? "";
            _mfpPath.Leave += (_, _) => { _settings.MultiFunPlayerPath = _mfpPath.Text.Trim().Trim('"'); SaveSettings(); RefreshMfp(); };
            _find.Click += async (_, _) =>
            {
                _mfpStatus.Text = "Looking for MultiFunPlayer...";
                _find.Enabled = false;
                var found = await Task.Run(MultiFunPlayer.Find);
                _find.Enabled = true;
                if (found == null)
                {
                    _mfpStatus.Text = "Could not find MultiFunPlayer.exe. Click Browse and pick it yourself (it is in the folder you unzipped MultiFunPlayer to).";
                    return;
                }
                _mfpPath.Text = found;
                _settings.MultiFunPlayerPath = found;
                SaveSettings();
                RefreshMfp();
            };
            _browse.Click += (_, _) =>
            {
                using var dlg = new OpenFileDialog { Filter = "MultiFunPlayer|MultiFunPlayer.exe|Programs|*.exe", Title = "Pick MultiFunPlayer.exe" };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _mfpPath.Text = dlg.FileName;
                _settings.MultiFunPlayerPath = dlg.FileName;
                SaveSettings();
                RefreshMfp();
            };
            _setUp.Click += (_, _) =>
            {
                try
                {
                    MultiFunPlayer.Install(_settings.MultiFunPlayerPath);
                    RefreshMfp();
                    _mfpStatus.Text += MultiFunPlayer.IsRunning()
                        ? " MultiFunPlayer is open, so it picks the plugin up by itself in a few seconds. Then click the plug icon at the top right of MultiFunPlayer and press the play button next to Paidscripts."
                        : " Open MultiFunPlayer, click the plug icon at the top right and press the play button next to Paidscripts. Do this each time you open MultiFunPlayer.";
                }
                catch (Exception e) { _mfpStatus.Text = "Could not set it up: " + e.Message; }
            };
            _remove.Click += (_, _) =>
            {
                try { MultiFunPlayer.Remove(_settings.MultiFunPlayerPath); RefreshMfp(); }
                catch (Exception e) { _mfpStatus.Text = "Could not remove it: " + e.Message; }
            };
            return page;
        }

        void ShowPlayer()
        {
            var p = Players.All[Math.Max(0, _players.SelectedIndex)];
            _playerName.Text = p.Name;
            _playerAbout.Text = p.About;
            _mfpPanel.Visible = p.Kind == PlayerKind.Plugin;
            if (_mfpPanel.Visible) RefreshMfp();
            _drivePanel.Visible = p.Kind == PlayerKind.Drive || p.Kind == PlayerKind.AnyDrive;
            if (_drivePanel.Visible) RefreshDrivePlayer(p);
            _handyPanel.Visible = p.Kind == PlayerKind.Handy;
            _askPanel.Visible = p.Kind == PlayerKind.Ask;
            RefreshOpenButton(p);
            if (_askPanel.Visible) _ = LoadRequests();
        }

        // ---------------------------------------------------------------- Which players are working right now

        HashSet<string> _working = new();

        /// <summary>Works out which players are running with Paidscripts right now, for the green "Working" tags.</summary>
        void RefreshWorking()
        {
            if (!Visible || WindowState == FormWindowState.Minimized) return;
            var now = new HashSet<string>();
            var signedIn = SignedIn;
            foreach (var p in Players.All)
            {
                try
                {
                    var on = signedIn && p.Kind switch
                    {
                        PlayerKind.Plugin => MultiFunPlayerAlive(),
                        PlayerKind.Drive => DriveHost.Running && _settings.DrivePlayers.Any(x => p.Exes.Any(e => string.Equals(Path.GetFileName(x), e, StringComparison.OrdinalIgnoreCase)) && IsRunning(x)),
                        PlayerKind.AnyDrive => DriveHost.Running && _settings.DrivePlayers.Any(x => !Players.All.Any(n => n.Exes.Any(e => string.Equals(Path.GetFileName(x), e, StringComparison.OrdinalIgnoreCase))) && IsRunning(x)),
                        PlayerKind.Handy => OwnedForms.OfType<HandyPlayer>().Any(f => f.Visible),
                        _ => false,
                    };
                    if (on) now.Add(p.Name);
                }
                catch { }
            }
            if (now.SetEquals(_working)) return;
            _working = now;
            _players.Invalidate();
            if (_players.SelectedItem is PlayerInfo { Kind: PlayerKind.Plugin }) RefreshMfp();
        }

        /// <summary>The plugin writes the time to players\multifunplayer.alive every 30 seconds while it runs.</summary>
        bool MultiFunPlayerAlive()
        {
            var f = Path.Combine(_data.Root, "players", "multifunplayer.alive");
            if (!File.Exists(f) || !long.TryParse(File.ReadAllText(f).Trim(), out var t)) return false;
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds() - t < 90 && MultiFunPlayer.IsRunning();
        }

        static bool IsRunning(string exe)
        {
            var name = Path.GetFileNameWithoutExtension(exe);
            var ps = Process.GetProcessesByName(name);
            try { return ps.Length > 0; }
            finally { foreach (var p in ps) p.Dispose(); }
        }

        void RefreshMfp()
        {
            var exe = _settings.MultiFunPlayerPath;
            var ok = !string.IsNullOrWhiteSpace(exe) && File.Exists(exe);
            _setUp.Enabled = ok;
            _remove.Enabled = ok && MultiFunPlayer.InstalledVersion(exe) > 0;
            _mfpStatus.ForeColor = Theme.Text;
            if (!ok)
            {
                _mfpStatus.Text = string.IsNullOrWhiteSpace(exe) ? "Click \"Find it for me\", or Browse to MultiFunPlayer.exe." : "There is no MultiFunPlayer.exe at that place.";
                _setUp.Text = "Set up";
                return;
            }
            var have = MultiFunPlayer.InstalledVersion(exe);
            var mine = MultiFunPlayer.VersionOf(MultiFunPlayer.EmbeddedPlugin());
            if (have == 0) { _setUp.Text = "Set up"; _mfpStatus.Text = "Not set up yet. Click Set up to add the Paidscripts plugin to MultiFunPlayer."; }
            else if (have < mine) { _setUp.Text = "Update"; _mfpStatus.ForeColor = Theme.Warn; _mfpStatus.Text = $"Set up, but with an older plugin (version {have}). Click Update for version {mine}."; }
            else if (_working.Contains("MultiFunPlayer")) { _setUp.Text = "Set up again"; _mfpStatus.ForeColor = Theme.Good; _mfpStatus.Text = $"Working: the Paidscripts plugin (version {have}) is running in MultiFunPlayer right now. Locked scripts play by themselves."; }
            else { _setUp.Text = "Set up again"; _mfpStatus.ForeColor = Theme.Accent; _mfpStatus.Text = $"Set up (plugin version {have}). It starts by itself when you open MultiFunPlayer, and this says Working while it runs."; }
        }

        // ---------------------------------------------------------------- My scripts

        Control ScriptsPage()
        {
            _list.Columns.Add("Script", 300);
            _list.Columns.Add("Files", 160);
            _list.Columns.Add("Works offline until", 170);
            _list.Columns.Add("In folder", 200);
            _list.Width = 834;

            var other = new Pill("Other folder...") { Dim = true };
            other.Click += (_, _) => PickOtherFolder();
            _pills.Tag = other;

            var page = Page("My scripts", "Your locked scripts, one folder at a time. Pick a folder to see what is in it.",
                _syncStatus, _pills, ScriptSearchRow(), _list, _listEmpty);
            page.AddCorner(_sync);
            _sync.Click += async (_, _) => await SyncNow(quiet: false);
            return page;
        }

        /// <summary>Browse to any folder. If it is not one of the saved folders, offer to save it.</summary>
        void PickOtherFolder()
        {
            using var dlg = new FolderBrowserDialog { Description = "Pick a folder with locked scripts", UseDescriptionForTitle = true };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var path = dlg.SelectedPath;
            var saved = _settings.ScriptFolders.FirstOrDefault(f => SamePath(f.Path, path));
            if (saved != null || SamePath(path, _data.LibraryFolder))
            {
                _showing = saved;
                RefreshScripts();
                return;
            }
            using var ask = new AskSave(path);
            var answer = ask.ShowDialog(this);
            var folder = new ScriptFolder { Path = path, Subfolders = ask.Subfolders };
            if (answer == DialogResult.Yes)
            {
                _settings.ScriptFolders.Add(folder);
                SaveSettings();
                _unsaved = null;
            }
            else _unsaved = folder;
            _showing = folder;
            RefreshScripts();
        }

        static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        async Task SyncNow(bool quiet)
        {
            _sync.Enabled = false;
            await Busy(_syncStatus, "Syncing...", async () => Describe(await Client.Sync(_settings.Want)), quiet);
            _sync.Enabled = true;
            RefreshAccount();
            RefreshScripts();
            RefreshPlays();
            _driveModel?.Forget();
        }

        void RefreshScripts()
        {
            // Settings: the saved folders.
            _folders.BeginUpdate();
            _folders.Items.Clear();
            _folders.Items.Add(new ListViewItem(new[] { "Paidscripts library (where Sync puts new scripts)", "" }) { ForeColor = Theme.Muted });
            foreach (var f in _settings.ScriptFolders)
                _folders.Items.Add(new ListViewItem(new[] { f.Path, f.Subfolders ? "Yes" : "No" })
                { Tag = f, ForeColor = Directory.Exists(f.Path) ? Theme.Text : Theme.Bad, ToolTipText = Directory.Exists(f.Path) ? f.Path : "This folder is not there right now." });
            _folders.EndUpdate();
            FitHeight(_folders);
            _removeFolder.Enabled = _folders.SelectedItems.Count > 0 && _folders.SelectedItems[0].Tag is ScriptFolder;

            // My scripts: the folder switcher.
            if (_showing != null && _showing != _unsaved && !_settings.ScriptFolders.Contains(_showing)) _showing = null;
            _pills.SuspendLayout();
            foreach (var c in _pills.Controls.OfType<Pill>().Where(c => c != _pills.Tag).ToList()) { _pills.Controls.Remove(c); c.Dispose(); }
            _pills.Controls.Clear();
            void AddPill(string text, ScriptFolder f, string tip)
            {
                var pill = new Pill(text) { Selected = f == _showing, Dim = f != null && !Directory.Exists(f.Path) };
                pill.Click += (_, _) => { _showing = f; RefreshScripts(); };
                _tips.SetToolTip(pill, tip);
                _pills.Controls.Add(pill);
            }
            AddPill("Library", null, "Your Paidscripts library, where Sync puts new scripts");
            foreach (var f in _settings.ScriptFolders)
                AddPill(FolderName(f.Path), f, f.Path + (f.Subfolders ? "  (and its subfolders)" : ""));
            if (_unsaved != null)
                AddPill(FolderName(_unsaved.Path) + " (not saved)", _unsaved, _unsaved.Path);
            _pills.Controls.Add((Control)_pills.Tag);
            _pills.ResumeLayout();

            // My scripts: what is in the folder being shown (read in the background).
            LoadScriptRows();
        }

        static string FolderName(string path)
        {
            var name = Path.GetFileName(path.TrimEnd('\\', '/'));
            return string.IsNullOrEmpty(name) ? path : name;
        }

        readonly ToolTip _tips = new();

        // ---------------------------------------------------------------- Settings

        Control SettingsPage()
        {
            _folders.Columns.Add("Folder", 560);
            _folders.Columns.Add("Subfolders", 120);
            _folders.Width = 684;
            var page = Page("Settings", null,
                CardOf(Theme.Heading("Your script folders"),
                    Theme.Label("Where you keep locked scripts. Players look in all of these, along with the folder next to each video, and My scripts lets you flip between them. Your Paidscripts library is always included.", Theme.Small, Theme.Muted, 680),
                    _folders, Row(_addFolder, _subfolders, _removeFolder)),
                CardOf(Theme.Heading("Popular scripts"), _sharePlays,
                    Theme.Label("When you have played through at least half of a script's movement (long still parts don't count, and neither does skipping ahead), that counts as one play. Plays are sent to paidscripts.fun when you sync, so the site can show what people play most. Only the script, which video and the day are sent, and each script counts at most once a day for you. Nothing else about you or this PC.", Theme.Small, Theme.Muted, 680),
                    _playsWaiting),
                CardOf(Theme.Heading("Site address"), Theme.Label("Where the helper signs in and syncs. Leave it as it is unless you were told otherwise.", Theme.Small, Theme.Muted, 680), _site),
                CardOf(Theme.Heading("Multi-axis scripts"), Theme.Label("Which locked files to fetch for scripts with extra axes.", Theme.Small, Theme.Muted, 680), _want));

            _addFolder.Click += (_, _) =>
            {
                using var dlg = new FolderBrowserDialog { Description = "Pick a folder where you keep locked scripts", UseDescriptionForTitle = true };
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                var existing = _settings.ScriptFolders.FirstOrDefault(f => SamePath(f.Path, dlg.SelectedPath));
                if (existing != null) existing.Subfolders = _subfolders.Checked;
                else _settings.ScriptFolders.Add(new ScriptFolder { Path = dlg.SelectedPath, Subfolders = _subfolders.Checked });
                if (_unsaved != null && SamePath(_unsaved.Path, dlg.SelectedPath)) { _showing = null; _unsaved = null; }
                SaveSettings();
                RefreshScripts();
            };
            _subfolders.CheckedChanged += (_, _) =>
            {
                if (_folders.SelectedItems.Count == 0) return;
                foreach (ListViewItem it in _folders.SelectedItems)
                    if (it.Tag is ScriptFolder f) f.Subfolders = _subfolders.Checked;
                SaveSettings();
                RefreshScripts();
            };
            _folders.SelectedIndexChanged += (_, _) =>
            {
                if (_folders.SelectedItems.Count > 0 && _folders.SelectedItems[0].Tag is ScriptFolder f)
                    _subfolders.Checked = f.Subfolders;
                _removeFolder.Enabled = _folders.SelectedItems.Count > 0 && _folders.SelectedItems[0].Tag is ScriptFolder;
            };
            _removeFolder.Enabled = false;
            _removeFolder.Click += (_, _) =>
            {
                foreach (ListViewItem it in _folders.SelectedItems)
                    if (it.Tag is ScriptFolder f) _settings.ScriptFolders.Remove(f);
                SaveSettings();
                RefreshScripts();
            };

            _sharePlays.Checked = _settings.SharePlays;
            _sharePlays.CheckedChanged += (_, _) =>
            {
                _settings.SharePlays = _sharePlays.Checked;
                SaveSettings();
                if (!_sharePlays.Checked) PlayLog.Remove(_data, PlayLog.Pending(_data)); // turned off: forget unsent plays too
                RefreshPlays();
            };
            RefreshPlays();

            _site.Text = _settings.SiteUrl;
            _site.Leave += async (_, _) =>
            {
                var v = _site.Text.Trim().TrimEnd('/');
                if (v == _settings.SiteUrl) return;
                _settings.SiteUrl = v;
                SaveSettings();
                await CheckSite();
            };
            _want.Items.AddRange(new object[] { "Both (stroke only and every axis)", "Stroke only", "Every axis" });
            _want.SelectedIndex = _settings.Want == "stroke" ? 1 : _settings.Want == "multi" ? 2 : 0;
            _want.SelectedIndexChanged += (_, _) => { _settings.Want = new[] { "both", "stroke", "multi" }[_want.SelectedIndex]; SaveSettings(); };
            return page;
        }

        // ---------------------------------------------------------------- Bits

        void RefreshPlays()
        {
            var n = PlayLog.Pending(_data).Count;
            _playsWaiting.Text = n == 0 ? "" : $"{n} play(s) waiting to be sent with the next sync.";
        }

        static string Describe(SyncResult r) =>
            $"Synced {r.Licenses} script(s), {r.Files.Count} new locked file(s)."
            + (r.Problems.Count > 0 ? " Problems: " + string.Join(" ", r.Problems) : "");

        async Task Busy(Label status, string working, Func<Task<string>> work, bool quiet = false)
        {
            if (!quiet) { status.Text = working; status.ForeColor = Theme.Muted; }
            UseWaitCursor = !quiet;
            try { status.Text = await work(); status.ForeColor = Theme.Good; }
            catch (OperationCanceledException) { status.Text = "Stopped."; status.ForeColor = Theme.Muted; }
            catch (LockError e) { if (!quiet || _data.HasPass || e.SignedOut) { status.Text = e.Message; status.ForeColor = Theme.Warn; } if (e.SignedOut) SignedOutBySite(); }
            catch (Exception e) { status.Text = "Something went wrong: " + e.Message; status.ForeColor = Theme.Bad; }
            finally { UseWaitCursor = false; }
        }

        static void OpenFolder(string path)
        {
            try { Directory.CreateDirectory(path); Process.Start("explorer.exe", "\"" + path + "\""); } catch { }
        }

        static FlowLayoutPanel Stack() => new()
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.Transparent,
        };

        static FlowLayoutPanel Row(params Control[] items)
        {
            var r = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 2, 0, 8), WrapContents = true, BackColor = Color.Transparent,
            };
            r.Controls.AddRange(items);
            return r;
        }

        static Label Inline(string s) => new() { Text = s, AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 9, 8, 0), BackColor = Color.Transparent };

        /// <summary>Makes a list exactly as tall as its rows, so it never shows its own scrollbar (the page scrolls instead).</summary>
        static void FitHeight(ListView lv)
        {
            var n = lv.Items.Count;
            if (!lv.IsHandleCreated && lv.Parent != null) _ = lv.Handle; // so the real row size is known
            var h = lv.IsHandleCreated && n > 0 ? lv.GetItemRect(n - 1).Bottom + 2 : 30 + n * 30 + 2;
            lv.Height = Math.Max(h, 34);
        }

        /// <summary>A details list drawn in the Paidscripts colors.</summary>
        static ListView DarkList()
        {
            var lv = new ListView
            {
                View = View.Details, FullRowSelect = true, HideSelection = false, OwnerDraw = true, BorderStyle = BorderStyle.None,
                BackColor = Theme.Panel, ForeColor = Theme.Text, ShowItemToolTips = true, MultiSelect = false, Margin = new Padding(0, 4, 0, 12),
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
            };
            Theme.DarkScrollbars(lv);
            lv.DrawColumnHeader += (_, e) =>
            {
                using (var b = new SolidBrush(Theme.Panel2)) e.Graphics.FillRectangle(b, e.Bounds);
                using (var p = new Pen(Theme.Line)) e.Graphics.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                TextRenderer.DrawText(e.Graphics, e.Header.Text, Theme.Small, Rectangle.Inflate(e.Bounds, -8, 0), Theme.Muted,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            };
            lv.DrawItem += (_, e) => { };
            lv.DrawSubItem += (_, e) =>
            {
                var selected = e.Item.Selected;
                using (var b = new SolidBrush(selected ? Theme.Panel2 : (e.ItemIndex % 2 == 0 ? Theme.Panel : Color.FromArgb(255, 0x16, 0x1f, 0x31)))) e.Graphics.FillRectangle(b, e.Bounds);
                if (selected && e.ColumnIndex == 0)
                    using (var a = new SolidBrush(Theme.Accent)) e.Graphics.FillRectangle(a, e.Bounds.Left, e.Bounds.Top + 3, 3, e.Bounds.Height - 6);
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, Theme.Body, Rectangle.Inflate(e.Bounds, -8, 0),
                    e.ColumnIndex == 0 ? e.Item.ForeColor : Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            };
            // Taller rows.
            var il = new ImageList { ImageSize = new Size(1, 30) };
            lv.SmallImageList = il;
            return lv;
        }
    }

    /// <summary>"Save this folder?" in the Paidscripts look.</summary>
    sealed class AskSave : Form
    {
        readonly CheckBox _sub = new() { Text = "Also look in its subfolders", Checked = true, AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 4, 0, 14) };
        public bool Subfolders => _sub.Checked;

        public AskSave(string path)
        {
            Text = "Save this folder?";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            Font = Theme.Body;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(22, 18, 22, 16);

            var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = Color.Transparent };
            col.Controls.Add(Theme.Heading("Add this folder to your saved folders?"));
            col.Controls.Add(Theme.Label(path, Theme.Bold, Theme.Text, 460));
            col.Controls.Add(Theme.Label("Saved folders show up on My scripts for quick switching, and your players look in them for locked scripts. You can change them any time in Settings.", null, Theme.Muted, 460));
            col.Controls.Add(_sub);
            var yes = new PsButton("Save it", true) { DialogResult = DialogResult.Yes };
            var no = new PsButton("Just look this time") { DialogResult = DialogResult.No };
            var row = new FlowLayoutPanel { AutoSize = true, BackColor = Color.Transparent, WrapContents = false };
            row.Controls.Add(yes);
            row.Controls.Add(no);
            col.Controls.Add(row);
            Controls.Add(col);
            AcceptButton = yes;
            CancelButton = no;
            HandleCreated += (_, _) => Theme.DarkTitleBar(this);
        }
    }
}
