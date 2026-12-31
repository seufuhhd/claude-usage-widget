// Text as the taskbar's own clock has it: the same engine (DirectWrite), font, and equally wide digits.
//
// Neither DirectWrite nor Direct2D has a .NET wrapper in Windows, so their COM methods are called by their place in each
// interface's table. Direct2D draws in software here: it needs no graphics memory for a few words.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace UsageTaskbar
{
    // The words of one picture, drawn on a clear layer and then laid over it.
    sealed class TextLayer : IDisposable
    {
        static readonly string Small = FirstInstalled("Segoe UI Variable Small", "Segoe UI"); // the clock's; Windows 10 has the second
        static readonly string Large = FirstInstalled("Segoe UI Variable Text", "Segoe UI");
        static readonly string Icons = FirstInstalled("Segoe Fluent Icons", "Segoe MDL2 Assets");
        const int Left = 0, Right = 1, Centered = 2;

        readonly int width, height;
        readonly float scale;
        readonly IntPtr dc, picture, before, bits, brush;
        public Rectangle Clip; // for rows that are still unfolding

        public TextLayer(int width, int height, float scale, Color ink)
        {
            this.width = width;
            this.height = height;
            this.scale = scale;
            dc = Native.CreateCompatibleDC(IntPtr.Zero);
            picture = Native.CreateDIBSection(dc, new[] { 40, width, -height, 1 | 32 << 16, 0, 0, 0, 0, 0, 0, 0 }, 0, out bits, IntPtr.Zero, 0);
            before = Native.SelectObject(dc, picture);
            brush = DirectText.Begin(dc, width, height, ink);
        }

        static string FirstInstalled(string face, string other)
        {
            try { using (new FontFamily(face)) return face; }
            catch (ArgumentException) { return other; }
        }

        // One size throughout, the clock's.
        public void Add(string text, int opacity, Rectangle box, bool isRight) { Write(text, Small, 12, opacity, box, isRight ? Right : Left); }

        public void AddCentered(string text, int opacity, Rectangle box) { Write(text, Small, 12, opacity, box, Centered); }

        public void AddLarge(string text, int opacity, Rectangle box, int size, bool isCentered) { Write(text, Large, size, opacity, box, isCentered ? Centered : Right); }

        public void AddGlyph(string glyph, int opacity, Rectangle box, int size) { Write(glyph, Icons, size, opacity, box, Centered); }

        public int WidthOf(string text) { return (int)Math.Ceiling(DirectText.WidthOf(text, Small, 12 * scale)); }

        void Write(string text, string face, int size, int opacity, Rectangle box, int align)
        {
            // The engine centres the whole line, with room for tails below it. Figures look centred a little higher.
            if (face != Icons) box.Offset(0, -(int)Math.Round(size * scale * 0.07f));
            if (!string.IsNullOrEmpty(text)) DirectText.Draw(text, face, size * scale, align, opacity / 255f, box, Clip, brush);
        }

        public void DrawOnto(Graphics g)
        {
            DirectText.End();
            Native.GdiFlush();
            using (var layer = new Bitmap(width, height, width * 4, PixelFormat.Format32bppPArgb, bits))
                g.DrawImage(layer, new Rectangle(0, 0, width, height), new Rectangle(0, 0, width, height), GraphicsUnit.Pixel);
        }

        public void Dispose()
        {
            DirectText.End();
            Marshal.Release(brush);
            Native.SelectObject(dc, before);
            Native.DeleteObject(picture);
            Native.DeleteDC(dc);
        }
    }

    // One drawing at a time, on the thread that draws the widget.
    static class DirectText
    {
        delegate int OnePointer(IntPtr o, out IntPtr made);
        delegate int TwoPointers(IntPtr o, IntPtr a, IntPtr b);
        delegate int BindDc(IntPtr o, IntPtr dc, ref Native.RECT area);
        delegate int MakeTarget(IntPtr o, int[] about, out IntPtr made);
        delegate int MakeBrush(IntPtr o, float[] color, IntPtr about, out IntPtr made);
        delegate int MakeFormat(IntPtr o, [MarshalAs(UnmanagedType.LPWStr)] string face, IntPtr fonts, int weight, int style, int stretch, float size,
            [MarshalAs(UnmanagedType.LPWStr)] string language, out IntPtr made);
        delegate int MakeLayout(IntPtr o, [MarshalAs(UnmanagedType.LPWStr)] string text, int length, IntPtr format, float width, float height, out IntPtr made);
        delegate int MakeRendering(IntPtr o, float gamma, float contrast, float clearType, int geometry, int mode, out IntPtr made);
        delegate int SetNumber(IntPtr o, int value);
        delegate int AddFeature(IntPtr o, long feature);
        delegate int SetFeatures(IntPtr o, IntPtr features, long range);
        delegate int Measure(IntPtr o, float[] metrics);
        delegate void Plain(IntPtr o);
        delegate void WithNumber(IntPtr o, int value);
        delegate void WithPointer(IntPtr o, IntPtr value);
        delegate void WithNumbers(IntPtr o, float[] values);
        delegate void PushClip(IntPtr o, float[] area, int mode);
        delegate void SetOpacity(IntPtr o, float value);
        delegate void DrawLayout(IntPtr o, long at, IntPtr layout, IntPtr brush, int options);

        static readonly Dictionary<IntPtr, Delegate> methods = new Dictionary<IntPtr, Delegate>();
        static readonly Dictionary<string, IntPtr> formats = new Dictionary<string, IntPtr>();
        static readonly IntPtr target, write, evenDigits, forLight, forDark;
        static bool isDrawing;

        static DirectText()
        {
            IntPtr factory;
            Guid direct2D = new Guid("06152247-6f50-465a-9245-118bfd3b6007"), directWrite = new Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
            Check(Native.D2D1CreateFactory(0, ref direct2D, IntPtr.Zero, out factory));
            Check(Native.DWriteCreateFactory(0, ref directWrite, out write));
            Check(Method<MakeTarget>(factory, 16)(factory, new[] { 1, 87, 1, 0, 0, 0, 0 }, out target)); // in software, with transparency
            Marshal.Release(factory);

            Check(Method<OnePointer>(write, 16)(write, out evenDigits));
            Check(Method<AddFeature>(evenDigits, 3)(evenDigits, 0x6D756E74L | 1L << 32)); // "tnum"

            // Measured against the clock in both themes.
            Check(Method<MakeRendering>(write, 12)(write, 1.8f, 0, 0, 0, 5, out forLight));
            Check(Method<MakeRendering>(write, 12)(write, 2.2f, 0, 0, 0, 5, out forDark));
        }

        static T Method<T>(IntPtr o, int slot) where T : class
        {
            IntPtr address = Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), slot * IntPtr.Size);
            Delegate method;
            // Interfaces of the same object can share an address with another signature, so the kind counts too.
            if (!methods.TryGetValue(address, out method) || !(method is T))
                methods[address] = method = Marshal.GetDelegateForFunctionPointer(address, typeof(T));
            return (T)(object)method;
        }

        static void Check(int result) { if (result < 0) throw new COMException("Text could not be drawn", result); }

        // Returns the brush for the words, which the caller releases.
        public static IntPtr Begin(IntPtr dc, int width, int height, Color ink)
        {
            End();
            var area = new Native.RECT { Right = width, Bottom = height };
            Check(Method<BindDc>(target, 57)(target, dc, ref area));
            IntPtr brush;
            Check(Method<MakeBrush>(target, 8)(target, new[] { ink.R / 255f, ink.G / 255f, ink.B / 255f, 1f }, IntPtr.Zero, out brush));
            Method<Plain>(target, 48)(target);
            isDrawing = true;
            Method<WithNumbers>(target, 47)(target, new float[4]); // clear
            Method<WithNumber>(target, 34)(target, 2);             // smooth in greys, not colours: what is behind is not known
            Method<WithPointer>(target, 36)(target, ink.GetBrightness() > 0.5f ? forLight : forDark);
            return brush;
        }

        public static void Draw(string text, string face, float size, int align, float opacity, Rectangle box, Rectangle clip, IntPtr brush)
        {
            IntPtr layout = Layout(text, Format(face, size, align), box.Width, box.Height);
            if (!clip.IsEmpty) Method<PushClip>(target, 45)(target, new float[] { clip.Left, clip.Top, clip.Right, clip.Bottom }, 1);
            Method<SetOpacity>(brush, 4)(brush, opacity);
            Method<DrawLayout>(target, 28)(target, Point(box.Left, box.Top), layout, brush, 0);
            if (!clip.IsEmpty) Method<Plain>(target, 46)(target);
            Marshal.Release(layout);
        }

        public static void End()
        {
            if (!isDrawing) return;
            isDrawing = false;
            Check(Method<TwoPointers>(target, 49)(target, IntPtr.Zero, IntPtr.Zero));
        }

        public static float WidthOf(string text, string face, float size)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            IntPtr layout = Layout(text, Format(face, size, 0), 10000, 1000);
            var metrics = new float[9]; // left, top, width, ...
            Check(Method<Measure>(layout, 60)(layout, metrics));
            Marshal.Release(layout);
            return metrics[2];
        }

        static IntPtr Layout(string text, IntPtr format, float width, float height)
        {
            IntPtr layout;
            Check(Method<MakeLayout>(write, 18)(write, text, text.Length, format, width, height, out layout));
            Check(Method<SetFeatures>(layout, 40)(layout, evenDigits, (long)text.Length << 32));
            return layout;
        }

        static IntPtr Format(string face, float size, int align)
        {
            string key = face + size + "/" + align;
            IntPtr format;
            if (formats.TryGetValue(key, out format)) return format;
            Check(Method<MakeFormat>(write, 15)(write, face, IntPtr.Zero, 400, 0, 5, size, "en-us", out format));
            Check(Method<SetNumber>(format, 3)(format, align));
            Check(Method<SetNumber>(format, 4)(format, 2)); // in the middle from top to bottom
            Check(Method<SetNumber>(format, 5)(format, 1)); // one line
            return formats[key] = format;
        }

        static long Point(float x, float y) // two numbers in one, as they are passed
        {
            return (uint)BitConverter.ToInt32(BitConverter.GetBytes(x), 0) | (long)BitConverter.ToInt32(BitConverter.GetBytes(y), 0) << 32;
        }
    }
}
