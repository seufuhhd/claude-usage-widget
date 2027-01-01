// Where the free places on the taskbar are: beside the Start button and apps, which move as apps open and close.
// The taskbar may be along any edge of the screen.

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace UsageTaskbar
{
    enum Edge { Bottom, Top, Left, Right } // of the screen, where the taskbar is

    enum Spot { LeftCorner, LeftOfApps, RightOfApps, LeftOfClock, RightOfClock, RightCorner }

    // A taskbar as the widget sees it: a strip with things on it to keep clear of. Nothing is assumed about their order,
    // so centred or left-aligned apps, a weather button on either side, or a mirrored taskbar all come out right.
    // For a taskbar down the side everything is turned: left and right here then mean up and down on the screen.
    struct Room
    {
        public Rectangle Strip, Apps, Weather, Clock; // Apps runs from the Start button to the last app; empty while unknown

        public bool IsUpright;

        static readonly string[] UprightNames = { "Top corner", "Above apps", "Below apps", "Above clock", "Below clock", "Bottom corner" };
        static readonly string[] Names = { "Left corner", "Left of apps", "Right of apps", "Left of clock", "Right of clock", "Right corner" };

        public string Name(Spot spot) { return (IsUpright ? UprightNames : Names)[(int)spot]; }

        public static Edge EdgeOf(Rectangle bar, Rectangle screen)
        {
            if (bar.Width >= bar.Height) return bar.Top + bar.Bottom < screen.Top + screen.Bottom ? Edge.Top : Edge.Bottom;
            return bar.Left + bar.Right < screen.Left + screen.Right ? Edge.Left : Edge.Right;
        }

        public static Rectangle Turn(Rectangle r) { return new Rectangle(r.Top, r.Left, r.Height, r.Width); }

        // Where a spot is, whether or not there is room. Null if what it refers to is not there.
        int? Aim(Spot spot, int width, int gap)
        {
            int x, direction;
            switch (spot)
            {
                case Spot.LeftCorner: x = Strip.Left + gap; direction = 1; break;
                case Spot.RightCorner: x = Strip.Right - gap - width; direction = -1; break;
                case Spot.LeftOfApps: if (Apps.IsEmpty) return null; x = Apps.Left - gap - width; direction = -1; break;
                case Spot.RightOfApps: if (Apps.IsEmpty) return null; x = Apps.Right + gap; direction = 1; break;
                case Spot.LeftOfClock: if (Clock.IsEmpty) return null; x = Clock.Left - gap / 2 - width; direction = -1; break;
                default: if (Clock.IsEmpty) return null; x = Clock.Right + gap; direction = 1; break;
            }
            // The weather button may take the place next to a corner, the apps or the clock: stand beside it instead.
            if (Overlaps(Weather, x, width, 0)) x = direction > 0 ? Weather.Right + gap : Weather.Left - gap - width;
            return x;
        }

        static bool Overlaps(Rectangle thing, int x, int width, int margin)
        {
            return !thing.IsEmpty && x < thing.Right + margin && x + width > thing.Left - margin;
        }

        // The widget's left edge in a spot, or null where it does not fit.
        public int? Place(Spot spot, int width, int gap)
        {
            int? x = Aim(spot, width, gap);
            if (!x.HasValue || x.Value < Strip.Left || x.Value + width > Strip.Right) return null;
            foreach (Rectangle thing in new[] { Apps, Weather, Clock })
                if (Overlaps(thing, x.Value, width, gap / 2)) return null;
            return x;
        }

        // The wanted spot, or the reachable one nearest to it. Null when the taskbar is full.
        public Spot? Nearest(Spot wanted, int width, int gap)
        {
            if (Place(wanted, width, gap).HasValue) return wanted;
            int aim = Aim(wanted, width, gap) ?? Strip.Left, best = int.MaxValue;
            Spot? nearest = null;
            for (int i = 0; i < Names.Length; i++)
            {
                int? x = Place((Spot)i, width, gap);
                if (!x.HasValue || Math.Abs(x.Value - aim) >= best) continue;
                best = Math.Abs(x.Value - aim);
                nearest = (Spot)i;
            }
            return nearest;
        }

        // The next reachable spot to one side, or null at the end. Two spots in the same place count as one.
        public Spot? Next(Spot from, int direction, int width, int gap)
        {
            int? here = Place(from, width, gap);
            if (!here.HasValue) return null;
            int best = int.MaxValue;
            Spot? next = null;
            for (int i = 0; i < Names.Length; i++)
            {
                int? x = Place((Spot)i, width, gap);
                int far = x.HasValue ? (x.Value - here.Value) * direction : 0;
                if (far <= gap || far >= best) continue;
                best = far;
                next = (Spot)i;
            }
            return next;
        }
    }
    // Keeps the place of the apps up to date, on a thread of its own so that a busy Explorer cannot hold up the widget.
    static class Bar
    {
        static readonly object gate = new object();
        static Rectangle apps, weather;
        static Thread thread;
        static AutomationElement frame;
        static IntPtr frameOf;
        public static volatile bool IsWatched; // no need to look while the widget is hidden
        public static Action Changed;          // called on the watching thread

        // False until the apps have been found, for a second and a half at most.
        public static bool Read(IntPtr taskbar, Native.RECT bar, out Room room)
        {
            if (thread == null)
            {
                asked = DateTime.UtcNow;
                thread = new Thread(Watch) { IsBackground = true, Name = "taskbar" };
                thread.SetApartmentState(ApartmentState.MTA);
                thread.Start();
            }
            Rectangle strip = Rectangle.FromLTRB(bar.Left, bar.Top, bar.Right, bar.Bottom);
            lock (gate) room = new Room { Strip = strip, Apps = apps, Weather = weather };
            Native.RECT tray;
            IntPtr clock = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            if (clock != IntPtr.Zero && Native.GetWindowRect(clock, out tray)) room.Clock = Rectangle.Intersect(Rectangle.FromLTRB(tray.Left, tray.Top, tray.Right, tray.Bottom), strip);
            // Anything read before the taskbar moved to another edge is not on it any more.
            room.Apps = Rectangle.Intersect(room.Apps, strip);
            room.Weather = Rectangle.Intersect(room.Weather, strip);
            room.IsUpright = strip.Height > strip.Width;
            if (room.IsUpright)
            {
                room.Strip = Room.Turn(room.Strip);
                room.Apps = Room.Turn(room.Apps);
                room.Weather = Room.Turn(room.Weather);
                room.Clock = Room.Turn(room.Clock);
            }
            return !room.Apps.IsEmpty || (DateTime.UtcNow - asked).TotalSeconds > 1.5;
        }
        static DateTime asked;

        static void Watch()
        {
            int before = int.MinValue, sinceLook = int.MaxValue / 2;
            var stripBefore = new Native.RECT();
            while (true)
            {
                Thread.Sleep(120);
                if (!IsWatched) { sinceLook = int.MaxValue / 2; continue; }
                sinceLook += 120;
                Native.RECT bar;
                IntPtr taskbar = Native.FindWindow("Shell_TrayWnd", null);
                if (taskbar == IntPtr.Zero || !Native.GetWindowRect(taskbar, out bar)) continue;

                // The taskbar's old, hidden Start button goes to its new place at once, ahead of the animation one sees.
                bool isUpright = bar.Bottom - bar.Top > bar.Right - bar.Left, isMoved = !bar.Equals(stripBefore);
                stripBefore = bar;
                int start = StartAt(taskbar, isUpright), twiceMiddle = bar.Left + bar.Right;
                if (isMoved || (start != before && before != int.MinValue))
                {
                    bool isCentred;
                    lock (gate) isCentred = !isMoved && !isUpright && !IsClassic(taskbar) && !apps.IsEmpty && Math.Abs(apps.Left + apps.Right - twiceMiddle) <= 4;
                    if (isCentred && start < twiceMiddle / 2) Put(Rectangle.FromLTRB(start, bar.Top, twiceMiddle - start, bar.Bottom), weather);
                    if (!apps.IsEmpty) Thread.Sleep(550); // then look, once everything has come to rest
                    sinceLook = int.MaxValue / 2;
                }
                before = start;
                // The Windows 10 taskbar gives no early sign of an app opening, so look at that one more often.
                if (sinceLook < (IsClassic(taskbar) ? 500 : 2000)) continue;
                sinceLook = 0;
                Look(taskbar, bar);
            }
        }

        static int StartAt(IntPtr taskbar, bool isUpright)
        {
            Native.RECT r;
            IntPtr start = Native.FindWindowEx(taskbar, IntPtr.Zero, "Start", null);
            return start != IntPtr.Zero && Native.GetWindowRect(start, out r) ? (isUpright ? r.Top : r.Left) : 0;
        }

        // Windows 10 draws its taskbar with ordinary windows. Windows 11 still has them, but hidden behind its own drawing.
        static bool IsClassic(IntPtr taskbar)
        {
            IntPtr start = Native.FindWindowEx(taskbar, IntPtr.Zero, "Start", null), list = TaskList(taskbar);
            return start != IntPtr.Zero && Native.IsWindowVisible(start) && list != IntPtr.Zero && Native.IsWindowVisible(list);
        }

        static IntPtr TaskList(IntPtr taskbar)
        {
            IntPtr band = Native.FindWindowEx(taskbar, IntPtr.Zero, "ReBarWindow32", null);
            IntPtr holder = band == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowEx(band, IntPtr.Zero, "MSTaskSwWClass", null);
            return holder == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowEx(holder, IntPtr.Zero, "MSTaskListWClass", null);
        }

        static CacheRequest AskForPlaces()
        {
            var ask = new CacheRequest { TreeScope = TreeScope.Element, AutomationElementMode = AutomationElementMode.None };
            ask.Add(AutomationElement.BoundingRectangleProperty);
            ask.Add(AutomationElement.AutomationIdProperty);
            return ask;
        }

        static void LookAtClassic(IntPtr taskbar)
        {
            Rectangle all = Rectangle.Empty, side = Rectangle.Empty, tray = Rectangle.Empty;
            var others = new System.Collections.Generic.List<Rectangle>();
            IntPtr band = Native.FindWindowEx(taskbar, IntPtr.Zero, "ReBarWindow32", null);
            foreach (IntPtr parent in new[] { taskbar, band })
                for (IntPtr part = Native.FindWindowEx(parent, IntPtr.Zero, null, null); part != IntPtr.Zero; part = Native.FindWindowEx(parent, part, null, null))
                {
                    Native.RECT r;
                    if (part == band || !Native.IsWindowVisible(part) || !Native.GetWindowRect(part, out r) || r.Right - r.Left < 2 || r.Bottom - r.Top < 2) continue;
                    var name = new System.Text.StringBuilder(64);
                    Native.GetClassName(part, name, name.Capacity);
                    var box = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                    if (name.ToString() == "MSTaskSwWClass") continue; // all the room there is for apps, taken or not
                    if (name.ToString() == "TrayNotifyWnd") tray = box;
                    else if (name.ToString() == "Start") all = Join(all, box);
                    else others.Add(box); // search, task view, news, toolbars
                }
            AutomationElement list = AutomationElement.FromHandle(TaskList(taskbar)); // before asking for places only: those cannot be searched
            using (AskForPlaces().Activate())
                foreach (AutomationElement button in list.FindAll(TreeScope.Children, Condition.TrueCondition))
                    all = Join(all, BoxOf(button));
            // Search and task view lie among the apps; news and toolbars usually beside the clock.
            foreach (Rectangle box in others)
                if (!tray.IsEmpty && Distance(box, tray) < Distance(box, all)) side = Join(side, box); else all = Join(all, box);
            if (!all.IsEmpty) Put(all, side);
        }

        static Rectangle Join(Rectangle a, Rectangle b) { return a.IsEmpty ? b : b.IsEmpty ? a : Rectangle.Union(a, b); }

        static int Distance(Rectangle a, Rectangle b)
        {
            return Math.Max(0, Math.Max(a.Left - b.Right, b.Left - a.Right)) + Math.Max(0, Math.Max(a.Top - b.Bottom, b.Top - a.Bottom));
        }

        static void Look(IntPtr taskbar, Native.RECT bar)
        {
            try
            {
                if (IsClassic(taskbar)) { LookAtClassic(taskbar); return; }
                if (frame == null || frameOf != taskbar)
                {
                    frame = AutomationElement.FromHandle(taskbar).FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "TaskbarFrame"));
                    frameOf = taskbar;
                    if (frame == null) return;
                }
                Rectangle all = Rectangle.Empty, side = Rectangle.Empty;
                using (AskForPlaces().Activate())
                {
                    foreach (AutomationElement button in frame.FindAll(TreeScope.Children, Condition.TrueCondition))
                    {
                        Rectangle box = BoxOf(button);
                        if (box.IsEmpty) continue;
                        if (button.Cached.AutomationId == "SystemTrayIcon") continue; // Windows lists the icons by the clock here at times
                        if (button.Cached.AutomationId == "WidgetsButton") side = box;
                        else all = all.IsEmpty ? box : Rectangle.Union(all, box);
                    }
                }
                if (!all.IsEmpty) Put(all, side);
            }
            catch (ElementNotAvailableException) { frame = null; } // Explorer restarted
            catch (InvalidOperationException) { frame = null; }
            catch (TimeoutException) { }
            catch (COMException) { frame = null; }
        }

        static Rectangle BoxOf(AutomationElement thing)
        {
            System.Windows.Rect r = thing.Cached.BoundingRectangle;
            return r.IsEmpty || r.Width < 1 || r.Height < 1 ? Rectangle.Empty
                : Rectangle.FromLTRB((int)r.Left, (int)r.Top, (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom));
        }

        static void Put(Rectangle newApps, Rectangle newWeather)
        {
            lock (gate)
            {
                if (IsSame(newApps, apps) && IsSame(newWeather, weather)) return;
                apps = newApps;
                weather = newWeather;
            }
            if (Changed != null) Changed();
        }

        static bool IsSame(Rectangle a, Rectangle b) // a pixel or two is rounding, not a move
        {
            return Math.Abs(a.Left - b.Left) <= 2 && Math.Abs(a.Right - b.Right) <= 2 && Math.Abs(a.Top - b.Top) <= 2 && Math.Abs(a.Bottom - b.Bottom) <= 2;
        }
    }
}
