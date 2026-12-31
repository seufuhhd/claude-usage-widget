// Past readings of the two limits, kept for a little over a week, and the graph of them on the usage card.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;

namespace UsageTaskbar
{
    struct Sample
    {
        public DateTime At;               // UTC
        public float FiveHour, Weekly;    // percent used; -1 when that limit was not reported
    }

    static class History
    {
        static readonly TimeSpan Kept = TimeSpan.FromDays(8), Often = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan Gap = TimeSpan.FromMinutes(20); // longer without a reading and the line breaks
        static readonly List<Sample> samples = Load();
        static DateTime trimmedAt = DateTime.UtcNow;

        public static List<Sample> Samples { get { return samples; } }

        static List<Sample> Load()
        {
            var loaded = new List<Sample>();
            DateTime oldest = DateTime.UtcNow - Kept;
            foreach (string line in (Store.Read(Store.HistoryFile) ?? "").Split('\n'))
            {
                string[] parts = line.Trim().Split(',');
                long seconds;
                float five, week;
                if (parts.Length != 3 || !long.TryParse(parts[0], out seconds) || seconds < 0 || seconds > 32503680000
                    || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out five)
                    || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out week)) continue; // a line cut short
                var at = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
                if (at < oldest || at > DateTime.UtcNow.AddMinutes(5) || (loaded.Count > 0 && at <= loaded[loaded.Count - 1].At)) continue;
                loaded.Add(new Sample { At = at, FiveHour = five, Weekly = week });
            }
            return loaded;
        }

        // Keeps a reading when it says something new, and otherwise one every five minutes to show that nothing changed.
        public static void Add(Usage usage)
        {
            var next = new Sample { At = usage.UpdatedAt, FiveHour = Percent(usage.FiveHour), Weekly = Percent(usage.Weekly) };
            if (next.At == DateTime.MinValue || (next.FiveHour < 0 && next.Weekly < 0)) return;
            if (samples.Count > 0)
            {
                Sample last = samples[samples.Count - 1];
                bool isSame = Math.Abs(next.FiveHour - last.FiveHour) < 1 && Math.Abs(next.Weekly - last.Weekly) < 1;
                if (next.At <= last.At || (isSame && next.At - last.At < Often)) return;
            }
            samples.Add(next);
            try
            {
                Directory.CreateDirectory(Store.Folder);
                if (DateTime.UtcNow - trimmedAt < TimeSpan.FromDays(1)) { File.AppendAllText(Store.HistoryFile, Line(next)); return; }
                trimmedAt = DateTime.UtcNow;
                samples.RemoveAll(delegate(Sample s) { return s.At < trimmedAt - Kept; });
                var all = new StringBuilder();
                foreach (Sample s in samples) all.Append(Line(s));
                Store.Write(Store.HistoryFile, all.ToString());
            }
            catch (IOException) { } // the reading is still in memory; the next one tries again
            catch (UnauthorizedAccessException) { }
        }

        static float Percent(Limit limit) { return limit == null || limit.HasReset ? -1 : (float)Math.Max(0, Math.Min(100, limit.Percent)); }

        static string Line(Sample s)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0},{1:0.#},{2:0.#}\n",
                (long)(s.At - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds, s.FiveHour, s.Weekly);
        }
    }

    sealed partial class Flyout
    {
        static bool isWeek; // the graph shows seven days rather than one
        Rectangle plot;
        int readAt = -1;    // where in the graph the mouse is

        void ToggleHistory()
        {
            readAt = -1;
            Unfold(history);
        }

        bool ReadGraph(Point at)
        {
            int next = history.Value == 1 && Rectangle.Inflate(plot, 0, Px(10)).Contains(at) ? at.X : -1;
            if (next != readAt) { readAt = next; Repaint(); }
            return next >= 0;
        }

        // The two hues are a pair tested to stay apart for colour-blind readers. On a panel colour that hides one, it
        // gives way to the text colour; the names beside the line keys tell the lines apart in any case.
        static Color Hue(int series, Look now)
        {
            bool isLight = now.Ink.R < 128;
            Color hue = series == 0 ? (isLight ? Color.FromArgb(0x25, 0x7D, 0xE0) : Color.FromArgb(0x33, 0x8C, 0xED))
                : (isLight ? Color.FromArgb(0xF4, 0x72, 0x30) : Color.FromArgb(0xE7, 0x66, 0x24));
            return Theme.Contrast(hue, now.Back) < 1.8 ? (series == 0 ? now.Ink : Color.FromArgb(150, now.Ink)) : hue;
        }

        void DrawHistory(Graphics g, TextLayer text, Rectangle box, Look now)
        {
            Color ink = now.Ink;
            int x = box.Left + Px(10), width = box.Width - Px(20);
            var track = new Rectangle(box.Left + Px(6), box.Top + Px(4), box.Width - Px(12), Px(28));
            FillRound(g, Color.FromArgb(22, ink), track, 5 * scale);
            for (int i = 0; i < 2; i++)
            {
                bool week = i == 1;
                var cell = new Rectangle(track.Left + i * track.Width / 2, track.Top, track.Width / 2, track.Height);
                Rectangle inner = Rectangle.Inflate(cell, -Px(2), -Px(2));
                if (week == isWeek) FillRound(g, Color.FromArgb(48, ink), inner, 4 * scale);
                DrawHot(g, inner, ink);
                zones.Add(new Zone { Box = cell, KeepsOpen = true, IsInRow = true, Run = delegate { isWeek = week; readAt = -1; Repaint(); } });
                text.AddCentered(week ? "7 days" : "24 hours", 255, cell);
            }

            plot = new Rectangle(x, box.Top + Px(66), width - Px(34), Px(76));
            DateTime end = DateTime.UtcNow, start = end - TimeSpan.FromHours(isWeek ? 168 : 24);
            var seen = History.Samples.FindAll(delegate(Sample s) { return s.At >= start; });

            for (int i = 0; i <= 2; i++)
            {
                int y = plot.Top + i * plot.Height / 2;
                using (var line = new SolidBrush(Color.FromArgb(i == 2 ? 70 : 32, ink))) g.FillRectangle(line, plot.Left, y, plot.Width, 1);
                text.Add(100 - 50 * i + "%", 170, new Rectangle(plot.Right, y - Px(8), Px(34), Px(16)), true);
            }
            var below = new Rectangle(plot.Left, plot.Bottom + Px(4), plot.Width, Px(16));
            text.Add(isWeek ? "7 days ago" : "24 hours ago", 170, below, false);
            text.Add("Now", 170, below, true);

            if (seen.Count < 2)
            {
                text.AddCentered("Fills in as you use Claude", 255, new Rectangle(plot.Left, box.Top + Px(38), plot.Width, Px(20)));
                if (seen.Count == 0) return;
            }

            // The reading under the mouse, or the latest.
            Sample read = seen[seen.Count - 1];
            if (readAt >= 0)
                foreach (Sample s in seen)
                    if (Math.Abs(Along(s.At, start, end) - readAt) < Math.Abs(Along(read.At, start, end) - readAt)) read = s;
            float at = Along(read.At, start, end);
            if (readAt >= 0) using (var line = new SolidBrush(Color.FromArgb(120, ink))) g.FillRectangle(line, (int)at, plot.Top, 1, plot.Height);

            g.SetClip(new Rectangle(plot.Left - Px(6), plot.Top - Px(6), plot.Width + Px(12), plot.Height + Px(12)), CombineMode.Intersect);
            for (int series = 1; series >= 0; series--)
            {
                Color hue = Hue(series, now);
                var run = new List<PointF>();
                DateTime last = DateTime.MinValue;
                foreach (Sample s in seen)
                {
                    float used = series == 0 ? s.FiveHour : s.Weekly;
                    if (used < 0 || s.At - last > History.Gap) { DrawRun(g, run, hue); run.Clear(); }
                    if (used >= 0) run.Add(new PointF(Along(s.At, start, end), Up(used)));
                    last = s.At;
                }
                DrawRun(g, run, hue);
                float value = series == 0 ? read.FiveHour : read.Weekly;
                if (value >= 0) DrawDot(g, new PointF(at, Up(value)), hue, now.Back);
            }
            g.SetClip(new Rectangle(0, box.Top, Width, HeightOf(rows.Find(delegate(Row r) { return r.Type == Row.Kind.History; }))));
            if (seen.Count < 2) return;

            // Names and values in one line, which so doubles as the key to the colours.
            int top = box.Top + Px(38), step = Px(readAt >= 0 ? 72 : 100);
            for (int series = 0; series < 2; series++)
            {
                float value = series == 0 ? read.FiveHour : read.Weekly;
                int left = x + series * step;
                using (var key = new Pen(Hue(series, now), 2.4f * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(key, left + Px(2), top + Px(10), left + Px(11), top + Px(10));
                string name = readAt >= 0 ? (series == 0 ? "5h" : "Wk") : (series == 0 ? "5-hour" : "Weekly");
                text.Add(name + " " + (value < 0 ? "\u2013" : Math.Round(View.Of(value)) + "%"), 255, new Rectangle(left + Px(17), top, step - Px(17), Px(20)), false);
            }
            DateTime local = read.At.ToLocalTime();
            if (readAt >= 0) text.Add(local.ToString(isWeek ? "ddd HH:mm" : "HH:mm"), 255, new Rectangle(x, top, width, Px(20)), true);
        }

        float Along(DateTime at, DateTime start, DateTime end) { return plot.Left + (float)((at - start).TotalSeconds / (end - start).TotalSeconds) * plot.Width; }
        float Up(float used) { return plot.Bottom - (float)View.Of(used) / 100 * plot.Height; }

        void DrawRun(Graphics g, List<PointF> run, Color hue)
        {
            if (run.Count == 0) return;
            if (run.Count == 1) { using (var dot = new SolidBrush(hue)) g.FillEllipse(dot, run[0].X - scale, run[0].Y - scale, 2 * scale, 2 * scale); return; }
            using (var pen = new Pen(hue, 2 * scale) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLines(pen, run.ToArray());
        }

        // A ring in the panel's colour keeps the dot apart from the lines it lies on.
        void DrawDot(Graphics g, PointF at, Color hue, Color back)
        {
            float r = 4 * scale, ring = r + 2 * scale;
            using (var around = new SolidBrush(Color.FromArgb(Math.Max((int)back.A, 200), back))) g.FillEllipse(around, at.X - ring, at.Y - ring, 2 * ring, 2 * ring);
            using (var dot = new SolidBrush(hue)) g.FillEllipse(dot, at.X - r, at.Y - r, 2 * r, 2 * r);
        }
    }
}
