// What the user chose to see on the widget, and the reminder for when a limit resets.

using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace UsageTaskbar
{
    [Flags]
    enum Part { FiveHour = 1, Weekly = 2, Remaining = 4, Bars = 8, Time = 16 }

    static class View
    {
        const Part Usual = Part.FiveHour | Part.Weekly | Part.Bars | Part.Time;
        static Part shown;
        public static event Action Changed;

        static View()
        {
            int saved;
            shown = int.TryParse(Store.Read(Store.ViewFile), out saved) && (saved & 3) != 0 ? (Part)(saved & 31) : Usual;
        }

        public static Part Shown { get { return shown; } }
        public static bool Has(Part what) { return (shown & what) != 0; }

        public static void Set(Part what, bool isOn)
        {
            Part next = isOn ? shown | what : shown & ~what;
            // One limit always stays: turning off the last one shows the other instead.
            if ((next & (Part.FiveHour | Part.Weekly)) == 0) next |= what == Part.FiveHour ? Part.Weekly : Part.FiveHour;
            if (next == shown) return;
            shown = next;
            Store.Write(Store.ViewFile, ((int)shown).ToString());
            if (Changed != null) Changed();
        }

        // A limit's use as the user wants to read it: how much is used, or how much is left.
        public static double Of(double used) { return Math.Max(0, Has(Part.Remaining) ? 100 - used : used); }
    }

    // Says so when a used-up limit is back, also if Claude has been closed meanwhile. Kept in a file to outlast a restart.
    static class Reminder
    {
        static DateTime? due;
        static string label;
        static NotifyIcon icon;

        static Reminder()
        {
            string[] saved = (Store.Read(Store.RemindFile) ?? "").Split('|');
            DateTime time;
            if (saved.Length != 2 || !DateTime.TryParse(saved[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out time)) return;
            due = time;
            label = saved[1];
        }

        public static bool IsSetFor(Limit limit) { return due.HasValue && limit.ResetsAt.HasValue && Math.Abs((due.Value - limit.ResetsAt.Value).TotalMinutes) < 5; }

        public static void Toggle(Limit limit)
        {
            bool isOn = !IsSetFor(limit);
            due = isOn ? limit.ResetsAt : null;
            label = limit.Label;
            Store.Write(Store.RemindFile, isOn ? due.Value.ToString("o") + "|" + label : "");
        }

        public static void Check()
        {
            if (!due.HasValue || DateTime.UtcNow < due.Value) return;
            due = null;
            Store.Write(Store.RemindFile, "");
            Tell("Your " + (label.StartsWith("Weekly", StringComparison.Ordinal) ? "weekly" : "5-hour") + " limit has reset", "You can use Claude again.");
        }

        public static Action<string, string> Tell = Notify;

        // Windows shows this as an ordinary notification. It needs an icon by the clock for as long as it is up.
        static void Notify(string title, string text)
        {
            if (icon != null) icon.Dispose();
            var shown = icon = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath), Text = "Claude usage", Visible = true };
            shown.ShowBalloonTip(10000, title, text, ToolTipIcon.None);
            var end = new Timer { Interval = 20000 };
            end.Tick += delegate { end.Dispose(); shown.Dispose(); };
            end.Start();
        }
    }

    sealed partial class Flyout
    {
        void ToggleOptions() { Unfold(options); }

        void DrawOptions(Graphics g, TextLayer text, Rectangle box, Color ink)
        {
            DrawChoice(g, text, "Limits", box, 0, ink, "5-hour", View.Has(Part.FiveHour), delegate { View.Set(Part.FiveHour, !View.Has(Part.FiveHour)); },
                "Weekly", View.Has(Part.Weekly), delegate { View.Set(Part.Weekly, !View.Has(Part.Weekly)); });
            DrawChoice(g, text, "Numbers", box, 1, ink, "Used", !View.Has(Part.Remaining), delegate { View.Set(Part.Remaining, false); },
                "Left", View.Has(Part.Remaining), delegate { View.Set(Part.Remaining, true); });
            DrawChoice(g, text, "Details", box, 2, ink, "Bars", View.Has(Part.Bars), delegate { View.Set(Part.Bars, !View.Has(Part.Bars)); },
                "Time left", View.Has(Part.Time), delegate { View.Set(Part.Time, !View.Has(Part.Time)); });
        }

        void DrawChoice(Graphics g, TextLayer text, string label, Rectangle box, int line, Color ink, string first, bool isFirst, Action pickFirst, string second, bool isSecond, Action pickSecond)
        {
            int top = box.Top + Px(4) + line * Px(36), height = Px(30), inset = Px(2), left = box.Left + Px(76), width = (box.Right - Px(6) - left) / 2;
            text.Add(label, 255, new Rectangle(box.Left + Px(10), top, Px(66), height), false);
            FillRound(g, Color.FromArgb(22, ink), new Rectangle(left, top, 2 * width, height), 5 * scale);
            for (int i = 0; i < 2; i++)
            {
                bool isOn = i == 0 ? isFirst : isSecond;
                var cell = new Rectangle(left + i * width, top, width, height);
                Rectangle inner = Rectangle.Inflate(cell, -inset, -inset);
                if (isOn) FillRound(g, Color.FromArgb(48, ink), inner, 4 * scale);
                DrawHot(g, inner, ink);
                Action pick = i == 0 ? pickFirst : pickSecond;
                zones.Add(new Zone { Box = cell, KeepsOpen = true, IsInRow = true, Run = delegate { pick(); Repaint(); } });
                text.AddCentered(i == 0 ? first : second, isOn ? 255 : 150, cell);
            }
        }
    }
}
