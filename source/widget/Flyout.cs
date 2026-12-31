// The panels above the widget: the usage card and the menu.
//
// Blur comes from Windows' own compositor. Panels are painted only when something in them changes, and frames run only during a transition of about a quarter of a second, so a panel at rest costs next to nothing.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsageTaskbar
{
    enum PanelStyle { Solid, Frosted }

    static class Theme
    {
        const string Personalize = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        static PanelStyle picked;
        static Color? solid; // null: the plain grey that goes with the Windows theme

        public static event Action<bool> Changed; // true: fade to the new look

        // Windows 10 rounds no corners and draws no frame or shadow of its own around the panels. Environment.OSVersion does
        // not tell the two apart.
        public static readonly bool IsWindows10 = BuildNumber() < 22000;

        static int BuildNumber()
        {
            int build;
            object value = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", null);
            return int.TryParse(value as string, out build) ? build : int.MaxValue;
        }

        static Theme()
        {
            if (!Enum.TryParse(Store.Read(Store.StyleFile), out picked) || !Enum.IsDefined(typeof(PanelStyle), picked)) picked = IsWindows10 ? PanelStyle.Solid : PanelStyle.Frosted;
            int rgb;
            string saved = Store.Read(Store.ColorFile) ?? "";
            if (int.TryParse(saved.TrimStart('#'), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb)) solid = Color.FromArgb(255, Color.FromArgb(rgb));
        }

        public static bool IsLight { get { return Flag("SystemUsesLightTheme", 0); } }
        // Frosted was picked, but Windows is set to do without transparency and then blurs nothing.
        public static bool IsBlurBlocked { get { return picked == PanelStyle.Frosted && !SystemInformation.HighContrast && !Flag("EnableTransparency", 1); } }

        public static bool HasBlur { get { return picked == PanelStyle.Frosted && !SystemInformation.HighContrast && Flag("EnableTransparency", 1); } }
        public static PanelStyle Picked { get { return picked; } }
        public static Color? Solid { get { return solid; } }
        public static Color SolidOrDefault { get { return solid ?? Default; } }
        public static Color Default { get { return IsLight ? Color.FromArgb(243, 243, 243) : Color.FromArgb(44, 44, 44); } }

        public static void Pick(PanelStyle style)
        {
            if (style == picked) return;
            picked = style;
            Store.Write(Store.StyleFile, style.ToString());
            Raise(true);
        }

        public static void PickSolid(Color? color, bool isFinal, bool isFading)
        {
            solid = color;
            if (isFinal) Store.Write(Store.ColorFile, color.HasValue ? Hex(color.Value) : "");
            Raise(isFading);
        }

        static void Raise(bool isFading) { if (Changed != null) Changed(isFading); }

        public static string Hex(Color c) { return "#" + (c.ToArgb() & 0xFFFFFF).ToString("X6"); }

        public static Color Ink(bool isLight) { return isLight ? Color.FromArgb(27, 27, 27) : Color.White; }

        public static Color Level(double percent, bool isLight)
        {
            return percent >= 90 ? (isLight ? Color.FromArgb(196, 43, 28) : Color.FromArgb(255, 107, 97))
                : percent >= 75 ? (isLight ? Color.FromArgb(157, 93, 0) : Color.FromArgb(252, 185, 64))
                : (isLight ? Color.FromArgb(0, 95, 184) : Color.FromArgb(96, 205, 255));
        }

        // How far apart two colours are in brightness, from 1 (the same) to 21 (black and white).
        public static double Contrast(Color a, Color b)
        {
            double x = Luminance(a) + 0.05, y = Luminance(b) + 0.05;
            return Math.Max(x, y) / Math.Min(x, y);
        }

        static double Luminance(Color c) { return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B); }
        static double Linear(byte v) { double c = v / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }

        static bool Flag(string name, int fallback)
        {
            object value = Registry.GetValue(Personalize, name, fallback);
            return (value is int ? (int)value : fallback) == 1;
        }
    }

    // What a panel is painted with. A see-through back lets the blur show.
    struct Look
    {
        public Color Back, Ink;

        public static Look Current()
        {
            if (Theme.HasBlur) return new Look { Back = Color.FromArgb(0, Theme.Default), Ink = Theme.Ink(Theme.IsLight) };
            Color back = Theme.Picked == PanelStyle.Solid ? Theme.SolidOrDefault : Theme.Default;
            Color dark = Theme.Ink(true), light = Theme.Ink(false);
            return new Look { Back = back, Ink = Theme.Contrast(back, light) >= Theme.Contrast(back, dark) ? light : dark };
        }

        public static Look Mix(Look a, Look b, float t) { return new Look { Back = Mix(a.Back, b.Back, t), Ink = Mix(a.Ink, b.Ink, t) }; }

        static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb(Mix(a.A, b.A, t), Mix(a.R, b.R, t), Mix(a.G, b.G, t), Mix(a.B, b.B, t));
        }

        static int Mix(int a, int b, float t) { return Math.Max(0, Math.Min(255, (int)Math.Round(a + (b - a) * t))); }
    }

    // A number on its way somewhere, slowing as it arrives.
    sealed class Glide
    {
        readonly Stopwatch clock = new Stopwatch();
        float from, to;
        int duration = 1;

        public Glide(float value) { from = to = Value = value; }
        public float Value { get; private set; }
        public float Target { get { return to; } }
        public bool IsMoving { get { return clock.IsRunning; } }

        public void To(float target, int milliseconds)
        {
            if (target == to) return;
            from = Value;
            to = target;
            duration = milliseconds;
            clock.Restart();
        }

        // From 0 to 1 again, for a fade that starts over.
        public void Restart(int milliseconds) { from = Value = 0; to = 1; duration = milliseconds; clock.Restart(); }
        public void Finish() { Value = to; clock.Reset(); }
        public void Jump(float value) { from = to = Value = value; clock.Reset(); }

        public void Step()
        {
            if (!clock.IsRunning) return;
            float t = Math.Min(1, clock.ElapsedMilliseconds / (float)duration);
            Value = from + (to - from) * (1 - (float)Math.Pow(1 - t, 3));
            if (t >= 1) { Value = to; clock.Reset(); }
        }
    }

    class Row
    {
        public enum Kind { Command, Limit, Note, Separator, Position, Styles, Hint, Swatches, Wheel, Options, History }
        public Kind Type;
        public string Text, Detail, Glyph;
        public double Percent;
        public bool IsChecked, HasPercent, IsUpright, KeepsOpen;
        public Kind? Unfolds; // for a command that shows and hides the part below it
        public Action Run, Previous, Next; // the last two for the arrows of a Position row; null at the ends

        public static Row Command(string glyph, string text, Action run) { return new Row { Type = Kind.Command, Glyph = glyph, Text = text, Run = run }; }
        public static Row Of(Kind type) { return new Row { Type = type }; }
        public static Row Note(string text) { return new Row { Type = Kind.Note, Text = text }; }

        public int Height
        {
            get
            {
                switch (Type)
                {
                    case Kind.Limit: return 60;
                    case Kind.Note: return 26;
                    case Kind.Separator: return 9;
                    case Kind.Position: return 66;
                    case Kind.Styles: return 66;
                    case Kind.Hint: return 32;
                    case Kind.Swatches: return 36;
                    case Kind.Wheel: return 144;
                    case Kind.Options: return 112;
                    case Kind.History: return 170;
                    default: return 34;
                }
            }
        }
    }

    sealed partial class Flyout : Form
    {
        public const int Gap = 8;
        const int PanelWidth = 272, Pad = 5, OpenTime = 260, CloseTime = 170, ChangeTime = 240;
        static readonly string[] StyleNames = { "Solid", "Frosted" };
        static readonly Color?[] Presets = { null, Rgb(0x1B2A41), Rgb(0x0F4C5C), Rgb(0x1F4D3A), Rgb(0x4A2545), Rgb(0x6B2737), Rgb(0xC96442), Rgb(0xF0EBE0) };

        class Zone { public Rectangle Box; public Action Run; public bool KeepsOpen, IsInRow; }
        enum Drag { None, Disc, Slider }

        readonly bool isMenu;
        readonly float scale;
        readonly List<Zone> zones = new List<Zone>();
        readonly Glide open = new Glide(0), look = new Glide(1), pill, hint, swatches, wheel = new Glide(0), options = new Glide(0), history = new Glide(0);
        readonly Glide[] glides;
        readonly Action nextFrame;
        Look lookFrom, lookTo;
        List<Row> rows;
        IntPtr picture; // the painted panel, kept until something in it changes
        int hot = -1;
        bool isByKey; // the lit item was reached with the keyboard
        Edge edge;
        Point anchor;
        int lowest;
        Rectangle shown;
        Rectangle disc, slider;
        Drag drag;
        double hue, saturation, brightness;
        Bitmap discPicture;
        double discBrightness = -1;
        uint backing; // what Windows puts behind the panel now

        public Action Moved;      // the panel's top edge moved
        public Action Collapsing; // the panel began to close

        public Flyout(bool isMenu, float scale, List<Row> rows)
        {
            this.isMenu = isMenu;
            this.scale = scale;
            this.rows = rows;
            pill = new Glide((int)Theme.Picked);
            swatches = new Glide(Theme.Picked == PanelStyle.Solid ? 1 : 0);
            hint = new Glide(Theme.IsBlurBlocked ? 1 : 0);
            glides = new[] { open, look, pill, hint, swatches, wheel, options, history };
            nextFrame = NextFrame;
            lookFrom = lookTo = Look.Current();
            Text = isMenu ? "Claude usage menu" : "Claude usage details";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque, true);
            Theme.Changed += OnThemeChanged;
        }

        static Color Rgb(int value) { return Color.FromArgb(255, Color.FromArgb(value)); }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                if (Theme.IsWindows10) p.ClassStyle |= 0x00020000; // the shadow of an ordinary menu
                p.ExStyle |= 0x00080000 | 0x00000080 | 0x00000008 | (isMenu ? 0 : 0x08000000); // LAYERED, TOOLWINDOW, TOPMOST, and NOACTIVATE for the card
                return p;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        int Px(float units) { return (int)Math.Round(units * scale); }

        // ---- Place and movement

        public static int WidthAt(float scale) { return (int)Math.Round(PanelWidth * scale); }
        public bool IsOpen { get { return open.Target == 1; } }
        public bool IsDragging { get { return drag != Drag.None; } }
        public float Openness { get { return open.Value; } }

        public Rectangle Area { get { return shown; } } // the part on the screen now
        public static int HeightFor(List<Row> rows, float scale) // for rows that never unfold
        {
            int height = 2 * (int)Math.Round(Pad * scale);
            foreach (Row row in rows) height += (int)Math.Round(row.Height * scale);
            return height;
        }

        public int FullHeight { get { return ContentHeight(); } }
        public Action<int> Wheeled;

        // As it will be once everything has come to rest.
        public int RestingHeight
        {
            get
            {
                int height = 2 * Px(Pad);
                foreach (Row row in rows) height += Px(row.Height * PartOf(row.Type).Target);
                return height;
            }
        }

        static readonly Glide always = new Glide(1);

        Glide PartOf(Row.Kind type)
        {
            return type == Row.Kind.Hint ? hint : type == Row.Kind.Swatches ? swatches : type == Row.Kind.Wheel ? wheel : type == Row.Kind.Options ? options : type == Row.Kind.History ? history : always;
        }

        // One part at a time, so that the panels always fit on the screen.
        void Unfold(Glide part)
        {
            bool isOpening = part.Target == 0;
            Fold();
            if (isOpening) part.To(1, ChangeTime);
            Animate();
        }

        void Fold()
        {
            foreach (Glide part in new[] { wheel, options, history }) part.To(0, ChangeTime);
        }

        // Panels grow away from the taskbar. `at` is the corner that stays put: bottom left over a taskbar along the bottom,
        // top left under one along the top, and beside one at the left or right the upper corner next to it. There the
        // panel moves up when it would reach below `lowestEdge`.
        public void Place(Edge taskbarEdge, Point at, int lowestEdge)
        {
            edge = taskbarEdge;
            anchor = at;
            lowest = lowestEdge;
            if (!Visible) { Bounds = Measure(0); Show(); }
            ApplyBounds();
        }

        Rectangle Measure(float part)
        {
            int width = WidthAt(scale), height = ContentHeight(); // Windows makes no window smaller than 2
            if (edge == Edge.Bottom || edge == Edge.Top) height = Math.Max(4, (int)Math.Round(height * part));
            else width = Math.Max(4, (int)Math.Round(width * part));
            int top = Math.Min(anchor.Y, lowest - height);
            switch (edge)
            {
                case Edge.Bottom: return new Rectangle(anchor.X, anchor.Y - height, width, height);
                case Edge.Top: return new Rectangle(anchor.X, anchor.Y, width, height);
                case Edge.Left: return new Rectangle(anchor.X, top, width, height);
                default: return new Rectangle(anchor.X - width, top, width, height);
            }
        }

        public void Expand()
        {
            open.To(1, OpenTime);
            Animate();
        }

        public void Collapse()
        {
            if (!IsOpen) return;
            drag = Drag.None;
            open.To(0, CloseTime);
            if (Collapsing != null) Collapsing();
            Animate();
        }

        public void SetRows(List<Row> next) { rows = next; Repaint(); ApplyBounds(); }

        void Animate() { Pulse.Start(nextFrame); }

        void NextFrame()
        {
            if (IsDisposed) return;
            bool isChanging = look.IsMoving || pill.IsMoving || hint.IsMoving || swatches.IsMoving || wheel.IsMoving || options.IsMoving || history.IsMoving;
            foreach (Glide glide in glides) glide.Step();
            if (isChanging) Repaint();
            ApplyBounds();
            if (Array.Exists(glides, delegate(Glide g) { return g.IsMoving; })) return;
            Pulse.Stop(nextFrame);
            SetBacking(); // under a solid colour the blur is wasted work
            if (!IsOpen) Close();
        }

        float Reveal(Row row) { return PartOf(row.Type).Value; }
        int HeightOf(Row row) { return Px(row.Height * Reveal(row)); }

        int ContentHeight()
        {
            int height = 2 * Px(Pad);
            foreach (Row row in rows) height += HeightOf(row);
            return height;
        }

        void ApplyBounds()
        {
            Rectangle next = Measure(open.Value);
            bool isAlong = edge == Edge.Bottom || edge == Edge.Top;
            int reach = isAlong ? next.Height : next.Width;
            Prepare(); // before the window changes size, so that it is filled again at once
            if (reach < (isAlong ? shown.Height : shown.Width)) SetOpacity(reach); // fade before shrinking, and only after growing
            if (next != shown)
            {
                shown = next;
                Native.SetWindowPos(Handle, IntPtr.Zero, next.Left, next.Top, next.Width, next.Height, 0x0004 | 0x0010 | 0x0100); // NOZORDER, NOACTIVATE, NOCOPYBITS
                Invalidate();
            }
            Update(); // paint now, in step with the move
            SetOpacity(reach);
            if (Moved != null) Moved();
        }

        // ---- Look

        // The first sliver over the taskbar would show as a thin bar: come into view while growing instead.
        void SetOpacity(int height)
        {
            int next = (int)(255 * Math.Max(0, Math.Min(1, (height - 14 * scale) / (76 * scale))));
            if (next == opacity) return;
            opacity = next;
            Native.SetLayeredWindowAttributes(Handle, 0, (byte)next, 2);
        }
        int opacity = -1;

        // ---- Look

        void OnThemeChanged(bool isFading)
        {
            Look now = Look.Mix(lookFrom, lookTo, look.Value);
            lookFrom = now;
            lookTo = Look.Current();
            pill.To((int)Theme.Picked, ChangeTime);
            bool isSolid = Theme.Picked == PanelStyle.Solid;
            swatches.To(isSolid ? 1 : 0, ChangeTime);
            hint.To(Theme.IsBlurBlocked ? 1 : 0, ChangeTime);
            if (!isSolid) wheel.To(0, ChangeTime);
            if (isFading) { look.Restart(ChangeTime); SetBacking(); Animate(); }
            else { look.Finish(); lookFrom = lookTo; SetBacking(); Repaint(); Update(); }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = Theme.IsLight ? 0 : 1, round = 2;
            Native.DwmSetWindowAttribute(Handle, 20, ref dark, 4);
            Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);
            var whole = new Native.MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            Native.DwmExtendFrameIntoClientArea(Handle, ref whole);
            SetBacking();
        }

        // Windows' blur, in the form that keeps working on a window that is not active. The documented setting
        // (DWMWA_SYSTEMBACKDROP_TYPE) turns flat grey there.
        // Under a solid panel it is that plain colour, which also fills any sliver not painted yet while the panel grows.
        void SetBacking()
        {
            bool isBlur = lookTo.Back.A < 255 || (look.IsMoving && lookFrom.Back.A < 255);
            Color c = lookTo.Back;
            uint color = isBlur ? (Theme.IsLight ? 0xB8F3F3F3u : 0xB82C2C2Cu) : 0xFF000000u | (uint)(c.B << 16 | c.G << 8 | c.R); // ABGR
            if (color == backing) return;
            backing = color;
            var accent = new Native.ACCENT { State = isBlur ? 4 : 1, Color = color };
            IntPtr memory = Marshal.AllocHGlobal(Marshal.SizeOf(accent));
            try
            {
                Marshal.StructureToPtr(accent, memory, false);
                var data = new Native.COMPOSITION { Attribute = 19, Data = memory, Size = Marshal.SizeOf(accent) };
                Native.SetWindowCompositionAttribute(Handle, ref data);
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Theme.Changed -= OnThemeChanged;
            Pulse.Stop(nextFrame);
            Forget();
            if (discPicture != null) discPicture.Dispose();
            base.OnFormClosed(e);
        }

        // ---- Mouse and keyboard

        int ZoneAt(Point at) { return IsOpen ? zones.FindIndex(delegate(Zone z) { return z.Box.Contains(at); }) : -1; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (drag != Drag.None) { DragTo(e.Location, false); return; }
            ReadGraph(e.Location);
            SetHot(ZoneAt(e.Location));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (drag != Drag.None) return;
            ReadGraph(new Point(-1, -1));
            SetHot(-1);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !IsOpen) return;
            if (wheel.Value == 1) drag = disc.Contains(e.Location) ? Drag.Disc : Rectangle.Inflate(slider, Px(4), Px(4)).Contains(e.Location) ? Drag.Slider : Drag.None;
            if (drag != Drag.None) DragTo(e.Location, false);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (drag != Drag.None) { DragTo(e.Location, true); drag = Drag.None; return; }
            if (e.Button == MouseButtons.Left) RunAt(ZoneAt(e.Location));
        }

        void DragTo(Point at, bool isFinal)
        {
            if (drag == Drag.Disc)
            {
                double x = at.X - (disc.Left + disc.Width / 2.0), y = at.Y - (disc.Top + disc.Height / 2.0);
                hue = (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
                saturation = Math.Min(1, Math.Sqrt(x * x + y * y) / (disc.Width / 2.0));
            }
            else brightness = 1 - Math.Max(0, Math.Min(1, (at.Y - slider.Top) / (double)slider.Height));
            Theme.PickSolid(FromHsv(hue, saturation, brightness), isFinal, false);
        }

        protected override bool ProcessCmdKey(ref Message message, Keys key)
        {
            if (key == Keys.Escape) { Collapse(); return true; }
            if (key == Keys.Enter || key == Keys.Space) { RunAt(hot); return true; }
            // Arrows along the taskbar move the widget; the others, and Tab, go through the menu. Once the keyboard is in
            // the colours or styles, left and right belong to them.
            Row position = rows.Find(delegate(Row r) { return r.Type == Row.Kind.Position; });
            bool isInRow = isByKey && hot >= 0 && hot < zones.Count && zones[hot].IsInRow, isUpright = position != null && position.IsUpright;
            if (position != null && !isInRow && (key == Keys.Left || (isUpright && key == Keys.Up))) { if (position.Previous != null) position.Previous(); return true; }
            if (position != null && !isInRow && (key == Keys.Right || (isUpright && key == Keys.Down))) { if (position.Next != null) position.Next(); return true; }
            if (zones.Count > 0 && (key == Keys.Down || key == Keys.Right || key == Keys.Tab)) { SetHot((hot + 1) % zones.Count); isByKey = true; return true; }
            if (zones.Count > 0 && (key == Keys.Up || key == Keys.Left || key == (Keys.Tab | Keys.Shift))) { SetHot(hot <= 0 ? zones.Count - 1 : hot - 1); isByKey = true; return true; }
            return base.ProcessCmdKey(ref message, key);
        }

        protected override void OnMouseWheel(MouseEventArgs e) { if (IsOpen && !IsDragging && Wheeled != null) Wheeled(e.Delta); }

        void SetHot(int index)
        {
            isByKey = false;
            if (index == hot) return;
            hot = index;
            Repaint();
        }

        void RunAt(int index)
        {
            if (index < 0 || index >= zones.Count) return;
            Zone zone = zones[index];
            if (!zone.KeepsOpen) Collapse();
            zone.Run();
        }

        void ToggleWheel()
        {
            Color now = Theme.SolidOrDefault;
            ToHsv(now, out hue, out saturation, out brightness);
            Unfold(wheel);
        }

        // ---- Painting

        void Repaint() { Forget(); Invalidate(); }

        void Prepare()
        {
            if (picture != IntPtr.Zero) return;
            using (Bitmap painted = Compose(WidthAt(scale), ContentHeight())) picture = painted.GetHbitmap(Color.FromArgb(0));
        }

        void Forget()
        {
            if (picture != IntPtr.Zero) Native.DeleteObject(picture);
            picture = IntPtr.Zero;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Prepare();
            int height = ContentHeight(), width = WidthAt(scale);
            IntPtr target = e.Graphics.GetHdc(), memory = Native.CreateCompatibleDC(target), previous = Native.SelectObject(memory, picture);
            // A plain copy keeps the transparency, which is what lets the blur show.
            // The side that leads the way out is the far one, so the picture comes out from behind the taskbar.
            int x = edge == Edge.Left ? shown.Width - width : 0, y = edge == Edge.Top ? shown.Height - height : 0;
            Native.BitBlt(target, x, y, width, height, memory, 0, 0, 0x00CC0020);
            Native.SelectObject(memory, previous);
            Native.DeleteDC(memory);
            e.Graphics.ReleaseHdc(target);
        }

        Bitmap Compose(int width, int height)
        {
            Look now = Look.Mix(lookFrom, lookTo, look.Value);
            Color ink = now.Ink;
            var painted = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            zones.Clear();
            using (Graphics g = Graphics.FromImage(painted))
            using (var text = new TextLayer(width, height, scale, ink))
            {
                g.Clear(now.Back);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int y = Px(Pad);
                foreach (Row row in rows)
                {
                    int shown = HeightOf(row);
                    if (shown <= 0) continue;
                    var box = new Rectangle(Px(Pad), y, width - 2 * Px(Pad), Px(row.Height));
                    var clip = new Rectangle(0, y, width, shown); // rows that are unfolding show only their first part
                    g.SetClip(clip);
                    text.Clip = clip;
                    switch (row.Type)
                    {
                        case Row.Kind.Command: DrawCommand(g, text, row, box, ink); break;
                        case Row.Kind.Limit: DrawLimit(g, text, row, box, now); break;
                        case Row.Kind.Position: DrawPosition(g, text, row, box, ink); break;
                        case Row.Kind.Styles: DrawStyles(g, text, box, ink); break;
                        case Row.Kind.Hint: DrawHint(g, text, row, box, ink); break;
                        case Row.Kind.Swatches: DrawSwatches(g, box, ink); break;
                        case Row.Kind.Wheel: DrawWheel(g, text, box, ink); break;
                        case Row.Kind.Options: DrawOptions(g, text, box, ink); break;
                        case Row.Kind.History: DrawHistory(g, text, box, now); break;
                        case Row.Kind.Note: text.Add(row.Text, 255, new Rectangle(box.Left + Px(10), box.Top, box.Width - Px(20), box.Height), false); break;
                        case Row.Kind.Separator:
                            using (var line = new SolidBrush(Color.FromArgb(34, ink))) g.FillRectangle(line, 0, y + box.Height / 2, width, Math.Max(1, Px(1)));
                            break;
                    }
                    y += shown;
                }
                g.ResetClip();
                if (Theme.IsWindows10) DrawFrame(g, width, ink);
                text.DrawOnto(g);
            }
            return painted;
        }

        void DrawFrame(Graphics g, int width, Color ink)
        {
            using (var pen = new Pen(Color.FromArgb(56, ink))) g.DrawRectangle(pen, 0, 0, width - 1, ContentHeight() - 1);
        }

        void DrawCommand(Graphics g, TextLayer text, Row row, Rectangle box, Color ink)
        {
            DrawHot(g, box, ink);
            zones.Add(new Zone { Box = box, KeepsOpen = row.KeepsOpen || row.Unfolds.HasValue, Run = row.Unfolds == Row.Kind.Options ? ToggleOptions : row.Unfolds == Row.Kind.History ? (Action)ToggleHistory : row.Run });
            text.AddGlyph(row.Glyph, 255, new Rectangle(box.Left + Px(8), box.Top, Px(22), box.Height), 16);
            text.Add(row.Text, 255, new Rectangle(box.Left + Px(38), box.Top, box.Width - Px(66), box.Height), false);
            if (row.Unfolds.HasValue) text.AddGlyph(PartOf(row.Unfolds.Value).Target == 1 ? "\uE70E" : "\uE70D", 255, new Rectangle(box.Right - Px(28), box.Top, Px(22), box.Height), 10);
            if (row.IsChecked) text.AddGlyph("\uE73E", 255, new Rectangle(box.Right - Px(28), box.Top, Px(22), box.Height), 12);
        }

        void DrawLimit(Graphics g, TextLayer text, Row row, Rectangle box, Look now)
        {
            int x = box.Left + Px(10), width = box.Width - Px(20);
            text.Add(row.Text, 255, new Rectangle(x, box.Top + Px(4), width, Px(20)), false);
            text.Add(row.HasPercent ? Math.Round(View.Of(row.Percent)) + (View.Has(Part.Remaining) ? "% left" : "%") : "\u2013", 255, new Rectangle(x, box.Top + Px(4), width, Px(20)), true);
            text.Add(row.Detail, 255, new Rectangle(x, box.Top + Px(33), width, Px(20)), false);

            int barHeight = Px(5), barTop = box.Top + Px(26);
            FillRound(g, Color.FromArgb(60, now.Ink), new Rectangle(x, barTop, width, barHeight), barHeight / 2f);
            double percent = Math.Max(0, Math.Min(100, row.Percent));
            double part = Math.Min(100, View.Of(percent));
            if (!row.HasPercent || part <= 0) return;
            Color fill = Theme.Level(percent, now.Ink.R < 128);
            if (Theme.Contrast(fill, now.Back) < 1.8) fill = now.Ink; // a blue bar would vanish on a blue panel
            FillRound(g, fill, new RectangleF(x, barTop, Math.Max(barHeight, (float)(width * part / 100)), barHeight), barHeight / 2f);
        }

        void DrawPosition(Graphics g, TextLayer text, Row row, Rectangle box, Color ink)
        {
            text.Add("Position", 255, new Rectangle(box.Left + Px(10), box.Top + Px(3), box.Width, Px(22)), false);
            var track = new Rectangle(box.Left + Px(6), box.Top + Px(29), box.Width - Px(12), Px(30));
            FillRound(g, Color.FromArgb(22, ink), track, 5 * scale);
            text.AddCentered(row.Text, 255, track);
            DrawArrow(g, text, row.IsUpright ? "\uE70E" : "\uE76B", row.Previous, new Rectangle(track.Left, track.Top, Px(44), track.Height), ink);
            DrawArrow(g, text, row.IsUpright ? "\uE70D" : "\uE76C", row.Next, new Rectangle(track.Right - Px(44), track.Top, Px(44), track.Height), ink);
        }

        void DrawArrow(Graphics g, TextLayer text, string glyph, Action run, Rectangle box, Color ink)
        {
            if (run != null) DrawHot(g, Rectangle.Inflate(box, -Px(2), -Px(2)), ink);
            zones.Add(new Zone { Box = box, KeepsOpen = true, Run = run ?? delegate { } });
            text.AddGlyph(glyph, run != null ? 255 : 90, box, 12);
        }

        void DrawStyles(Graphics g, TextLayer text, Rectangle box, Color ink)
        {
            text.Add("Menu style", 255, new Rectangle(box.Left + Px(10), box.Top + Px(3), box.Width, Px(22)), false);
            int x = box.Left + Px(6), top = box.Top + Px(29), count = StyleNames.Length, width = (box.Width - Px(12)) / count, height = Px(30), inset = Px(2);
            FillRound(g, Color.FromArgb(22, ink), new Rectangle(x, top, width * count, height), 5 * scale);
            FillRound(g, Color.FromArgb(48, ink), new RectangleF(x + pill.Value * width + inset, top + inset, width - 2 * inset, height - 2 * inset), 4 * scale);
            for (int i = 0; i < count; i++)
            {
                var choice = (PanelStyle)i;
                var cell = new Rectangle(x + i * width, top, width, height);
                DrawHot(g, Rectangle.Inflate(cell, -inset, -inset), ink);
                zones.Add(new Zone { Box = cell, KeepsOpen = true, IsInRow = true, Run = delegate { Theme.Pick(choice); } });
                text.AddCentered(StyleNames[i], 255, cell);
            }
        }

        // Says why Frosted looks solid, and leads to the setting.
        void DrawHint(Graphics g, TextLayer text, Row row, Rectangle box, Color ink)
        {
            var button = new Rectangle(box.Left + Px(6), box.Top + Px(4), box.Width - Px(12), box.Height - Px(6));
            DrawHot(g, button, ink);
            zones.Add(new Zone { Box = button, Run = row.Run });
            text.AddGlyph("\uE946", 200, new Rectangle(button.Left + Px(2), button.Top, Px(20), button.Height), 13);
            text.Add(row.Text, 200, new Rectangle(button.Left + Px(26), button.Top, button.Width - Px(50), button.Height), false);
            text.AddGlyph("\uE8A7", 200, new Rectangle(button.Right - Px(24), button.Top, Px(20), button.Height), 12);
        }

        void DrawSwatches(Graphics g, Rectangle box, Color ink)
        {
            int count = Presets.Length + 1, size = Px(20), step = (box.Width - Px(12)) / count;
            bool isPreset = Array.Exists(Presets, delegate(Color? p) { return p == Theme.Solid; });
            for (int i = 0; i < count; i++)
            {
                var cell = new Rectangle(box.Left + Px(6) + i * step, box.Top, step, box.Height);
                var dot = new Rectangle(cell.Left + (step - size) / 2, box.Top + (box.Height - size) / 2, size, size);
                bool isWheel = i == Presets.Length;
                if (hot == zones.Count) FillRound(g, Color.FromArgb(40, ink), Rectangle.Inflate(dot, Px(4), Px(4)), size);
                if (isWheel) using (Bitmap rainbow = Disc(size, 1)) g.DrawImage(rainbow, dot.Left, dot.Top, size, size);
                else using (var fill = new SolidBrush(Presets[i] ?? Theme.Default)) g.FillEllipse(fill, dot);
                using (var edge = new Pen(Color.FromArgb(90, ink), Math.Max(1, scale * 0.8f))) g.DrawEllipse(edge, dot);
                if (isWheel ? !isPreset : Presets[i] == Theme.Solid)
                    using (var ring = new Pen(ink, 1.6f * scale)) g.DrawEllipse(ring, Rectangle.Inflate(dot, Px(3), Px(3)));
                Color? preset = isWheel ? null : Presets[i];
                zones.Add(new Zone { Box = cell, KeepsOpen = true, IsInRow = true, Run = isWheel ? (Action)ToggleWheel : delegate { PickPreset(preset); } });
            }
        }

        void PickPreset(Color? preset)
        {
            Theme.PickSolid(preset, true, true);
            ToHsv(Theme.SolidOrDefault, out hue, out saturation, out brightness);
        }

        void DrawWheel(Graphics g, TextLayer text, Rectangle box, Color ink)
        {
            int size = Px(124);
            disc = new Rectangle(box.Left + Px(10), box.Top + Px(8), size, size);
            slider = new Rectangle(disc.Right + Px(18), disc.Top, Px(14), size);
            if (discPicture == null || discPicture.Width != size || Math.Abs(discBrightness - brightness) > 0.004)
            {
                if (discPicture != null) discPicture.Dispose();
                discPicture = Disc(size, Math.Max(0.35, brightness)); // never so dark that the hues cannot be told apart
                discBrightness = brightness;
            }
            g.DrawImage(discPicture, disc.Left, disc.Top, size, size);
            double angle = hue * Math.PI / 180, reach = saturation * size / 2;
            DrawKnob(g, disc.Left + size / 2f + (float)(Math.Cos(angle) * reach), disc.Top + size / 2f + (float)(Math.Sin(angle) * reach));

            using (var shade = new LinearGradientBrush(Rectangle.Inflate(slider, 0, 1), FromHsv(hue, saturation, 1), Color.Black, 90f))
            using (GraphicsPath shape = WidgetForm.Rounded(slider, slider.Width / 2f)) g.FillPath(shade, shape);
            using (var edge = new Pen(Color.FromArgb(90, ink), Math.Max(1, scale * 0.8f)))
            using (GraphicsPath shape = WidgetForm.Rounded(slider, slider.Width / 2f)) g.DrawPath(edge, shape);
            DrawKnob(g, slider.Left + slider.Width / 2f, slider.Top + (float)((1 - brightness) * slider.Height));

            Color now = Theme.SolidOrDefault;
            var chip = new Rectangle(slider.Right + Px(16), disc.Top + Px(34), Px(62), Px(28));
            FillRound(g, now, chip, 5 * scale);
            using (var edge = new Pen(Color.FromArgb(90, ink), Math.Max(1, scale * 0.8f)))
            using (GraphicsPath shape = WidgetForm.Rounded(chip, 5 * scale)) g.DrawPath(edge, shape);
            text.AddCentered(Theme.Hex(now), 255, new Rectangle(chip.Left - Px(6), chip.Bottom + Px(6), chip.Width + Px(12), Px(20)));
        }

        void DrawKnob(Graphics g, float x, float y)
        {
            float r = 6 * scale;
            using (var outer = new Pen(Color.FromArgb(150, Color.Black), 4 * scale)) g.DrawEllipse(outer, x - r, y - r, 2 * r, 2 * r);
            using (var inner = new Pen(Color.White, 2 * scale)) g.DrawEllipse(inner, x - r, y - r, 2 * r, 2 * r);
        }

        // Call before adding the zone it belongs to: the next zone's number is the one compared.
        void DrawHot(Graphics g, Rectangle box, Color ink) { if (hot == zones.Count) FillRound(g, Color.FromArgb(26, ink), box, 4 * scale); }

        static void FillRound(Graphics g, Color color, RectangleF box, float radius)
        {
            using (var fill = new SolidBrush(color))
            using (GraphicsPath shape = WidgetForm.Rounded(box, radius)) g.FillPath(fill, shape);
        }

        // ---- Colour

        static Bitmap Disc(int size, double value)
        {
            var pixels = new int[size * size];
            double radius = size / 2.0;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    double dx = x + 0.5 - radius, dy = y + 0.5 - radius, distance = Math.Sqrt(dx * dx + dy * dy);
                    int alpha = (int)(255 * Math.Max(0, Math.Min(1, radius - distance)));
                    if (alpha == 0) continue;
                    Color c = FromHsv((Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360, Math.Min(1, distance / radius), value);
                    pixels[y * size + x] = alpha << 24 | (c.ToArgb() & 0xFFFFFF);
                }
            var picture = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            BitmapData data = picture.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            picture.UnlockBits(data);
            return picture;
        }

        static Color FromHsv(double hue, double saturation, double value)
        {
            double c = value * saturation, h = hue / 60, x = c * (1 - Math.Abs(h % 2 - 1)), m = value - c;
            double r = h < 1 || h >= 5 ? c : h < 2 || h >= 4 ? x : 0, g = h < 1 ? x : h < 3 ? c : h < 4 ? x : 0, b = h < 2 ? 0 : h < 3 ? x : h < 5 ? c : x;
            return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
        }

        static void ToHsv(Color c, out double hue, out double saturation, out double value)
        {
            int max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
            hue = c.GetHue();
            saturation = max == 0 ? 0 : 1 - min / (double)max;
            value = max / 255.0;
        }
    }

    // Runs a panel's frames in step with the monitor, whatever its refresh rate, and sleeps when nothing moves.
    static class Pulse
    {
        static readonly List<Action> frames = new List<Action>();
        static readonly AutoResetEvent wake = new AutoResetEvent(false), isDrawn = new AutoResetEvent(false);
        static Thread thread;
        public static Control Ui; // whose thread the frames run on

        public static bool Has(Action frame) { return frames.Contains(frame); }

        public static void Start(Action frame)
        {
            if (frames.Contains(frame)) return;
            frames.Add(frame);
            if (thread == null)
            {
                thread = new Thread(Run) { IsBackground = true, Name = "frames" };
                thread.Start();
            }
            wake.Set();
        }

        public static void Stop(Action frame) { frames.Remove(frame); }

        static void Run()
        {
            while (true)
            {
                if (frames.Count == 0) { wake.WaitOne(); continue; }
                if (Native.DwmFlush() != 0) Thread.Sleep(8); // returns as the monitor's next frame begins
                try { Ui.BeginInvoke((MethodInvoker)delegate { try { foreach (Action frame in frames.ToArray()) frame(); } finally { isDrawn.Set(); } }); }
                catch (InvalidOperationException) { return; } // the widget is closing
                isDrawn.WaitOne(200); // one at a time: a slow frame is skipped, never queued
            }
        }
    }
}
