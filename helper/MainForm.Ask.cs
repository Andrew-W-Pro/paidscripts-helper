// The Players page part where people ask for players that are not supported yet.
// Everyone sees the same list and can upvote, so the most wanted ones get added first.
// Added ones show an ADDED band. The list lives on the site.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Paidscripts.Funlock;

namespace Paidscripts.Helper
{
    public sealed partial class MainForm
    {
        readonly FlowLayoutPanel _askPanel = Stack();
        readonly TextBox _askName = Theme.Input(220), _askUrl = Theme.Input(280);
        readonly PsButton _askSend = new("Ask for it", true);
        readonly Label _askStatus = Theme.Label("", null, Theme.Text, 520);
        readonly FlowLayoutPanel _askList = Stack();
        bool _askBusy;

        Control AskPanel()
        {
            _askPanel.Controls.Add(Theme.Label("Player name", Theme.Bold, Theme.Text));
            _askPanel.Controls.Add(Row(_askName));
            _askPanel.Controls.Add(Theme.Label("Its website (optional)", Theme.Bold, Theme.Text));
            _askPanel.Controls.Add(Row(_askUrl, _askSend));
            _askPanel.Controls.Add(_askStatus);
            _askPanel.Controls.Add(Theme.Heading("What people asked for"));
            _askPanel.Controls.Add(Theme.Label("Click the arrow to vote for the ones you want too. Click it again to take your vote back.", Theme.Small, Theme.Muted, 520));
            _askPanel.Controls.Add(_askList);
            _askPanel.Visible = false;
            _askUrl.PlaceholderText = "https://";
            _askName.PlaceholderText = "For example: MyPlayer";
            _askSend.Click += async (_, _) => await Ask();
            _askName.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await Ask(); } };
            return _askPanel;
        }

        void AskSays(string text, Color? color = null) { _askStatus.ForeColor = color ?? Theme.Text; _askStatus.Text = text; }

        async Task Ask()
        {
            if (_askBusy) return;
            var name = (_askName.Text ?? "").Trim();
            var url = (_askUrl.Text ?? "").Trim();
            if (name.Length < 2 || name.Length > 60) { AskSays("Type the player's name (2 to 60 letters).", Theme.Warn); return; }
            if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http"))) { AskSays("The website should start with https://", Theme.Warn); return; }
            var known = Players.All.FirstOrDefault(p => p.Kind != PlayerKind.Ask && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (known != null) { AskSays($"{known.Name} is already in the list on the left.", Theme.Warn); return; }
            _askBusy = true; _askSend.Enabled = false;
            try
            {
                var r = await Client.AskForPlayer(name, url);
                _askName.Text = ""; _askUrl.Text = "";
                AskSays(r.Votes > 1 ? $"Someone already asked for {r.Name}, so your vote went to theirs. Thanks!" : $"Thanks! {r.Name} is on the list now.", Theme.Good);
                await LoadRequests();
            }
            catch (LockError e) { if (e.SignedOut) SignedOutBySite(); AskSays(e.Message, Theme.Warn); }
            finally { _askBusy = false; _askSend.Enabled = true; }
        }

        async Task LoadRequests()
        {
            List<PlayerRequest> list;
            try { list = await Client.PlayerRequests(); }
            catch (LockError e) { if (e.SignedOut) SignedOutBySite(); ShowRequests(null, "Could not load the list: " + e.Message); return; }
            ShowRequests(list, null);
        }

        void ShowRequests(List<PlayerRequest> list, string problem)
        {
            _askList.SuspendLayout();
            foreach (Control c in _askList.Controls.Cast<Control>().ToList()) c.Dispose();
            _askList.Controls.Clear();
            if (problem != null) _askList.Controls.Add(Theme.Label(problem, null, Theme.Warn, 520));
            else if (list.Count == 0) _askList.Controls.Add(Theme.Label("Nobody has asked yet. Be the first!", null, Theme.Muted, 520));
            else
                foreach (var r in list.OrderBy(r => r.Added).ThenByDescending(r => r.Added ? 0 : r.Votes))
                    _askList.Controls.Add(new RequestRow(r, Vote, OpenLink));
            _askList.ResumeLayout();
        }

        async Task Vote(RequestRow row)
        {
            if (_askBusy) return;
            if (!_data.HasPass) { AskSays("Sign in first, so each person counts once.", Theme.Warn); return; }
            _askBusy = true;
            try { row.Update(await Client.VoteForPlayer(row.Request.Id, !row.Request.Mine)); AskSays(""); }
            catch (LockError e) { if (e.SignedOut) SignedOutBySite(); AskSays(e.Message, Theme.Warn); }
            finally { _askBusy = false; }
        }
    }

    /// <summary>One asked-for player: name, link, votes with an arrow to vote, and an ADDED band once it is done.</summary>
    sealed class RequestRow : Control
    {
        public PlayerRequest Request { get; private set; }
        readonly Func<RequestRow, Task> _vote;
        readonly Action<string> _open;
        Rectangle _voteBox, _linkBox;
        bool _hoverVote, _hoverLink;

        public RequestRow(PlayerRequest r, Func<RequestRow, Task> vote, Action<string> open)
        {
            Request = r; _vote = vote; _open = open;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Size = new Size(520, r.Added && !string.IsNullOrWhiteSpace(r.AddedNote) ? 74 : 58);
            Margin = new Padding(0, 0, 0, 8);
            Cursor = Cursors.Default;
        }

        public void Update(PlayerRequest r) { Request = r; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.BackOf(Parent));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = Request;
            var k = DeviceDpi / 96f;
            var box = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using (var path = Theme.Rounded(box, 10))
            {
                using var b = new SolidBrush(Theme.Panel2);
                g.FillPath(b, path);
                using var pen = new Pen(r.Added ? Color.FromArgb(120, Theme.Good) : Theme.Line);
                g.DrawPath(pen, path);
            }

            // Votes on the left: an arrow and the count. Filled in when it is your vote.
            var vw = (int)(56 * k);
            _voteBox = r.Added ? Rectangle.Empty : new Rectangle((int)(8 * k), (int)(7 * k), vw, Height - (int)(14 * k));
            var vb = r.Added ? new Rectangle((int)(8 * k), (int)(7 * k), vw, Height - (int)(14 * k)) : _voteBox;
            using (var vp = Theme.Rounded(vb, 8))
            {
                var on = r.Mine && !r.Added;
                using var fill = on ? new SolidBrush(Theme.AccentBtn) : new SolidBrush(_hoverVote ? Theme.Line : Theme.Panel);
                g.FillPath(fill, vp);
                var ink = on ? Theme.AccentInk : r.Added ? Theme.Faint : Theme.Text;
                var cx = vb.X + vb.Width / 2f; var top = vb.Y + 9 * k;
                using (var ab = new SolidBrush(ink))
                    g.FillPolygon(ab, new[] { new PointF(cx, top), new PointF(cx - 7 * k, top + 8 * k), new PointF(cx + 7 * k, top + 8 * k) });
                TextRenderer.DrawText(g, r.Votes.ToString(), Theme.SmallBold, new Rectangle(vb.X, (int)(top + 9 * k), vb.Width, vb.Bottom - (int)(top + 9 * k)), ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.Top);
            }

            // Name, link and the note an admin left when it was added.
            var x = vb.Right + (int)(12 * k);
            var textW = Width - x - (int)(r.Added ? 96 * k : 14 * k);
            TextRenderer.DrawText(g, r.Name, Theme.Bold, new Rectangle(x, (int)(9 * k), textW, (int)(20 * k)), Theme.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            var link = r.SafeUrl;
            if (link != null)
            {
                var shown = new Uri(link).Host + new Uri(link).AbsolutePath.TrimEnd('/');
                var sz = TextRenderer.MeasureText(shown, Theme.Small);
                _linkBox = new Rectangle(x, (int)(30 * k), Math.Min(sz.Width, textW), sz.Height);
                using var lf = new Font(Theme.Small, _hoverLink ? FontStyle.Underline : FontStyle.Regular);
                TextRenderer.DrawText(g, shown, lf, _linkBox, _hoverLink ? Theme.Accent : Theme.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            }
            else _linkBox = Rectangle.Empty;
            if (r.Added && !string.IsNullOrWhiteSpace(r.AddedNote))
                TextRenderer.DrawText(g, r.AddedNote, Theme.Small, new Rectangle(x, (int)(48 * k), textW, (int)(18 * k)), Theme.Good, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            // The ADDED band, across the top right corner.
            if (r.Added)
            {
                var state = g.Save();
                using var clip = Theme.Rounded(box, 10);
                g.SetClip(clip);
                g.TranslateTransform(Width - 40 * k, 22 * k);
                g.RotateTransform(35f);
                var band = new RectangleF(-70 * k, -11 * k, 140 * k, 22 * k);
                using (var bb = new SolidBrush(Theme.Good)) g.FillRectangle(bb, band);
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var tb = new SolidBrush(Theme.Navy))
                    g.DrawString("ADDED", Theme.SmallBold, tb, band, sf);
                g.Restore(state);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var v = _voteBox.Contains(e.Location); var l = _linkBox.Contains(e.Location);
            if (v != _hoverVote || l != _hoverLink) { _hoverVote = v; _hoverLink = l; Invalidate(); }
            Cursor = v || l ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e) { _hoverVote = _hoverLink = false; Invalidate(); }

        protected override async void OnMouseClick(MouseEventArgs e)
        {
            if (_voteBox.Contains(e.Location)) await _vote(this);
            else if (_linkBox.Contains(e.Location) && Request.SafeUrl != null) _open(Request.SafeUrl);
        }
    }
}
