using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace VRPerformanceLogger
{
    /// <summary>
    /// The window's colours and fonts, in NewLink's style: dark (NewLink's night theme) or light, following Windows'
    /// "app mode". Everything is drawn with GDI on solid colours: no browser engine, a few MB of memory.
    /// </summary>
    internal sealed class Theme
    {
        public bool Dark;
        public Color Bg, Side, Card, CardHover, Border, Text, Text2, Text3, Accent, Accent2, Good, Warn, Bad;
        public Font Body, Small, Title, Value, Brand, BodyBold, Icon8, Icon10, Icon11;
        public string IconFont;

        public static Theme Load()
        {
            bool dark = true;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k != null ? k.GetValue("AppsUseLightTheme") : null;
                    if (v is int && (int)v == 1) dark = false;
                }
            }
            catch { }
            var t = new Theme { Dark = dark };
            if (dark)
            {
                t.Bg = Hex(0x0f1124); t.Side = Hex(0x0b0d1d); t.Card = Hex(0x1a1c33); t.CardHover = Hex(0x24274a); t.Border = Hex(0x2a2d4a);
                t.Text = Hex(0xf4f5ff); t.Text2 = Hex(0xa9abc0); t.Text3 = Hex(0x75778f);
                t.Accent = Hex(0x7c95ff); t.Accent2 = Hex(0xb28cff); t.Good = Hex(0x3ddc97); t.Warn = Hex(0xffd166); t.Bad = Hex(0xff8f8e);
            }
            else
            {
                t.Bg = Hex(0xf3f4fb); t.Side = Hex(0xe8eaf7); t.Card = Hex(0xffffff); t.CardHover = Hex(0xeef0fb); t.Border = Hex(0xdcdff0);
                t.Text = Hex(0x191b2e); t.Text2 = Hex(0x55576b); t.Text3 = Hex(0x85879b);
                t.Accent = Hex(0x5b7cfa); t.Accent2 = Hex(0x9a6cf0); t.Good = Hex(0x1a9e63); t.Warn = Hex(0x9a6200); t.Bad = Hex(0xc63b3b);
            }
            string text = Family("Segoe UI Variable Text", "Segoe UI"), display = Family("Segoe UI Variable Display", "Segoe UI");
            t.Body = new Font(text, 9.75f);
            t.Small = new Font(text, 8.5f);
            t.Title = new Font(display, 14f, FontStyle.Bold);
            t.Value = new Font(display, 15f, FontStyle.Bold);
            t.Brand = new Font(display, 10.5f, FontStyle.Bold);
            t.IconFont = Family("Segoe Fluent Icons", "Segoe MDL2 Assets");
            t.BodyBold = new Font(t.Body, FontStyle.Bold);
            t.Icon8 = new Font(t.IconFont, 8f);
            t.Icon10 = new Font(t.IconFont, 10.5f);
            t.Icon11 = new Font(t.IconFont, 11f);
            return t;
        }

        public void DisposeFonts()
        {
            foreach (var f in new[] { Body, Small, Title, Value, Brand, BodyBold, Icon8, Icon10, Icon11 }) f.Dispose();
        }

        static Color Hex(int rgb) { return Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        /// <summary>The first font family installed (Windows 11's Segoe UI Variable, else Windows 10's Segoe UI).</summary>
        static string Family(string want, string fallback)
        {
            try { using (var f = new FontFamily(want)) return f.Name; }
            catch (ArgumentException) { return fallback; }
        }

        public static Color Mix(Color a, Color b, double t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Round(r, radius)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        public static void DrawRound(Graphics g, Color c, RectangleF r, float radius)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Round(r, radius)) using (var pen = new Pen(c)) g.DrawPath(pen, p);
        }

        public static void DrawText(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags flags)
        {
            TextRenderer.DrawText(g, s, f, r, c, flags | TextFormatFlags.NoPrefix);
        }

        /// <summary>Dark title bar, and on Windows 11 a title bar in the window's own colour.</summary>
        public void StyleTitleBar(IntPtr hwnd)
        {
            try
            {
                int on = Dark ? 1 : 0;
                if (DwmSetWindowAttribute(hwnd, 20, ref on, 4) != 0) DwmSetWindowAttribute(hwnd, 19, ref on, 4);
                int caption = ColorTranslator.ToWin32(Side), text = ColorTranslator.ToWin32(Text), border = ColorTranslator.ToWin32(Border);
                DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
                DwmSetWindowAttribute(hwnd, 36, ref text, 4);
                DwmSetWindowAttribute(hwnd, 34, ref border, 4);
            }
            catch { }
        }

        /// <summary>Windows' own dark style for a native control (scroll bars, combo boxes).</summary>
        public void StyleNative(Control c, string darkClass)
        {
            if (!Dark) return;
            try { SetWindowTheme(c.Handle, darkClass, null); } catch { }
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        static extern int SetWindowTheme(IntPtr hwnd, string appName, string idList);
    }

    /// <summary>Base of the drawn controls: double-buffered, repainted on resize, with the window's theme.</summary>
    internal abstract class Drawn : Control
    {
        protected readonly Theme T;
        protected bool Hover, Down;

        protected Drawn(Theme t)
        {
            T = t;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected float S { get { return DeviceDpi / 96f; } }
        protected int D(float px) { return (int)Math.Round(px * S); }

        protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { Hover = false; Down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { Down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        /// <summary>Space and Enter act like a click on focusable controls.</summary>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (TabStop && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)) { OnClick(EventArgs.Empty); e.Handled = true; }
            base.OnKeyDown(e);
        }

        protected void FocusRing(Graphics g, Rectangle r, float radius)
        {
            if (!Focused || !ShowFocusCues) return;
            var rr = new RectangleF(r.X + 1, r.Y + 1, r.Width - 3, r.Height - 3);
            using (var p = Theme.Round(rr, radius)) using (var pen = new Pen(T.Accent, 2 * S)) { g.SmoothingMode = SmoothingMode.AntiAlias; g.DrawPath(pen, p); }
        }
    }

    /// <summary>A rounded button: "primary" in the accent gradient, else a quiet card-coloured one. Glyph: an icon font code.</summary>
    internal sealed class FlatButton : Drawn
    {
        public bool Primary;
        public string Glyph;
        /// <summary>The colour behind the button (its rounded corners show it).</summary>
        public Color Surface;

        public FlatButton(Theme t) : base(t) { TabStop = true; Cursor = Cursors.Hand; Surface = t.Bg; }

        public Size Measure()
        {
            var sz = TextRenderer.MeasureText(Text, T.Body);
            return new Size(sz.Width + D(Glyph != null ? 50 : 30), D(34));
        }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); AccessibleName = Text; base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Surface);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            float rad = D(9);
            if (Primary)
            {
                Color a = T.Accent, b = T.Accent2;
                if (Hover) { a = Theme.Mix(a, Color.White, 0.12); b = Theme.Mix(b, Color.White, 0.12); }
                if (Down) { a = Theme.Mix(a, Color.Black, 0.12); b = Theme.Mix(b, Color.Black, 0.12); }
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var p = Theme.Round(r, rad)) using (var br = new LinearGradientBrush(new RectangleF(0, 0, Width, Height), a, b, 20f)) g.FillPath(br, p);
            }
            else
            {
                Theme.FillRound(g, Down ? T.Border : Hover ? T.CardHover : T.Card, r, rad);
                Theme.DrawRound(g, T.Border, r, rad);
            }
            Color fg = Primary ? Color.White : T.Text;
            int x = D(14);
            if (Glyph != null)
            {
                Theme.DrawText(g, Glyph, T.Icon10, fg, new Rectangle(x, 0, D(20), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
                x += D(24);
            }
            Theme.DrawText(g, Text, T.Body, fg, new Rectangle(x, 0, Width - x - D(10), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            FocusRing(g, ClientRectangle, rad);
        }
    }

    /// <summary>An entry of the side bar: icon and label, highlighted when selected.</summary>
    internal sealed class NavItem : Drawn
    {
        public string Glyph;
        bool selected;
        public bool Selected { get { return selected; } set { selected = value; Invalidate(); } }

        public NavItem(Theme t) : base(t) { TabStop = true; Cursor = Cursors.Hand; }

        protected override void OnTextChanged(EventArgs e) { Invalidate(); AccessibleName = Text; base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(T.Side);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            if (selected) Theme.FillRound(g, Theme.Mix(T.Side, T.Accent, T.Dark ? 0.2 : 0.14), r, D(9));
            else if (Hover) Theme.FillRound(g, T.CardHover, r, D(9));
            if (selected)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var b = new SolidBrush(T.Accent)) g.FillRectangle(b, 0, D(9), D(3), Height - D(18));
            }
            Color fg = selected ? (T.Dark ? Color.FromArgb(0xc9, 0xd3, 0xff) : T.Accent) : T.Text2;
            Theme.DrawText(g, Glyph ?? "", T.Icon11, fg, new Rectangle(D(10), 0, D(22), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            Theme.DrawText(g, Text, T.Body, fg, new Rectangle(D(40), 0, Width - D(44), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            FocusRing(g, ClientRectangle, D(9));
        }
    }

    /// <summary>One live value: name, number and unit.</summary>
    internal sealed class Tile : Drawn
    {
        public string Title = "", Unit = "", Format = "0.0";
        double value = double.NaN;

        public Tile(Theme t) : base(t) { TabStop = false; }

        /// <summary>Repaints only when the shown text changes.</summary>
        public void Push(double v)
        {
            if (Shown(v) == Shown(value)) { value = v; return; }
            value = v;
            Invalidate();
        }

        public void Clear() { Push(double.NaN); }

        string Shown(double v) { return double.IsNaN(v) ? "–" : v.ToString(Format); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(T.Bg);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            Theme.FillRound(g, T.Card, r, D(12));
            Theme.DrawRound(g, T.Border, r, D(12));
            int pad = D(12);
            Theme.DrawText(g, Title, T.Small, T.Text2, new Rectangle(pad, D(9), Width - 2 * pad, D(18)), TextFormatFlags.EndEllipsis);
            string v = Shown(value);
            var vs = TextRenderer.MeasureText(g, v, T.Value, Size.Empty, TextFormatFlags.NoPadding);
            Theme.DrawText(g, v, T.Value, T.Text, new Rectangle(pad, D(28), Width, D(28)), TextFormatFlags.NoPadding);
            if (!double.IsNaN(value))
                Theme.DrawText(g, Unit, T.Small, T.Text3, new Rectangle(pad + vs.Width + D(3), D(36), Width, D(18)), TextFormatFlags.NoPadding);
        }
    }

    /// <summary>The recording state: a coloured dot, a title line and a detail line, with room on the right for a button.</summary>
    internal sealed class StatusCard : Drawn
    {
        public string Title = "", Detail = "";
        public Color Dot;
        public int RightReserve;

        public StatusCard(Theme t) : base(t) { TabStop = false; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(T.Bg);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            Theme.FillRound(g, T.Card, r, D(14));
            Theme.DrawRound(g, T.Border, r, D(14));
            int d = D(12);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var halo = new SolidBrush(Color.FromArgb(60, Dot))) g.FillEllipse(halo, D(16) - D(4), Height / 2 - d / 2 - D(4), d + D(8), d + D(8));
            using (var b = new SolidBrush(Dot)) g.FillEllipse(b, D(16), Height / 2 - d / 2, d, d);
            int x = D(42), w = Width - x - RightReserve - D(12);
            Theme.DrawText(g, Title, T.Title, T.Text, new Rectangle(x, D(12), w, D(28)), TextFormatFlags.EndEllipsis);
            Theme.DrawText(g, Detail, T.Small, T.Text2, new Rectangle(x, D(42), w, D(20)), TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>The last freeze alert: a tinted band with its cause.</summary>
    internal sealed class Banner : Drawn
    {
        public string Head = "", Body = "";

        public Banner(Theme t) : base(t) { TabStop = false; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(T.Bg);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            Theme.FillRound(g, Theme.Mix(T.Bg, T.Warn, T.Dark ? 0.1 : 0.12), r, D(11));
            Theme.DrawRound(g, Theme.Mix(T.Bg, T.Warn, 0.45), r, D(11));
            Theme.DrawText(g, "\uE7BA", T.Icon11, T.Warn, new Rectangle(D(10), 0, D(24), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            var hs = TextRenderer.MeasureText(g, Head, T.Small, Size.Empty, TextFormatFlags.NoPadding);
            int x = D(40);
            Theme.DrawText(g, Head, T.Small, T.Warn, new Rectangle(x, 0, hs.Width + D(4), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            Theme.DrawText(g, Body, T.Small, T.Text, new Rectangle(x + hs.Width + D(8), 0, Width - x - hs.Width - D(18), Height),
                       TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    /// <summary>An on/off switch (the setting's text is a label next to it).</summary>
    internal sealed class ToggleSwitch : Drawn
    {
        bool on;
        public event EventHandler CheckedChanged;
        public bool Checked { get { return on; } set { if (on == value) return; on = value; Invalidate(); if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty); } }

        public ToggleSwitch(Theme t) : base(t)
        {
            TabStop = true; Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.CheckButton;
            SetStyle(ControlStyles.StandardDoubleClick, false);   // two quick clicks are two clicks
        }

        protected override AccessibleObject CreateAccessibilityInstance() { return new SwitchAccess(this); }

        /// <summary>Tells screen readers whether the switch is on.</summary>
        sealed class SwitchAccess : ControlAccessibleObject
        {
            readonly ToggleSwitch owner;
            public SwitchAccess(ToggleSwitch o) : base(o) { owner = o; }
            public override AccessibleStates State { get { return base.State | (owner.Checked ? AccessibleStates.Checked : AccessibleStates.None); } }
        }

        protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(T.Card);
            var r = new RectangleF(D(2), D(2), D(40), D(22));
            Theme.FillRound(g, on ? T.Accent : T.Border, r, D(11));
            float k = D(16);
            float x = on ? r.Right - k - D(3) : r.X + D(3);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(on ? Color.White : T.Text2)) g.FillEllipse(b, x, r.Y + D(3), k, k);
            FocusRing(g, new Rectangle(0, 0, D(45), D(27)), D(13));
        }
    }

    /// <summary>A number with − and + buttons (keyboard: arrows).</summary>
    internal sealed class Stepper : Drawn
    {
        int value = 1;
        public int Minimum = 1, Maximum = 30;
        public event EventHandler ValueChanged;
        public int Value { get { return value; } set { int v = Math.Max(Minimum, Math.Min(Maximum, value)); if (v == this.value) return; this.value = v; AccessibleDescription = v.ToString(); Invalidate(); if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); } }

        public Stepper(Theme t) : base(t)
        {
            TabStop = true; Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.SpinButton; AccessibleDescription = "1";
            SetStyle(ControlStyles.StandardDoubleClick, false);   // clicking + five times quickly adds 5
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (e.X < Width / 3) Value = value - 1;
            else if (e.X > Width * 2 / 3) Value = value + 1;
            base.OnMouseClick(e);
        }

        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Right) Value = value + 1;
            if (e.KeyCode == Keys.Down || e.KeyCode == Keys.Left) Value = value - 1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(T.Card);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            Theme.FillRound(g, T.Bg, r, D(9));
            Theme.DrawRound(g, T.Border, r, D(9));
            int third = Width / 3;
            var c = TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;
            Theme.DrawText(g, "−", T.Title, value > Minimum ? T.Text2 : T.Text3, new Rectangle(0, 0, third, Height), c);
            Theme.DrawText(g, value.ToString(), T.Body, T.Text, new Rectangle(third, 0, third, Height), c);
            Theme.DrawText(g, "+", T.Title, value < Maximum ? T.Text2 : T.Text3, new Rectangle(2 * third, 0, third, Height), c);
            FocusRing(g, ClientRectangle, D(9));
        }
    }
}

namespace VRPerformanceLogger
{
    /// <summary>A drop-down choice: shows the selected item; a click (or Space, Enter, Alt+Down) opens a themed menu,
    /// the arrow keys change the choice directly.</summary>
    internal sealed class Choice : Drawn
    {
        public readonly System.Collections.Generic.List<string> Items = new System.Collections.Generic.List<string>();
        int index = -1;
        public event EventHandler SelectedIndexChanged;
        public int SelectedIndex
        {
            get { return index; }
            set { int v = Items.Count == 0 ? -1 : Math.Max(0, Math.Min(Items.Count - 1, value)); if (v == index) return; index = v; Invalidate(); if (SelectedIndexChanged != null) SelectedIndexChanged(this, EventArgs.Empty); }
        }

        public Choice(Theme t) : base(t) { TabStop = true; Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.ComboBox; }

        protected override bool IsInputKey(Keys k) { return k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down && e.Alt) { OpenMenu(); return; }
            if (e.KeyCode == Keys.Up) { SelectedIndex = index - 1; return; }
            if (e.KeyCode == Keys.Down) { SelectedIndex = index + 1; return; }
            base.OnKeyDown(e);
        }

        protected override void OnClick(EventArgs e) { OpenMenu(); base.OnClick(e); }

        void OpenMenu()
        {
            var menu = new ContextMenuStrip { ShowImageMargin = false, Renderer = new ToolStripProfessionalRenderer(new MenuColors(T)), Font = T.Body };
            menu.BackColor = T.Card;
            for (int i = 0; i < Items.Count; i++)
            {
                int k = i;
                var it = new ToolStripMenuItem(Items[i]) { ForeColor = T.Text, Checked = i == index, Padding = new Padding(D(4), D(4), D(4), D(4)) };
                if (i == index) it.Font = T.BodyBold;
                it.Click += (o, a) => SelectedIndex = k;
                menu.Items.Add(it);
            }
            menu.MinimumSize = new Size(Width, 0);
            menu.Closed += (o, a) => BeginInvoke(new Action(menu.Dispose));
            menu.Show(this, new Point(0, Height + D(2)));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : T.Card);
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            Theme.FillRound(g, Hover ? T.CardHover : T.Bg, r, D(9));
            Theme.DrawRound(g, T.Border, r, D(9));
            string s = index >= 0 && index < Items.Count ? Items[index] : "";
            AccessibleDescription = s;   // the name is the label next to it
            Theme.DrawText(g, s, T.Body, T.Text, new Rectangle(D(12), 0, Width - D(40), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            Theme.DrawText(g, "\uE70D", T.Icon8, T.Text2, new Rectangle(Width - D(30), 0, D(20), Height), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            FocusRing(g, ClientRectangle, D(9));
        }

        sealed class MenuColors : ProfessionalColorTable
        {
            readonly Theme t;
            public MenuColors(Theme t) { this.t = t; UseSystemColors = false; }
            public override Color ToolStripDropDownBackground { get { return t.Card; } }
            public override Color MenuBorder { get { return t.Border; } }
            public override Color MenuItemBorder { get { return t.CardHover; } }
            public override Color MenuItemSelected { get { return t.CardHover; } }
            public override Color ImageMarginGradientBegin { get { return t.Card; } }
            public override Color ImageMarginGradientMiddle { get { return t.Card; } }
            public override Color ImageMarginGradientEnd { get { return t.Card; } }
            public override Color CheckBackground { get { return t.Card; } }
            public override Color CheckSelectedBackground { get { return t.CardHover; } }
            public override Color CheckPressedBackground { get { return t.CardHover; } }
        }
    }
}
