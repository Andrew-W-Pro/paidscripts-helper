// The Paidscripts look (same colors as site/public/styles.css), for Windows Forms.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Paidscripts.Helper
{
    public static class Theme
    {
        public static readonly Color Bg = Hex("#0a101c");
        public static readonly Color Bg2 = Hex("#0e1524");
        public static readonly Color Panel = Hex("#131b2c");
        public static readonly Color Panel2 = Hex("#1a2336");
        public static readonly Color Line = Hex("#26314a");
        public static readonly Color Text = Hex("#eef2fa");
        public static readonly Color Muted = Hex("#98a3bd");
        public static readonly Color Faint = Hex("#67728c");
        public static readonly Color Accent = Hex("#5b9bff");     // links, outlines, the selected bar
        public static readonly Color AccentBtn = Hex("#1f5ad8");  // filled buttons and chips (flat, no gradients)
        public static readonly Color AccentBtnHover = Hex("#2a68e8");
        public static readonly Color AccentInk = Hex("#ffffff");  // text on AccentBtn
        public static readonly Color Navy = Hex("#0c1424");       // dark text on light fills (like the ADDED band)
        public static readonly Color Good = Hex("#3ddc97");
        public static readonly Color Warn = Hex("#ffc857");
        public static readonly Color Bad = Hex("#ff6b6b");

        public static readonly Color Track = Hex("#131b2c");
        public static readonly Color Thumb = Hex("#33405e");
        public static readonly Color ThumbHover = Hex("#4a5a80");

        public static readonly Font Body = new("Segoe UI", 10f);
        public static readonly Font Small = new("Segoe UI", 9f);
        public static readonly Font Bold = new("Segoe UI Semibold", 10f);
        public static readonly Font SmallBold = new("Segoe UI Semibold", 9f);

        // Headings use Outfit, the site's heading font, carried inside the app.
        static readonly PrivateFontCollection _fonts = new();
        static readonly FontFamily Outfit = LoadFamily("Outfit-600.ttf");
        public static bool HasOutfit => Outfit != null;
        public static readonly Font H1 = Outfit != null ? new Font(Outfit, 20f, FontStyle.Regular) : new Font("Segoe UI Semibold", 17f);
        public static readonly Font H2 = Outfit != null ? new Font(Outfit, 14f, FontStyle.Regular) : new Font("Segoe UI Semibold", 12.5f);

        static FontFamily LoadFamily(string resource)
        {
            try
            {
                using var s = typeof(Theme).Assembly.GetManifestResourceStream(resource);
                if (s == null) return null;
                var bytes = new byte[s.Length];
                s.ReadExactly(bytes);
                var mem = Marshal.AllocCoTaskMem(bytes.Length); // kept for the life of the app
                Marshal.Copy(bytes, 0, mem, bytes.Length);
                _fonts.AddMemoryFont(mem, bytes.Length);
                return _fonts.Families.Length > 0 ? _fonts.Families[^1] : null;
            }
            catch { return null; }
        }

        /// <summary>A heading label. Drawn with GDI+ so the bundled Outfit font is used.</summary>
        public static Label Heading(string text, bool big = false) => new()
        {
            Text = text, AutoSize = true, Font = big ? H1 : H2, ForeColor = Text, BackColor = Color.Transparent,
            UseCompatibleTextRendering = HasOutfit, MaximumSize = new Size(760, 0), Margin = new Padding(0, 2, 0, big ? 8 : 6),
        };

        /// <summary>The real color behind a control: the first parent that is not see-through.
        /// (Painting the corners with a see-through color is what made them black.)</summary>
        public static Color BackOf(Control c)
        {
            for (var p = c; p != null; p = p.Parent)
                if (p.BackColor.A == 255) return p.BackColor;
            return Bg;
        }

        static Color Hex(string h) => ColorTranslator.FromHtml(h);

        public static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Dark title bar and dark scrollbars (Windows 10 1809 and newer; quietly ignored elsewhere).
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

        public static void DarkTitleBar(Form f)
        {
            try { var on = 1; if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(f.Handle, 19, ref on, 4); } catch { }
        }

        public static void DarkScrollbars(Control c)
        {
            c.HandleCreated += (_, _) => { try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { } };
        }

        public static TextBox Input(int width) => new()
        {
            Width = width, BackColor = Panel2, ForeColor = Text, BorderStyle = BorderStyle.FixedSingle, Font = Body,
            Margin = new Padding(0, 2, 10, 2),
        };

        public static Label Label(string text, Font font = null, Color? color = null, int maxWidth = 620) => new()
        {
            Text = text, AutoSize = true, Font = font ?? Body, ForeColor = color ?? Muted, BackColor = Color.Transparent,
            MaximumSize = new Size(maxWidth, 0), Margin = new Padding(0, 3, 0, 9),
        };
    }

    /// <summary>A rounded button: the site's flat blue for the main action, or a quiet panel one.</summary>
    public sealed class PsButton : Button
    {
        public bool Primary { get; set; }
        bool _hover, _down;

        public bool Small { get; }

        public PsButton(string text, bool primary = false, bool small = false)
        {
            Text = text;
            Primary = primary;
            Small = small;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.Transparent;
            Font = small ? Theme.SmallBold : Theme.Bold;
            Cursor = Cursors.Hand;
            AutoSize = false;
            Height = small ? 30 : 36;
            Margin = new Padding(0, 4, 10, 4);
            Width = TextRenderer.MeasureText(text, Font).Width + (small ? 24 : 34);
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Width = TextRenderer.MeasureText(Text, Font).Width + (Small ? 24 : 34);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.BackOf(Parent));
            var r = new RectangleF(0.5f, _down ? 1.5f : 0.5f, Width - 1.5f, Height - 2f);
            using var path = Theme.Rounded(r, Small ? 8 : 10);
            Color fore;
            if (!Enabled)
            {
                using var b = new SolidBrush(Theme.Panel);
                g.FillPath(b, path);
                using var pen = new Pen(Theme.Line);
                g.DrawPath(pen, path);
                fore = Theme.Faint;
            }
            else if (Primary)
            {
                using var b = new SolidBrush(_hover ? Theme.AccentBtnHover : Theme.AccentBtn);
                g.FillPath(b, path);
                fore = Theme.AccentInk;
            }
            else
            {
                using var b = new SolidBrush(_hover ? Theme.Panel2 : Theme.Panel);
                g.FillPath(b, path);
                using var pen = new Pen(Theme.Line);
                g.DrawPath(pen, path);
                fore = Theme.Text;
            }
            TextRenderer.DrawText(g, Text, Font, Rectangle.Round(r), fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    /// <summary>A rounded panel with a thin border, like the site's cards.</summary>
    public sealed class Card : FlowLayoutPanel
    {
        public Card()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            FlowDirection = FlowDirection.TopDown;
            WrapContents = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(20, 16, 20, 14);
            Margin = new Padding(0, 0, 0, 14);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.BackOf(Parent));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Theme.Rounded(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 14);
            using var b = new SolidBrush(Theme.Panel);
            g.FillPath(b, path);
            using var pen = new Pen(Theme.Line);
            g.DrawPath(pen, path);
        }
    }

    /// <summary>One item in the sidebar.</summary>
    public sealed class NavItem : Control
    {
        public bool Selected { get; set; }
        bool _hover;

        public NavItem(string text)
        {
            Text = text;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Height = 42;
            Dock = DockStyle.Top;
            Cursor = Cursors.Hand;
            Font = Theme.Bold;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.Bg2);
            var r = new RectangleF(10, 3, Width - 20, Height - 6);
            if (Selected || _hover)
            {
                using var path = Theme.Rounded(r, 9);
                using var b = new SolidBrush(Selected ? Theme.Panel2 : Theme.Panel);
                g.FillPath(b, path);
            }
            if (Selected)
            {
                using var bar = new SolidBrush(Theme.Accent);
                using var bp = Theme.Rounded(new RectangleF(10, 11, 4, Height - 22), 2);
                g.FillPath(bar, bp);
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(26, 0, Width - 30, Height), Selected ? Theme.Text : Theme.Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine);
        }
    }

    /// <summary>A rounded choice chip, like the site's filter chips. Used to switch folders.</summary>
    public sealed class Pill : Control
    {
        bool _selected, _hover;
        public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }
        public bool Dim { get; set; }

        public Pill(string text)
        {
            Text = text;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Font = Theme.SmallBold;
            Cursor = Cursors.Hand;
            Height = 32;
            Margin = new Padding(0, 2, 8, 6);
            Width = Math.Min(260, TextRenderer.MeasureText(text, Font).Width + 30);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.BackOf(Parent));
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using var path = Theme.Rounded(r, (Height - 1.5f) / 2);
            Color fore;
            if (_selected)
            {
                using var b = new SolidBrush(Theme.AccentBtn);
                g.FillPath(b, path);
                fore = Theme.AccentInk;
            }
            else
            {
                using var b = new SolidBrush(_hover ? Theme.Panel2 : Theme.Panel);
                g.FillPath(b, path);
                using var pen = new Pen(Theme.Line);
                g.DrawPath(pen, path);
                fore = Dim ? Theme.Faint : Theme.Text;
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(12, 0, Width - 24, Height), fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>A slim dark scrollbar: a dark gray track with a lighter gray bar you can drag.</summary>
    public sealed class DarkScrollBar : Control
    {
        public int Maximum { get; set; }   // how far the content can move
        public int Value { get; set; }
        public int Page { get; set; }      // how much is visible
        public event Action<int> Scrolled;
        bool _hover, _drag;
        int _dragFrom, _dragValue;

        public DarkScrollBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Width = 14;
            BackColor = Theme.Bg;
        }

        Rectangle ThumbRect()
        {
            var track = Height - 8;
            var total = Math.Max(1, Maximum + Page);
            var h = Math.Max(36, (int)((long)track * Page / total));
            var y = Maximum <= 0 ? 0 : (int)((long)(track - h) * Value / Maximum);
            return new Rectangle(3, 4 + y, Width - 6, h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Theme.BackOf(this));
            using (var tp = Theme.Rounded(new RectangleF(3, 4, Width - 6, Height - 8), (Width - 6) / 2f))
            using (var tb = new SolidBrush(Theme.Track))
                g.FillPath(tb, tp);
            var t = ThumbRect();
            using var path = Theme.Rounded(t, (Width - 6) / 2f);
            using var b = new SolidBrush(_hover || _drag ? Theme.ThumbHover : Theme.Thumb);
            g.FillPath(b, path);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            var t = ThumbRect();
            if (t.Contains(e.Location)) { _drag = true; _dragFrom = e.Y; _dragValue = Value; Capture = true; }
            else Scrolled?.Invoke(Value + (e.Y < t.Top ? -Page : Page)); // click on the track: one page
            Invalidate();
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_drag)
            {
                var t = ThumbRect();
                var room = Math.Max(1, Height - 8 - t.Height);
                Scrolled?.Invoke(_dragValue + (int)((long)(e.Y - _dragFrom) * Maximum / room));
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e) { _drag = false; Capture = false; Invalidate(); base.OnMouseUp(e); }
    }

    /// <summary>A page that scrolls with the dark scrollbar instead of the Windows one.</summary>
    public sealed class ScrollHost : Panel
    {
        public Control Content { get; }
        public Control Corner { get; set; }   // stays at the top right of the page (like the Sync button)
        readonly DarkScrollBar _bar = new();
        int _offset;
        const int Left0 = 30, Top0 = 24, Bottom0 = 24;

        public ScrollHost(Control content)
        {
            Content = content;
            Dock = DockStyle.Fill;
            BackColor = Theme.Bg;
            DoubleBuffered = true;
            Controls.Add(content);
            Controls.Add(_bar);
            _bar.Scrolled += ScrollTo;
            content.SizeChanged += (_, _) => Arrange();
        }

        public void AddCorner(Control c) { Corner = c; Controls.Add(c); c.BringToFront(); Arrange(); }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Arrange(); }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); Arrange(); }

        public void ScrollBy(int delta) => ScrollTo(_offset + delta);

        public void ScrollTo(int value)
        {
            var max = Math.Max(0, Content.Height + Top0 + Bottom0 - Height);
            var v = Math.Clamp(value, 0, max);
            if (v == _offset && _bar.Maximum == max) return;
            _offset = v;
            Arrange();
        }

        void Arrange()
        {
            var max = Math.Max(0, Content.Height + Top0 + Bottom0 - Height);
            _offset = Math.Clamp(_offset, 0, max);
            SuspendLayout();
            Content.Location = new Point(Left0, Top0 - _offset);
            _bar.Bounds = new Rectangle(Width - _bar.Width - 4, 4, _bar.Width, Math.Max(0, Height - 8));
            _bar.Maximum = max;
            _bar.Value = _offset;
            _bar.Page = Height;
            _bar.Visible = max > 0;
            _bar.BringToFront();
            if (Corner != null)
                Corner.Location = new Point(Math.Max(Left0, Width - Corner.Width - 34), Top0 + 2 - _offset);
            ResumeLayout(false);
            _bar.Invalidate();
        }
    }

    /// <summary>Sends the mouse wheel to the page under the mouse, so pages scroll without being clicked first.</summary>
    public sealed class WheelToPage : IMessageFilter
    {
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != 0x020A) return false; // WM_MOUSEWHEEL
            var under = Control.FromChildHandle(WindowFromPoint(Cursor.Position));
            if (under is ComboBox cb && cb.DroppedDown) return false;
            if (under is NumericUpDown || under?.Parent is NumericUpDown) return false;
            for (var c = under; c != null; c = c.Parent)
                if (c is ScrollHost host)
                {
                    var delta = (short)((long)m.WParam >> 16);
                    host.ScrollBy(-delta * 60 / 120);
                    return true;
                }
            return false;
        }
    }
}
