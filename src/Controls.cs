// MultiHeadphone - Classic Windows desktop utility controls (clean, crisp, no flashy gradients).
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MultiHeadphone
{
    internal static class Theme
    {
        public static bool IsDark { get; private set; }

        public static Color Bg;
        public static Color Card;
        public static Color CardBorder;
        public static Color InputBg;
        public static Color InputHover;
        public static Color WindowBg;
        public static Color Text;
        public static Color Muted;
        public static Color Accent;
        public static Color AccentHover;
        public static Color AccentText;
        public static Color StopBg;
        public static Color StopHover;
        public static Color TestActiveBg;
        public static Color Good;
        public static Color Warn;
        public static Color WarnBg;
        public static Color TrackBg;
        public static Color ThumbBg;
        public static Color ThumbBorder;
        public static Color DisabledBg;
        public static Color DisabledText;

        public static readonly Color[] BadgeColors =
        {
            Color.FromArgb(58, 92, 138),   // A - steel blue
            Color.FromArgb(98, 76, 128),   // B - muted plum
            Color.FromArgb(46, 114, 102),  // C - classic teal
            Color.FromArgb(138, 94, 48)    // D - ochre
        };

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        static Theme()
        {
            SyncWithWindows();
        }

        public static bool DetectWindowsDarkMode()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("AppsUseLightTheme");
                        if (v is int) return ((int)v) == 0;
                    }
                }
            }
            catch { }
            return false;
        }

        public static void SyncWithWindows()
        {
            IsDark = DetectWindowsDarkMode();
            if (IsDark)
            {
                // Classic Windows Dark palette (clean flat grays, crisp borders, no flashy gradients)
                Bg = Color.FromArgb(32, 32, 32);
                Card = Color.FromArgb(43, 43, 43);
                CardBorder = Color.FromArgb(72, 72, 72);
                InputBg = Color.FromArgb(56, 56, 56);
                InputHover = Color.FromArgb(70, 70, 70);
                WindowBg = Color.FromArgb(48, 48, 48);
                Text = Color.FromArgb(236, 236, 236);
                Muted = Color.FromArgb(165, 165, 165);
                Accent = Color.FromArgb(0, 120, 212);
                AccentHover = Color.FromArgb(26, 138, 224);
                AccentText = Color.White;
                StopBg = Color.FromArgb(184, 48, 48);
                StopHover = Color.FromArgb(206, 62, 62);
                TestActiveBg = Color.FromArgb(30, 136, 60);
                Good = Color.FromArgb(76, 200, 104);
                Warn = Color.FromArgb(238, 178, 60);
                WarnBg = Color.FromArgb(62, 50, 24);
                TrackBg = Color.FromArgb(74, 74, 74);
                ThumbBg = Color.FromArgb(215, 215, 215);
                ThumbBorder = Color.FromArgb(110, 110, 110);
                DisabledBg = Color.FromArgb(48, 48, 48);
                DisabledText = Color.FromArgb(115, 115, 115);
            }
            else
            {
                // Classic Windows Light palette
                Bg = Color.FromArgb(240, 240, 240);
                Card = Color.FromArgb(250, 250, 250);
                CardBorder = Color.FromArgb(186, 186, 186);
                InputBg = Color.FromArgb(232, 232, 232);
                InputHover = Color.FromArgb(220, 232, 245);
                WindowBg = Color.White;
                Text = Color.FromArgb(20, 20, 20);
                Muted = Color.FromArgb(90, 90, 90);
                Accent = Color.FromArgb(0, 98, 177);
                AccentHover = Color.FromArgb(0, 118, 212);
                AccentText = Color.White;
                StopBg = Color.FromArgb(184, 48, 48);
                StopHover = Color.FromArgb(206, 62, 62);
                TestActiveBg = Color.FromArgb(30, 126, 52);
                Good = Color.FromArgb(24, 128, 56);
                Warn = Color.FromArgb(165, 86, 0);
                WarnBg = Color.FromArgb(255, 244, 214);
                TrackBg = Color.FromArgb(204, 204, 204);
                ThumbBg = Color.FromArgb(245, 245, 245);
                ThumbBorder = Color.FromArgb(128, 128, 128);
                DisabledBg = Color.FromArgb(224, 224, 224);
                DisabledText = Color.FromArgb(135, 135, 135);
            }
        }

        public static void ApplyTitleBar(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int dark = IsDark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE (Win10 2004+ / Win11)
                DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int)); // fallback older Win10
            }
            catch { }
        }

        public static Font Font(float size, FontStyle style)
        {
            return new Font("Segoe UI", size, style, GraphicsUnit.Point);
        }

        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            if (radius <= 0.5f)
            {
                p.AddRectangle(r);
                return p;
            }
            float d = radius * 2f;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Smooth(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.Default;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        }
    }

    internal sealed class RoundedCard : Panel
    {
        public int Radius = 6;

        public RoundedCard()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Card;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            RectangleF r = new RectangleF(0.5f, 0.5f, Width - 2f, Height - 2f);
            using (GraphicsPath path = Theme.RoundRect(r, Radius))
            using (SolidBrush b = new SolidBrush(Theme.Card))
            using (Pen pen = new Pen(Theme.CardBorder, 1f))
            {
                g.FillPath(b, path);
                g.DrawPath(pen, path);
            }
        }
    }

    internal sealed class ActionButton : Control
    {
        public Color FillColor = Theme.InputBg;
        public Color HoverColor = Theme.InputHover;
        public Color TextColor = Theme.Text;
        public Color BorderColor = Theme.CardBorder;
        public int Radius = 2;
        public float FontSize = 9.5f;
        public FontStyle TextStyle = FontStyle.Regular;
        bool hover;
        bool down;

        public ActionButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Height = 36;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Theme.Smooth(g);
            g.Clear(Parent != null ? Parent.BackColor : Theme.Bg);
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color fill = !Enabled ? Theme.DisabledBg : (hover ? HoverColor : FillColor);
            Color border = (BorderColor != Color.Transparent) ? (hover && Enabled ? Theme.Accent : BorderColor) : fill;

            using (SolidBrush b = new SolidBrush(fill))
            using (Pen pen = new Pen(border, 1f))
            {
                g.FillRectangle(b, r);
                g.DrawRectangle(pen, r);
            }
            if (down && Enabled)
            {
                r.Offset(1, 1);
            }
            using (Font f = Theme.Font(FontSize, TextStyle))
            {
                TextRenderer.DrawText(g, Text, f, r, Enabled ? TextColor : Theme.DisabledText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }
    }

    internal sealed class DarkSlider : Control
    {
        int min = 0;
        int max = 100;
        int val = 100;
        bool dragging;
        bool hover;

        public event EventHandler ValueChanged;

        public int Minimum { get { return min; } set { min = value; if (val < min) val = min; Invalidate(); } }
        public int Maximum { get { return max; } set { max = value; if (val > max) val = max; Invalidate(); } }
        public int Value
        {
            get { return val; }
            set
            {
                int clamped = Math.Max(min, Math.Min(max, value));
                if (clamped != val)
                {
                    val = clamped;
                    Invalidate();
                    if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
                }
            }
        }

        public DarkSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Height = 22;
            BackColor = Theme.Card;
        }

        void UpdateFromX(int x)
        {
            int pad = 7;
            int trackW = Math.Max(1, Width - pad * 2);
            double frac = (double)(x - pad) / trackW;
            if (frac < 0) frac = 0;
            if (frac > 1) frac = 1;
            Value = min + (int)Math.Round(frac * (max - min));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                Capture = true;
                Focus();
                UpdateFromX(e.X);
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) UpdateFromX(e.X);
            base.OnMouseMove(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (dragging)
            {
                dragging = false;
                Capture = false;
                Invalidate();
            }
            base.OnMouseUp(e);
        }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int step = Math.Max(1, (max - min) / 50);
            Value = val + (e.Delta > 0 ? step : -step);
            base.OnMouseWheel(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);

            int pad = 7;
            int trackW = Math.Max(1, Width - pad * 2);
            int cy = Height / 2;
            float frac = max > min ? (float)(val - min) / (max - min) : 0f;
            int thumbX = pad + (int)Math.Round(trackW * frac);

            // Classic sunken groove track
            using (SolidBrush bb = new SolidBrush(Theme.TrackBg))
            using (Pen border = new Pen(Theme.CardBorder))
            {
                g.FillRectangle(bb, pad, cy - 2, trackW, 4);
                g.DrawRectangle(border, pad, cy - 2, trackW, 4);
            }
            if (thumbX > pad + 1)
            {
                using (SolidBrush fb = new SolidBrush(Theme.Accent))
                    g.FillRectangle(fb, pad + 1, cy - 1, thumbX - pad - 1, 3);
            }

            // Classic rectangular Windows slider thumb
            Rectangle thumb = new Rectangle(thumbX - 5, cy - 7, 10, 14);
            Color tf = dragging ? Theme.Accent : (hover ? Theme.InputHover : Theme.ThumbBg);
            Color tb = (dragging || hover) ? Theme.Accent : Theme.ThumbBorder;
            using (SolidBrush b = new SolidBrush(tf))
            using (Pen p = new Pen(tb))
            {
                g.FillRectangle(b, thumb);
                g.DrawRectangle(p, thumb);
            }
        }
    }

    /// <summary>Classic segmented 4-button bar: Stereo | Mono | L | R.</summary>
    internal sealed class ChannelPill : Control
    {
        static readonly string[] Labels = { "Stereo", "Mono", "L", "R" };
        static readonly ChannelMode[] Modes = { ChannelMode.Stereo, ChannelMode.Mono, ChannelMode.Left, ChannelMode.Right };
        int selected = 0;
        int hoverIdx = -1;

        public event EventHandler ModeChanged;

        public ChannelMode Mode
        {
            get { return Modes[selected]; }
            set
            {
                int idx = Array.IndexOf(Modes, value);
                if (idx < 0) idx = 0;
                if (idx != selected)
                {
                    selected = idx;
                    Invalidate();
                }
            }
        }

        public ChannelPill()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(164, 24);
            Cursor = Cursors.Hand;
            BackColor = Theme.Card;
        }

        int[] SegmentBounds()
        {
            int w = Width - 2;
            int s0 = (int)(w * 0.33f);
            int s1 = (int)(w * 0.31f);
            int s2 = (int)(w * 0.18f);
            return new int[] { 1, 1 + s0, 1 + s0 + s1, 1 + s0 + s1 + s2, Width - 1 };
        }

        int IndexAt(int x)
        {
            int[] b = SegmentBounds();
            for (int i = 0; i < 4; i++)
                if (x >= b[i] && x <= b[i + 1]) return i;
            return x < b[0] ? 0 : 3;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int idx = IndexAt(e.X);
            if (idx != hoverIdx) { hoverIdx = idx; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hoverIdx = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            int idx = IndexAt(e.X);
            if (idx != selected)
            {
                selected = idx;
                Invalidate();
                if (ModeChanged != null) ModeChanged(this, EventArgs.Empty);
            }
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Theme.Smooth(g);
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);

            int[] b = SegmentBounds();
            using (SolidBrush bg = new SolidBrush(Theme.InputBg))
            using (Pen border = new Pen(Theme.CardBorder))
            {
                g.FillRectangle(bg, 0, 0, Width - 1, Height - 1);
                for (int i = 0; i < 4; i++)
                {
                    Rectangle seg = new Rectangle(b[i], 1, b[i + 1] - b[i], Height - 2);
                    if (i == selected)
                    {
                        using (SolidBrush sb = new SolidBrush(Theme.Accent)) g.FillRectangle(sb, seg);
                    }
                    else if (i == hoverIdx)
                    {
                        using (SolidBrush hb = new SolidBrush(Theme.InputHover)) g.FillRectangle(hb, seg);
                    }
                    if (i > 0) g.DrawLine(border, b[i], 1, b[i], Height - 2);
                    Color tc = i == selected ? Color.White : Theme.Text;
                    using (Font f = Theme.Font(8f, i == selected ? FontStyle.Bold : FontStyle.Regular))
                    {
                        TextRenderer.DrawText(g, Labels[i], f, seg, tc,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    }
                }
                g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            }
        }
    }

    internal sealed class BadgeLabel : Control
    {
        public Color BadgeColor = Theme.BadgeColors[0];

        public BadgeLabel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Size = new Size(22, 22);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Theme.Smooth(g);
            g.Clear(Parent != null ? Parent.BackColor : Theme.Card);
            using (SolidBrush b = new SolidBrush(BadgeColor))
                g.FillRectangle(b, 0, 0, Width - 1, Height - 1);
            using (Font f = Theme.Font(8.5f, FontStyle.Bold))
                TextRenderer.DrawText(g, Text, f, ClientRectangle, Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}
