// Claude usage widget for the taskbar of Windows 11 and Windows 10.
//
//   UsageTaskbar.exe --push    reads usage JSON on stdin, stores it, and starts the widget if needed
//   UsageTaskbar.exe           runs the widget: hidden until Claude Desktop runs, hidden again when it quits
//
// Windows starts it at sign-in (HKCU\...\Run, value ClaudeUsageTaskbar), so it is there before Claude is.
//
// Where the numbers come from:
//   1. the Claude mod next to it, while a Code session is open;
//   2. otherwise, if the user signed in from the widget's menu, Claude Code itself, asked over its SDK control
//      channel. No prompt is sent, so it uses none of the limits. That request is marked experimental by Anthropic.
// The widget makes no network requests and never opens the sign-in that Claude Code stores.
// Build: see build.ps1 (uses the C# 5 compiler that ships with Windows).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Claude usage taskbar widget")]
[assembly: System.Reflection.AssemblyVersion("1.1.1.0")]

namespace UsageTaskbar
{
    static class Program
    {
        const string MutexName = @"Local\ClaudeUsageTaskbarWidget";

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--push") return Push();

            bool isFirst;
            using (var mutex = new Mutex(true, MutexName, out isFirst))
            {
                if (!isFirst) return 0;
                try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new WidgetForm());
                GC.KeepAlive(mutex);
            }
            return 0;
        }

        static int Push()
        {
            string json;
            using (var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
                json = reader.ReadToEnd();

            // An empty reading only says that the session is there.
            if (Usage.Parse(json) != null) Store.Write(Store.UsageFile, json);
            else if (json.Trim() != "{}") return 2;
            Claude.AddSession();

            Mutex existing;
            if (Mutex.TryOpenExisting(MutexName, out existing)) { existing.Dispose(); return 0; }

            // Through Explorer, as a double-click would: a program started from here would be closed along with Claude.
            string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, "\"" + Application.ExecutablePath + "\"") { UseShellExecute = true }).Dispose();
            return 0;
        }
    }

    static class Store
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "usage-taskbar");
        public static readonly string UsageFile = Path.Combine(Folder, "usage.json");
        public static readonly string ClosedFile = Path.Combine(Folder, "closed.txt");
        public static readonly string SideFile = Path.Combine(Folder, "side.txt");
        public static readonly string StyleFile = Path.Combine(Folder, "style.txt");
        public static readonly string ColorFile = Path.Combine(Folder, "color.txt");
        public static readonly string ViewFile = Path.Combine(Folder, "view.txt");
        public static readonly string RemindFile = Path.Combine(Folder, "remind.txt");
        public static readonly string HistoryFile = Path.Combine(Folder, "history.csv");
        public static readonly string SessionsFile = Path.Combine(Folder, "sessions.txt");
        public static readonly string PausedFile = Path.Combine(Folder, "paused.txt");

        public static string Read(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream)) return reader.ReadToEnd().Trim();
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        // Several Claude sessions may push at once, so write aside and swap into place.
        public static void Write(string path, string text)
        {
            Directory.CreateDirectory(Folder);
            string temp = path + "." + Process.GetCurrentProcess().Id + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
                    return;
                }
                catch (IOException)
                {
                    if (attempt == 4) { File.Delete(temp); return; }
                    Thread.Sleep(40);
                }
            }
        }
    }

    // Whether Claude is there to show the limits of: Claude Desktop, or a Claude Code session in any terminal.
    static class Claude
    {
        // When the oldest of them started, or 0 when none is running.
        public static long StartedAt()
        {
            long desktop = DesktopStartedAt(), session = 0;
            foreach (string line in Sessions())
            {
                long started = long.Parse(line.Split('|')[1]);
                if (session == 0 || started < session) session = started;
            }
            return desktop == 0 ? session : session == 0 ? desktop : Math.Min(desktop, session);
        }

        // Claude Code sessions are also called claude.exe, so the path has to tell them apart.
        static long DesktopStartedAt()
        {
            long oldest = 0;
            foreach (var process in Process.GetProcessesByName("claude"))
            {
                using (process)
                {
                    try
                    {
                        string path = Native.PathOf(process);
                        if (path == null) continue;
                        bool isDesktop = path.IndexOf(@"\WindowsApps\Claude_", StringComparison.OrdinalIgnoreCase) >= 0
                            || path.IndexOf(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!isDesktop) continue;
                        long started = process.StartTime.ToUniversalTime().Ticks;
                        if (oldest == 0 || started < oldest) oldest = started;
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            }
            return oldest;
        }

        // The sessions still running, each as "process id|start time|program". The add-on in a session reports it, which
        // works however Claude Code was installed; its programs have different names and places.
        public static List<string> Sessions()
        {
            var alive = new List<string>();
            foreach (string line in (Store.Read(Store.SessionsFile) ?? "").Split('\n'))
            {
                string[] parts = line.Trim().Split('|');
                int id;
                long started;
                if (parts.Length != 3 || !int.TryParse(parts[0], out id) || !long.TryParse(parts[1], out started)) continue;
                try
                {
                    // A number can be given to another process later, so the start time has to fit too.
                    using (Process process = Process.GetProcessById(id))
                        if (process.StartTime.ToUniversalTime().Ticks == started) alive.Add(line.Trim());
                }
                catch (ArgumentException) { } // it has ended
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return alive;
        }

        // Called in the process that the add-on starts: the session is the one that started it.
        public static void AddSession()
        {
            try
            {
                var about = new IntPtr[6];
                int length;
                if (Native.NtQueryInformationProcess(Process.GetCurrentProcess().Handle, 0, about, about.Length * IntPtr.Size, out length) != 0) return;
                using (Process session = Process.GetProcessById(about[5].ToInt32()))
                {
                    string path = Native.PathOf(session);
                    if (path == null) return;
                    string line = session.Id + "|" + session.StartTime.ToUniversalTime().Ticks + "|" + path;
                    List<string> alive = Sessions();
                    if (alive.Contains(line)) return;
                    alive.Add(line);
                    Store.Write(Store.SessionsFile, string.Join("\n", alive.ToArray()));
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    // Any Claude Code on this PC: from Claude Desktop or installed for the terminal. Signed in for the widget alone, or else
    // with the sign-in that Claude Code itself has, which the widget uses but never changes.
    static class ClaudeCode
    {
        static readonly string ConfigFolder = Path.Combine(Store.Folder, "claude-code");

        static readonly string SharedFolder = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        static DateTime sharedFailedAt;

        // With a sign-in of its own.
        public static bool IsSignedIn { get { return File.Exists(Path.Combine(ConfigFolder, ".credentials.json")); } }

        // Claude Code keeps other things in that file as well, so only trying tells whether it is signed in.
        static bool MayShare { get { return !IsPaused && File.Exists(Path.Combine(SharedFolder, ".credentials.json")); } }
        public static bool IsSharing { get; private set; } // the last try worked
        public static bool CanAsk { get { return IsSignedIn || (MayShare && DateTime.UtcNow - sharedFailedAt > TimeSpan.FromMinutes(10)); } }

        // The user does not want Claude Code's own sign-in to be used.
        public static bool IsPaused
        {
            get { return Store.Read(Store.PausedFile) == "1"; }
            set
            {
                Store.Write(Store.PausedFile, value ? "1" : "");
                IsSharing = false;
                sharedFailedAt = DateTime.MinValue;
            }
        }

        static string FindExe()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var places = new List<string>(Below(Path.Combine(local, "Claude-Data"), "*"));
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude")); // other ways to install Claude Desktop
            foreach (string package in Below(Path.Combine(local, "Packages"), "Claude_*")) places.Add(Path.Combine(package, "LocalCache", "Roaming", "Claude"));

            var found = new List<string>();
            foreach (string line in Claude.Sessions()) found.Add(line.Split('|')[2]); // whatever runs the sessions open now
            found.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"));
            foreach (string folder in Paths()) found.Add(Path.Combine(folder, "claude.exe"));
            foreach (string place in places)
                foreach (string version in Below(Path.Combine(place, "claude-code"), "*"))
                {
                    var folders = new List<string>(Below(version, "*"));
                    folders.Add(version);
                    foreach (string folder in folders)
                    {
                        found.Add(Path.Combine(folder, "claude.exe"));
                    }
                }

            string newest = null;
            var newestTime = DateTime.MinValue;
            foreach (string exe in found)
            {
                if (!string.Equals(Path.GetFileName(exe), "claude.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exe)) continue;
                if (File.GetLastWriteTimeUtc(exe) <= newestTime) continue;
                newest = exe;
                newestTime = File.GetLastWriteTimeUtc(exe);
            }
            if (newest != null) return newest;
            foreach (string folder in Paths()) // installed with npm: a small script that starts it
                if (File.Exists(Path.Combine(folder, "claude.cmd"))) return Path.Combine(folder, "claude.cmd");
            return null;
        }

        static IEnumerable<string> Paths()
        {
            var folders = new List<string>();
            foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
                if (folder.Trim().Length > 0 && folder.IndexOfAny(Path.GetInvalidPathChars()) < 0) folders.Add(folder.Trim());
            folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
            return folders;
        }

        static string[] Below(string folder, string pattern)
        {
            try { return Directory.Exists(folder) ? Directory.GetDirectories(folder, pattern) : new string[0]; }
            catch (IOException) { return new string[0]; }
            catch (UnauthorizedAccessException) { return new string[0]; }
        }

        static ProcessStartInfo Command(string arguments, bool isShared)
        {
            string exe = FindExe();
            if (exe == null) return null;
            Directory.CreateDirectory(ConfigFolder);
            var info = new ProcessStartInfo(exe, arguments) { UseShellExecute = false, WorkingDirectory = Store.Folder };
            if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                info.Arguments = "/d /s /c \"\"" + exe + "\" " + arguments + "\"";
            }
            var inherited = new List<string>();
            foreach (string name in info.EnvironmentVariables.Keys)
                if (name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("anthropic", StringComparison.OrdinalIgnoreCase)) inherited.Add(name);
            foreach (string name in inherited) info.EnvironmentVariables.Remove(name);
            if (!isShared) info.EnvironmentVariables["CLAUDE_CONFIG_DIR"] = ConfigFolder;
            else if (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") != null) info.EnvironmentVariables["CLAUDE_CONFIG_DIR"] = SharedFolder;
            info.EnvironmentVariables["USAGE_TASKBAR_ASKING"] = "1"; // tells our add-on that this is not a session of the user's
            return info;
        }

        // Opens Claude Code's own sign-in in a console window; the widget only learns that it finished.
        public static Process StartSignIn()
        {
            ProcessStartInfo info = Command("auth login --claudeai", false);
            return info == null ? null : Process.Start(info);
        }

        public static void SignOut()
        {
            ProcessStartInfo info = Command("auth logout", false);
            if (info == null) return;
            info.CreateNoWindow = true;
            Process.Start(info).Dispose();
        }

        // The limits as usage.json holds them, or null. Takes a second or so: call it off the UI thread.
        public static string ReadUsage()
        {
            if (IsSignedIn) { IsSharing = false; return ReadUsage(false); }
            string json = ReadUsage(true);
            IsSharing = json != null;
            sharedFailedAt = json != null ? DateTime.MinValue : DateTime.UtcNow;
            return json;
        }

        static string ReadUsage(bool isShared)
        {
            ProcessStartInfo info = Command("-p --input-format stream-json --output-format stream-json --verbose"
                + " --no-session-persistence --strict-mcp-config --setting-sources \"\"", isShared);
            if (info == null) return null;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = info.RedirectStandardOutput = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            using (Process process = Process.Start(info))
            using (new System.Threading.Timer(delegate { Stop(process); }, null, 30000, Timeout.Infinite))
            {
                try
                {
                    byte[] request = Encoding.ASCII.GetBytes(
                        "{\"type\":\"control_request\",\"request_id\":\"start\",\"request\":{\"subtype\":\"initialize\"}}\n"
                        + "{\"type\":\"control_request\",\"request_id\":\"usage\",\"request\":{\"subtype\":\"get_usage\",\"skip_behaviors\":true}}\n");
                    process.StandardInput.BaseStream.Write(request, 0, request.Length);
                    process.StandardInput.BaseStream.Flush();
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                        if (line.Contains("\"control_response\"") && line.Contains("\"request_id\":\"usage\"")) return Usage.FromClaudeCode(line);
                    return null;
                }
                catch (IOException) { return null; }
                finally
                {
                    try { process.StandardInput.Close(); } // ends it also when a script stands in between
                    catch (IOException) { }
                    Stop(process);
                }
            }
        }

        static void Stop(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    class Limit
    {
        public string Label;
        public double Percent;
        public DateTime? ResetsAt; // UTC

        public bool HasReset { get { return ResetsAt.HasValue && ResetsAt.Value <= DateTime.UtcNow; } }

        public bool IsUsedUp { get { return !HasReset && ResetsAt.HasValue && Math.Round(Percent) >= 100; } }

        // For the countdown: to the second in the last hour.
        public string Countdown()
        {
            TimeSpan left = ResetsAt.Value - DateTime.UtcNow;
            return left.TotalHours >= 1 ? TimeLeft() : string.Format("{0}:{1:00}", Math.Max(0, (int)left.TotalMinutes), Math.Max(0, left.Seconds));
        }

        public string TimeLeft()
        {
            if (!ResetsAt.HasValue) return "";
            TimeSpan left = ResetsAt.Value - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) return "reset";
            if (left.TotalDays >= 1) return string.Format("{0}d {1}h", (int)left.TotalDays, left.Hours);
            if (left.TotalHours >= 1) return string.Format("{0}h {1}m", (int)left.TotalHours, left.Minutes);
            return Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)) + "m";
        }
    }

    class Usage
    {
        public Limit FiveHour, Weekly;
        public List<Limit> Others = new List<Limit>();
        public DateTime UpdatedAt; // UTC

        // The used-up limit that keeps the user waiting, which is the one that resets last; null while Claude can be used.
        public Limit Blocking
        {
            get
            {
                Limit last = null;
                foreach (Limit limit in new[] { FiveHour, Weekly })
                    if (limit != null && limit.IsUsedUp && (last == null || limit.ResetsAt > last.ResetsAt)) last = limit;
                return last;
            }
        }

        public bool HasResetSince { get { return (FiveHour != null && FiveHour.HasReset) || (Weekly != null && Weekly.HasReset); } }

        public bool IsOwn;         // read by the widget itself rather than pushed by the mod

        public static Usage Parse(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var root = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
                if (root == null) return null;
                var usage = new Usage();
                usage.UpdatedAt = ParseTime(Get(root, "updatedAt")) ?? DateTime.MinValue;
                usage.IsOwn = (Get(root, "source") as string) == "widget";
                usage.FiveHour = ParseLimit(Get(root, "fiveHour"), "5-hour limit");
                usage.Weekly = ParseLimit(Get(root, "weekly"), "Weekly limit");
                var others = Get(root, "others") as object[];
                if (others != null)
                    foreach (object item in others)
                    {
                        Limit limit = ParseLimit(item, "Other limit");
                        if (limit != null) usage.Others.Add(limit);
                    }
                return usage.FiveHour == null && usage.Weekly == null ? null : usage;
            }
            catch (ArgumentException) { return null; }
            catch (FormatException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        // Turns Claude Code's get_usage reply into the JSON that Parse reads, or null when it holds no limits.
        public static string FromClaudeCode(string reply)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            object at;
            try { at = json.DeserializeObject(reply); }
            catch (ArgumentException) { return null; }
            foreach (string key in new[] { "response", "response", "rate_limits" })
            {
                var map = at as Dictionary<string, object>;
                at = map == null ? null : Get(map, key);
            }
            var limits = at as Dictionary<string, object>;
            if (limits == null) return null;

            var others = new List<object>();
            var models = Get(limits, "model_scoped") as object[];
            if (models != null)
                foreach (object item in models)
                {
                    var model = item as Dictionary<string, object>;
                    object limit = model == null ? null : FromWindow(model, "Weekly \u00b7 " + Get(model, "display_name"));
                    if (limit != null) others.Add(limit);
                }
            string result = json.Serialize(new Dictionary<string, object> {
                { "updatedAt", DateTime.UtcNow.ToString("o") },
                { "source", "widget" },
                { "fiveHour", FromWindow(Get(limits, "five_hour"), "5-hour limit") },
                { "weekly", FromWindow(Get(limits, "seven_day"), "Weekly \u00b7 all models") },
                { "others", others } });
            return Parse(result) == null ? null : result;
        }

        static object FromWindow(object value, string label)
        {
            var map = value as Dictionary<string, object>;
            if (map == null || Get(map, "utilization") == null) return null;
            return new Dictionary<string, object> {
                { "label", label }, { "percent", Get(map, "utilization") }, { "resetsAt", Get(map, "resets_at") } };
        }

        static object Get(Dictionary<string, object> map, string key)
        {
            object value;
            return map.TryGetValue(key, out value) ? value : null;
        }

        static Limit ParseLimit(object value, string fallbackLabel)
        {
            var map = value as Dictionary<string, object>;
            if (map == null || Get(map, "percent") == null) return null;
            return new Limit
            {
                Label = (Get(map, "label") as string) ?? fallbackLabel,
                Percent = Convert.ToDouble(Get(map, "percent"), CultureInfo.InvariantCulture),
                ResetsAt = ParseTime(Get(map, "resetsAt"))
            };
        }

        static DateTime? ParseTime(object value)
        {
            DateTime time;
            return DateTime.TryParse(value as string, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time) ? time : (DateTime?)null;
        }
    }

    class WidgetForm : Form
    {
        // Sizes in 96-dpi units; scaled to the taskbar's monitor when drawn.
        const int WidgetHeight = 40, EdgeGap = 10;
        static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);
        static readonly TimeSpan AskAfter = TimeSpan.FromSeconds(90);
        static readonly TimeSpan ModGrace = TimeSpan.FromSeconds(15); // the mod also runs every 90 seconds: let it go first

        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly System.Windows.Forms.Timer hoverDelay = new System.Windows.Forms.Timer { Interval = 200 };
        readonly Native.WinEventProc onForeground; // kept in a field so it is not collected while hooked
        readonly IntPtr foregroundHook;
        readonly System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer { Interval = 10 };
        readonly Stopwatch guarding = new Stopwatch();
        Usage usage;
        string lastDrawn, cardKey;
        Flyout card, menu;
        Rectangle taskbarBounds, widgetBounds; // the form's own Bounds miss moves made while drawing
        float scale = 1;
        bool isShown, isHovered, isCovered;
        Spot spot;         // where the user wants it; it may stand elsewhere while there is no room
        Room room;
        Edge edge;
        readonly Glide along = new Glide(float.NaN); // where the widget begins, along the taskbar
        readonly Action slide;
        int acrossAt; // and where across it
        Point panelsAt; // where the open panels hang; they stay there while the widget moves
        readonly Wheel wheel;
        readonly System.Windows.Forms.Timer coverWatch = new System.Windows.Forms.Timer { Interval = 250 };
        int ticks;
        long claude; // when the running Claude Desktop started; 0 while it is not running
        DateTime askedAt;
        volatile bool isAsking, hasAskFailed;
        readonly System.Windows.Forms.Timer menuWatch = new System.Windows.Forms.Timer { Interval = 50 };
        IntPtr frontAtOpen;
        bool isPlacing;
        readonly Stopwatch sinceMenuClosed = new Stopwatch();
        bool isClosingClick; // the press found the menu open, so the release must not open it again
        bool isCardMuted;    // the menu was clicked shut: no card until the mouse comes back

        public WidgetForm()
        {
            Text = "Claude usage";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            string saved = Store.Read(Store.SideFile);
            if (saved == "right") spot = Spot.LeftOfClock; // from before there were more than two
            else if (!Enum.TryParse(saved, out spot) || !Enum.IsDefined(typeof(Spot), spot)) spot = Spot.LeftCorner;
            slide = Slide;
            wheel = new Wheel(this, delegate(int direction)
            {
                Spot? next = room.Next(Standing, direction, LengthNow, GapNow);
                if (next.HasValue) MoveTo(next.Value);
            });
            MouseWheel += delegate(object sender, MouseEventArgs e) { wheel.Turn(e.Delta, widgetBounds); };
            Bar.Changed = delegate { try { BeginInvoke((MethodInvoker)Tick); } catch (InvalidOperationException) { } }; // closing
            Pulse.Ui = this;

            // The widget never takes focus, so Windows does not tell its menu about clicks elsewhere: watch for them.
            menuWatch.Tick += delegate
            {
                if (menu == null || !menu.IsOpen) { menuWatch.Stop(); return; }
                IntPtr front = Native.GetForegroundWindow();
                if (front == menu.Handle) frontAtOpen = front;
                bool isElsewhere = front != IntPtr.Zero && front != frontAtOpen && front != Handle;
                bool isPressed = WasPressed();
                Point at = Cursor.Position;
                // A press on the widget is its own click, which closes the menu; a colour drag may wander off the menu.
                bool isOutside = !menu.IsDragging && !menu.Bounds.Contains(at) && !widgetBounds.Contains(at);
                if (!isElsewhere && !(isPressed && isOutside)) return;
                sinceMenuClosed.Restart();
                menu.Collapse();
            };
            View.Changed += delegate { Tick(); if (card != null) card.SetRows(CardRows()); };
            hoverDelay.Tick += delegate { hoverDelay.Stop(); if (isHovered && !isCardMuted) ShowCard(); };

            MouseEnter += delegate { isHovered = true; isCardMuted = false; hoverDelay.Start(); Tick(); };
            MouseLeave += delegate
            {
                isHovered = false;
                hoverDelay.Stop();
                if (card != null && (menu == null || !menu.IsOpen)) card.Collapse(); // the card stays while the menu is open
                Tick();
            };
            // A click can hand focus around and so close the menu before the button is up again. What counts is whether
            // the menu was open when the button went down.
            MouseDown += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) isClosingClick = (menu != null && menu.IsOpen) || (sinceMenuClosed.IsRunning && sinceMenuClosed.ElapsedMilliseconds < 200);
            };
            MouseUp += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                if (!isClosingClick) { isCardMuted = false; OpenMenu(); return; }
                isCardMuted = true;
                hoverDelay.Stop();
                if (menu != null) menu.Collapse();
                if (card != null) card.Collapse();
            };

            // Clicking the taskbar or showing the desktop raises the taskbar above the widget, a moment after the
            // switch is announced. So look again every few milliseconds for half a second and go straight back on top.
            onForeground = delegate { if (IsHandleCreated) BeginInvoke((MethodInvoker)delegate { Tick(); StartGuard(); }); };
            foregroundHook = Native.SetWinEventHook(3, 3, IntPtr.Zero, onForeground, 0, 0, 0);
            guard.Tick += delegate
            {
                CheckCover();
                if (IsUnderTaskbar()) GoOnTop();
                if (guarding.ElapsedMilliseconds > 600) StopGuard();
            };

            // Nothing announces a window coming to cover the taskbar, or leaving it, when the active window stays the same.
            coverWatch.Tick += delegate { CheckCover(); };
            coverWatch.Start();

            timer.Tick += delegate
            {
                if (++ticks % 2 == 0)
                {
                    long before = claude;
                    claude = Claude.StartedAt();
                    if (claude != before) askedAt = DateTime.MinValue; // Claude just opened: get fresh numbers now
                }
                Tick();
                AskIfNeeded();
                Reminder.Check();
            };
            claude = Claude.StartedAt();
            timer.Start();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x00080000 | 0x08000000 | 0x00000080 | 0x00000008; // LAYERED, NOACTIVATE, TOOLWINDOW, TOPMOST
                return p;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; } // clicking the widget never takes focus
            base.WndProc(ref m);
        }

        protected override void OnShown(EventArgs e) { base.OnShown(e); isShown = true; Tick(); }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            coverWatch.Stop();
            wheel.Dispose();
            if (foregroundHook != IntPtr.Zero) Native.UnhookWinEvent(foregroundHook);
            base.OnFormClosed(e);
        }

        void StartGuard()
        {
            guarding.Restart();
            if (guard.Enabled) return;
            Native.timeBeginPeriod(1);
            guard.Start();
        }

        void StopGuard()
        {
            guard.Stop();
            Native.timeEndPeriod(1);
        }

        bool IsUnderTaskbar()
        {
            if (!Native.IsWindowVisible(Handle)) return false;
            IntPtr taskbar = Native.FindWindow("Shell_TrayWnd", null);
            for (IntPtr above = Native.GetWindow(Handle, 3); above != IntPtr.Zero; above = Native.GetWindow(above, 3)) // 3: the next one up
                if (above == taskbar) return true;
            return false;
        }

        // Above the taskbar, with the menu and the card above the widget.
        void GoOnTop()
        {
            const uint stay = 0x0001 | 0x0002 | 0x0010 | 0x0040; // keep size and place, do not activate, show
            IntPtr above = new IntPtr(-1);
            foreach (Flyout panel in new[] { menu, card })
            {
                if (panel == null) continue;
                Native.SetWindowPos(panel.Handle, above, 0, 0, 0, 0, stay);
                above = panel.Handle;
            }
            Native.SetWindowPos(Handle, above, 0, 0, 0, 0, stay);
        }

        static bool WasPressed() // now, or since the last time this was asked
        {
            bool isPressed = false;
            foreach (int button in new[] { 1, 2, 4 }) isPressed |= Native.GetAsyncKeyState(button) != 0;
            return isPressed;
        }

        int PanelGap { get { return (int)Math.Round(Flyout.Gap * scale); } }

        // Decides where panels hang as the first of them opens: centred on the widget, and kept inside the screen.
        void HangPanels(int menuHeight, int cardHeight)
        {
            Rectangle screen = Screen.FromHandle(Handle).Bounds;
            int margin = PanelGap, width = Flyout.WidthAt(scale), middle = (int)along.Target + LengthNow / 2;
            if (room.IsUpright)
            {
                int top = middle - menuHeight / 2;
                top = Math.Min(top, screen.Bottom - margin - menuHeight);
                panelsAt = new Point(edge == Edge.Left ? taskbarBounds.Right + margin : taskbarBounds.Left - margin, Math.Max(top, screen.Top + 2 * margin + cardHeight));
            }
            else
            {
                int left = Math.Max(screen.Left + margin, Math.Min(middle - width / 2, screen.Right - margin - width));
                panelsAt = new Point(left, edge == Edge.Bottom ? taskbarBounds.Top - margin : taskbarBounds.Bottom + margin);
            }
        }

        int LowestPanelEdge { get { return Screen.FromHandle(Handle).Bounds.Bottom - PanelGap; } }

        // The card rests next to the widget, or beyond the menu, which carries it along as it opens and closes.
        void PlaceCard()
        {
            if (isPlacing) return;
            isPlacing = true;
            try
            {
                MakeRoom();
                if (card != null) PlaceCardNow();
            }
            finally { isPlacing = false; }
        }

        // On a low screen an unfolded menu may leave no place for the card, which then waits until there is.
        void MakeRoom()
        {
            if (menu == null || !menu.IsOpen) return;
            int height = Flyout.HeightFor(CardRows(), scale), free = Screen.FromHandle(Handle).Bounds.Height - (room.IsUpright ? 0 : taskbarBounds.Height) - 3 * PanelGap;
            bool hasRoom = menu.RestingHeight + height <= free;
            if (!hasRoom && card != null) card.Collapse();
            else if (hasRoom && (card == null || !card.IsOpen)) ShowCard();
        }

        void PlaceCardNow()
        {
            Point at = panelsAt;
            int gap = PanelGap;
            float part = menu == null ? 0 : menu.Openness;
            if (edge == Edge.Bottom && menu != null) at.Y = menu.Area.Top - (int)Math.Round(gap * part);
            if (edge == Edge.Top && menu != null) at.Y = menu.Area.Bottom + (int)Math.Round(gap * part);
            if (room.IsUpright)
            {
                Rectangle screen = Screen.FromHandle(Handle).Bounds;
                int height = card.FullHeight, alone = (int)along.Target + (LengthNow - height) / 2;
                alone = Math.Max(screen.Top + gap, Math.Min(alone, screen.Bottom - gap - height));
                at.Y = menu == null ? alone : (int)Math.Round(alone + (menu.Area.Top - gap - height - alone) * part);
            }
            card.Place(edge, at, LowestPanelEdge);
        }

        void ShowCard()
        {
            cardKey = CardKey();
            if (card == null)
            {
                var opened = new Flyout(false, scale, CardRows());
                opened.FormClosed += delegate { if (card == opened) card = null; };
                card = opened;
                if (menu == null) HangPanels(0, card.FullHeight);
                PlaceCard();
            }
            else card.SetRows(CardRows());
            card.Expand();
        }

        void OpenMenu()
        {
            hoverDelay.Stop();
            if (menu == null)
            {
                var opened = new Flyout(true, scale, MenuRows());
                opened.Moved = PlaceCard;
                opened.Wheeled = delegate(int delta) { wheel.Turn(delta, Rectangle.Empty); };
                opened.Collapsing = delegate { if (card != null && !isHovered) card.Collapse(); };
                opened.FormClosed += delegate
                {
                    if (menu == opened) menu = null;
                    PlaceCard();
                    BeginInvoke((MethodInvoker)Tick);
                };
                HangPanels(opened.FullHeight, Flyout.HeightFor(CardRows(), scale));
                menu = opened;
                menu.Place(edge, panelsAt, LowestPanelEdge);
            }
            else menu.SetRows(MenuRows());
            ShowCard();
            menu.Expand();
            GoOnTop();
            Native.SetForegroundWindow(menu.Handle); // lets Esc and the arrow keys work
            frontAtOpen = Native.GetForegroundWindow();
            WasPressed(); // forget the click that opened it
            menuWatch.Start();
        }

        List<Row> MenuRows()
        {
            var rows = new List<Row>();
            Limit blocking = usage == null ? null : usage.Blocking;
            if (blocking != null)
                rows.Add(new Row { Type = Row.Kind.Command, Glyph = "\uEA8F", Text = "Remind me when it resets", KeepsOpen = true, IsChecked = Reminder.IsSetFor(blocking),
                    Run = delegate { Reminder.Toggle(blocking); menu.SetRows(MenuRows()); } });
            rows.Add(Row.Command("\uE8A7", "Open usage page", OpenUsagePage));
            Row chats = Row.Command("\uE895", ClaudeCode.IsSignedIn && hasAskFailed ? "Sign in again for chat updates" : "Keep updated during chats", ToggleChats);
            chats.IsChecked = IsKeptUpdated;
            rows.Add(chats);
            rows.Add(new Row { Type = Row.Kind.Command, Glyph = "\uE81C", Text = "Usage history", Unfolds = Row.Kind.History });
            rows.Add(Row.Of(Row.Kind.History)); // unfolds from it
            rows.Add(new Row { Type = Row.Kind.Command, Glyph = "\uE9E9", Text = "Customise widget", Unfolds = Row.Kind.Options });
            rows.Add(Row.Of(Row.Kind.Options)); // likewise
            rows.Add(Row.Of(Row.Kind.Separator));
            Spot here = Standing;
            Spot? before = room.Next(here, -1, LengthNow, GapNow), after = room.Next(here, 1, LengthNow, GapNow);
            rows.Add(new Row { Type = Row.Kind.Position, Text = room.Name(here), IsUpright = room.IsUpright,
                Previous = before.HasValue ? delegate { MoveTo(before.Value); } : (Action)null,
                Next = after.HasValue ? delegate { MoveTo(after.Value); } : (Action)null });
            rows.Add(Row.Of(Row.Kind.Styles));
            rows.Add(new Row { Type = Row.Kind.Hint, Text = "Windows transparency is off", Run = OpenTransparencySetting }); // only while that blocks Frosted
            rows.Add(Row.Of(Row.Kind.Swatches)); // unfolds under Solid
            rows.Add(Row.Of(Row.Kind.Wheel));    // unfolds from the last swatch
            rows.Add(Row.Of(Row.Kind.Separator));
            rows.Add(Row.Command("\uE711", "Close until Claude restarts", delegate
            {
                Store.Write(Store.ClosedFile, claude.ToString());
                Tick();
            }));
            return rows;
        }

        // Along the taskbar, by what it shows.
        int LengthNow
        {
            get
            {
                bool hasBars = View.Has(Part.Bars), hasTime = View.Has(Part.Time);
                int limits = View.Has(Part.FiveHour) && View.Has(Part.Weekly) ? 2 : 1;
                int units = room.IsUpright ? limits * BlockHeight : 34 + (hasBars ? 62 : 0) + 42 + (hasTime ? 58 : 0);
                if (usage != null && usage.Blocking != null) units = room.IsUpright ? 70 : Math.Max(units, 84);
                return (int)(units * scale);
            }
        }

        static int BlockHeight { get { return 38 + (View.Has(Part.Bars) ? 10 : 0) + (View.Has(Part.Time) ? 16 : 0); } }

        int GapNow { get { return (int)(EdgeGap * scale); } }
        Spot Standing { get { return room.Nearest(spot, LengthNow, GapNow) ?? spot; } }

        void MoveTo(Spot next)
        {
            spot = next;
            Store.Write(Store.SideFile, spot.ToString());
            Tick();
            if (menu != null) menu.SetRows(MenuRows()); // the menu stays where it is, so the arrows stay under the mouse
        }

        // One frame of the widget moving along the taskbar.
        void Slide()
        {
            along.Step();
            widgetBounds = BoundsAt((int)Math.Round(along.Value), widgetBounds.Size);
            Native.SetWindowPos(Handle, IntPtr.Zero, widgetBounds.X, widgetBounds.Y, 0, 0, 0x0001 | 0x0004 | 0x0010); // no resize, reorder or focus
            if (!along.IsMoving) Pulse.Stop(slide);
        }

        Rectangle BoundsAt(int start, Size size) { return new Rectangle(room.IsUpright ? new Point(acrossAt, start) : new Point(start, acrossAt), size); }

        bool IsKeptUpdated { get { return ClaudeCode.IsSignedIn ? !hasAskFailed : ClaudeCode.IsSharing; } }

        void ToggleChats()
        {
            if (ClaudeCode.IsSignedIn && !hasAskFailed) { ClaudeCode.SignOut(); return; }
            if (!ClaudeCode.IsSignedIn && ClaudeCode.IsSharing) { ClaudeCode.IsPaused = true; return; } // never sign the user's own Claude Code out
            if (!ClaudeCode.IsSignedIn && ClaudeCode.IsPaused) { ClaudeCode.IsPaused = false; askedAt = DateTime.MinValue; return; }
            Process signIn = ClaudeCode.StartSignIn();
            if (signIn == null) { MessageBox.Show("Could not find Claude Code. Install it, or open the Code tab in Claude Desktop once, then try again.", "Claude usage"); return; }
            signIn.EnableRaisingEvents = true;
            signIn.Exited += delegate { hasAskFailed = false; askedAt = DateTime.MinValue; signIn.Dispose(); };
        }

        List<Row> CardRows()
        {
            var rows = new List<Row>();
            if (usage == null) { rows.Add(Row.Note("Waiting for the first reading from Claude")); return rows; }
            AddLimit(rows, usage.FiveHour);
            AddLimit(rows, usage.Weekly);
            foreach (Limit limit in usage.Others) AddLimit(rows, limit);
            string note = "Updated " + When(usage.UpdatedAt);
            if (IsStale()) note += IsKeptUpdated ? " \u00b7 could not refresh" : " \u00b7 not updating";
            rows.Add(Row.Note(note));
            return rows;
        }

        static void AddLimit(List<Row> rows, Limit limit)
        {
            if (limit == null) return;
            rows.Add(new Row {
                Type = Row.Kind.Limit, Text = limit.Label, Percent = limit.Percent, HasPercent = !limit.HasReset,
                Detail = limit.HasReset ? "Has reset since the last reading"
                    : limit.ResetsAt.HasValue ? "Resets " + When(limit.ResetsAt.Value) + " \u00b7 in " + limit.TimeLeft() : "" });
        }

        static string When(DateTime utc)
        {
            DateTime local = utc.ToLocalTime();
            int days = (local.Date - DateTime.Today).Days;
            string day = days == 0 ? "today" : days == 1 ? "tomorrow" : days == -1 ? "yesterday" : local.ToString("ddd d MMM");
            return day + " at " + local.ToString("HH:mm");
        }

        string CardKey()
        {
            if (usage == null) return "";
            var key = new StringBuilder(Key(usage.FiveHour) + Key(usage.Weekly) + usage.UpdatedAt.Ticks + IsStale());
            foreach (Limit limit in usage.Others) key.Append(Key(limit));
            return key.ToString();
        }

        static void OpenTransparencySetting() { Process.Start(new ProcessStartInfo("ms-settings:colors") { UseShellExecute = true }); }

        static void OpenUsagePage()
        {
            Process.Start(new ProcessStartInfo("https://claude.ai/settings/usage") { UseShellExecute = true });
        }

        // Without a Code session nothing pushes numbers, so ask Claude Code for them.
        void AskIfNeeded()
        {
            DateTime now = DateTime.UtcNow;
            bool isReset = usage != null && usage.HasResetSince; // the old number is worthless then: ask sooner
            if (claude == 0 || isAsking || now - askedAt < (isReset ? TimeSpan.FromSeconds(30) : AskAfter) || !ClaudeCode.CanAsk) return;
            if (usage != null && !isReset && now - usage.UpdatedAt < (usage.IsOwn ? AskAfter : AskAfter + ModGrace)) return;
            isAsking = true;
            askedAt = now;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string json = ClaudeCode.ReadUsage();
                    if (json != null) Store.Write(Store.UsageFile, json);
                    hasAskFailed = json == null && ClaudeCode.IsSignedIn;
                }
                catch (System.ComponentModel.Win32Exception) { hasAskFailed = true; } // Claude is replacing it in an update
                catch (IOException) { hasAskFailed = true; }
                catch (UnauthorizedAccessException) { hasAskFailed = true; }
                finally { isAsking = false; }
            });
        }

        void Tick()
        {
            if (!isShown || IsDisposed) return;

            bool isClosed = Store.Read(Store.ClosedFile) == claude.ToString(); // closed for this run of Claude
            if (claude == 0 || isClosed) { HideAll(); return; }

            IntPtr taskbar = Native.FindWindow("Shell_TrayWnd", null);
            Native.RECT bar;
            if (taskbar == IntPtr.Zero || !Native.GetWindowRect(taskbar, out bar)) return; // Explorer restarting

            isCovered = IsTaskbarCovered(taskbar, bar);
            if (isCovered) { HideAll(); return; }
            taskbarBounds = Rectangle.FromLTRB(bar.Left, bar.Top, bar.Right, bar.Bottom);

            DateTime before = usage == null ? DateTime.MinValue : usage.UpdatedAt;
            usage = Usage.Parse(Store.Read(Store.UsageFile)) ?? usage; // keep the last good reading
            if (usage != null && usage.UpdatedAt != before) History.Add(usage);

            scale = Math.Max(96, Native.GetDpiForWindow(taskbar)) / 96f;
            Bar.IsWatched = true;
            bool isFound = Bar.Read(taskbar, bar, out room);
            Edge nextEdge = Room.EdgeOf(taskbarBounds, Screen.FromHandle(taskbar).Bounds);
            if (nextEdge != edge) // the taskbar was moved: start over on its new edge
            {
                edge = nextEdge;
                HideAll();
                Bar.IsWatched = true;
            }
            if (!isFound && !Native.IsWindowVisible(Handle)) return; // a moment, until the apps are found
            Size size = room.IsUpright ? new Size(Math.Min((int)(72 * scale), taskbarBounds.Width), LengthNow)
                : new Size(LengthNow, Math.Min((int)(WidgetHeight * scale), taskbarBounds.Height));
            int? place = room.Place(Standing, LengthNow, GapNow);
            if (!place.HasValue) { HideAll(); Bar.IsWatched = true; return; } // full: rather nothing than over an app, until there is room
            acrossAt = room.IsUpright ? taskbarBounds.Left + (taskbarBounds.Width - size.Width) / 2 : taskbarBounds.Top + (taskbarBounds.Height - size.Height) / 2;
            if (float.IsNaN(along.Value) || !Native.IsWindowVisible(Handle)) along.Jump(place.Value); // appear in place
            else if (along.Target != place.Value) { along.To(place.Value, 320); Pulse.Start(slide); }
            widgetBounds = BoundsAt((int)Math.Round(along.Value), size);
            Draw(widgetBounds.X, widgetBounds.Y, size.Width, size.Height, scale);
            GoOnTop();
            if (card != null && cardKey != CardKey())
            {
                cardKey = CardKey();
                card.SetRows(CardRows());
            }
        }

        void HideAll()
        {
            if (menu != null) menu.Close();
            if (card != null) card.Close();
            Native.ShowWindow(Handle, 0);
            Bar.IsWatched = false;
        }

        void CheckCover()
        {
            IntPtr taskbar = Native.FindWindow("Shell_TrayWnd", null);
            Native.RECT bar;
            if (taskbar != IntPtr.Zero && Native.GetWindowRect(taskbar, out bar) && IsTaskbarCovered(taskbar, bar) != isCovered) Tick();
        }

        // True while something lies over the taskbar, such as a full-screen video, or an auto-hidden taskbar is tucked away.
        // Which window is active says little: opening an app from Start can leave the video behind it the active one.
        bool IsTaskbarCovered(IntPtr taskbar, Native.RECT bar)
        {
            Rectangle screen = Screen.FromHandle(taskbar).Bounds;
            Rectangle visible = Rectangle.Intersect(screen, Rectangle.FromLTRB(bar.Left, bar.Top, bar.Right, bar.Bottom));
            if (visible.Height < (bar.Bottom - bar.Top) / 2 || visible.Width < (bar.Right - bar.Left) / 2) return true;

            for (IntPtr above = Native.GetWindow(taskbar, 3); above != IntPtr.Zero; above = Native.GetWindow(above, 3)) // 3: the next one up
            {
                Native.RECT r;
                if (!Native.IsWindowVisible(above) || !Native.GetWindowRect(above, out r)) continue;
                if (r.Left > visible.Left || r.Top > visible.Top || r.Right < visible.Right || r.Bottom < visible.Bottom) continue;
                if ((Native.GetWindowLong(above, -20) & 0x20) != 0) continue; // clicks pass through it: an overlay
                int cloaked;
                if (Native.DwmGetWindowAttribute(above, 14, out cloaked, 4) == 0 && cloaked != 0) continue; // there, but not on show
                var name = new StringBuilder(64);
                Native.GetClassName(above, name, name.Capacity);
                string cls = name.ToString();
                // The shell's own flyouts span the screen without covering the taskbar.
                if (cls != "Windows.UI.Core.CoreWindow" && cls != "XamlExplorerHostIslandWindow" && cls != "ForegroundStaging") return true;
            }
            return false;
        }

        bool IsStale() { return usage != null && DateTime.UtcNow - usage.UpdatedAt > StaleAfter; }

        void Draw(int x, int y, int width, int height, float scale)
        {
            bool isLight = Theme.IsLight, isStale = IsStale();
            Limit blocking = usage == null ? null : usage.Blocking;
            string state = string.Join("|", new object[] { View.Shown, blocking == null ? "" : blocking.Label + blocking.Countdown(),
                x, y, width, height, isLight, isStale, isHovered, Key(usage == null ? null : usage.FiveHour), Key(usage == null ? null : usage.Weekly) });
            if (state == lastDrawn) return;

            using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bitmap))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    Color ink = Theme.Ink(isLight);

                    // Nearly clear rather than fully clear, so the gaps still take the mouse.
                    using (var back = new SolidBrush(Color.FromArgb(isHovered ? 22 : 1, ink)))
                    using (GraphicsPath shape = Rounded(new RectangleF(0, 0, width, height), 5 * scale))
                        g.FillPath(back, shape);

                    using (var text = new TextLayer(width, height, scale, ink))
                    {
                        var limits = new List<KeyValuePair<string, Limit>>();
                        if (View.Has(Part.FiveHour)) limits.Add(new KeyValuePair<string, Limit>("5h", usage == null ? null : usage.FiveHour));
                        if (View.Has(Part.Weekly)) limits.Add(new KeyValuePair<string, Limit>("Wk", usage == null ? null : usage.Weekly));
                        int part = (room.IsUpright ? (int)(BlockHeight * scale) : height / limits.Count);
                        if (blocking != null) DrawCountdown(g, text, blocking, width, height, scale, isLight, isStale);
                        else
                            for (int i = 0; i < limits.Count; i++)
                                if (room.IsUpright) DrawBlock(g, text, limits[i].Key, limits[i].Value, i * part + (int)(3 * scale), width, scale, ink, isLight, isStale);
                                else DrawRow(g, text, limits[i].Key, limits[i].Value, i * part, part, width, scale, ink, isLight, isStale);
                        text.DrawOnto(g);
                    }
                }
                if (Present(bitmap, x, y)) lastDrawn = state;
            }
        }

        static string Key(Limit limit) { return limit == null ? "-" : Math.Round(limit.Percent) + "/" + limit.TimeLeft(); }

        // A limit is used up: only the wait matters now.
        void DrawCountdown(Graphics g, TextLayer text, Limit limit, int width, int height, float scale, bool isLight, bool isStale)
        {
            int opacity = isStale ? 150 : 255;
            Func<float, int> px = units => (int)Math.Round(units * scale);
            bool isWeekly = limit == usage.Weekly;
            Color red = Color.FromArgb(opacity, Theme.Level(100, isLight));
            if (room.IsUpright)
            {
                text.AddCentered(isWeekly ? "Wk" : "5h", opacity, new Rectangle(0, px(3), width, px(16)));
                using (var mark = new SolidBrush(red)) using (GraphicsPath shape = Rounded(new RectangleF(px(8), px(21), width - 2 * px(8), px(3)), px(1.5f))) g.FillPath(mark, shape);
                string[] parts = limit.Countdown().Split(' ');
                for (int i = 0; i < parts.Length; i++) text.AddLarge(parts[i], opacity, new Rectangle(0, px(27) + i * px(19), width, px(20)), parts[i].Length > 4 ? 14 : 16, true);
                return;
            }
            bool isWide = width >= px(150);
            using (var mark = new SolidBrush(red)) using (GraphicsPath shape = Rounded(new RectangleF(px(4), px(6), px(3), height - 2 * px(6)), px(1.5f))) g.FillPath(mark, shape);
            if (isWide)
            {
                DateTime back = limit.ResetsAt.Value.ToLocalTime();
                text.Add(isWeekly ? "Weekly limit" : "5-hour limit", opacity, new Rectangle(px(13), 0, px(100), height / 2), false);
                text.Add("back " + (back.Date == DateTime.Today ? "at " : back.ToString("ddd ")) + back.ToString("HH:mm"), opacity, new Rectangle(px(13), height / 2, px(100), height / 2), false);
            }
            text.AddLarge(limit.Countdown(), opacity, new Rectangle(px(10), 0, width - px(12), height), isWide ? 20 : 17, false);
        }

        // For a taskbar down the side: the same things under each other, no wider than its icons.
        static void DrawBlock(Graphics g, TextLayer text, string name, Limit limit, int top, int width, float scale, Color ink, bool isLight, bool isStale)
        {
            int opacity = isStale ? 150 : 255;
            Func<float, int> px = units => (int)Math.Round(units * scale);
            text.AddCentered(name, opacity, new Rectangle(0, top, width, px(16)));
            int y = top + px(16);
            if (View.Has(Part.Bars))
            {
                int barWidth = Math.Min(px(40), width - px(8));
                DrawBar(g, limit, new Rectangle((width - barWidth) / 2, y + px(2), barWidth, px(5)), opacity, ink, isLight);
                y += px(10);
            }
            text.AddCentered(ValueOf(limit), opacity, new Rectangle(0, y, width, px(16)));
            if (!View.Has(Part.Time) || limit == null) return;
            string left = limit.TimeLeft();
            if (text.WidthOf(left) > width - px(4)) left = left.Split(' ')[0]; // "17h 14m" becomes "17h" on a narrow taskbar
            text.AddCentered(left, opacity, new Rectangle(0, y + px(16), width, px(16)));
        }

        static void DrawRow(Graphics g, TextLayer text, string name, Limit limit, int top, int height, int width, float scale,
            Color ink, bool isLight, bool isStale)
        {
            int opacity = isStale ? 150 : 255; // solid, regular-weight text, like the taskbar's own clock
            Func<float, int> px = units => (int)Math.Round(units * scale); // whole pixels keep every edge sharp
            text.Add(name, opacity, new Rectangle(px(4), top, px(28), height), false);
            int x = px(32);
            if (View.Has(Part.Bars))
            {
                DrawBar(g, limit, new Rectangle(x, top + (height - px(5)) / 2, px(62), px(5)), opacity, ink, isLight);
                x += px(62);
            }
            text.Add(ValueOf(limit), opacity, new Rectangle(x, top, px(42), height), true);
            if (View.Has(Part.Time) && limit != null) text.Add(limit.TimeLeft(), opacity, new Rectangle(x + px(42), top, px(58), height), true);
        }

        static string ValueOf(Limit limit) { return limit == null || limit.HasReset ? "\u2013" : Math.Round(View.Of(limit.Percent)) + "%"; }

        // The colour always warns by what is used, also when the bar shows what is left.
        static void DrawBar(Graphics g, Limit limit, Rectangle box, int opacity, Color ink, bool isLight)
        {
            using (var track = new SolidBrush(Color.FromArgb(60, ink)))
            using (GraphicsPath shape = Rounded(box, box.Height / 2f)) g.FillPath(track, shape);
            if (limit == null || limit.HasReset) return;
            double part = Math.Min(100, View.Of(limit.Percent));
            if (part <= 0) return;
            using (var bar = new SolidBrush(Color.FromArgb(opacity, Theme.Level(limit.Percent, isLight))))
            using (GraphicsPath shape = Rounded(new RectangleF(box.Left, box.Top, Math.Max(box.Height, (float)(box.Width * part / 100)), box.Height), box.Height / 2f)) g.FillPath(bar, shape);
        }

        public static GraphicsPath Rounded(RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        bool Present(Bitmap bitmap, int x, int y)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero), memory = Native.CreateCompatibleDC(screen);
            IntPtr image = bitmap.GetHbitmap(Color.FromArgb(0)), previous = Native.SelectObject(memory, image);
            try
            {
                var position = new Native.POINT { X = x, Y = y };
                var size = new Native.POINT { X = bitmap.Width, Y = bitmap.Height };
                var origin = new Native.POINT();
                var blend = new Native.BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 };
                return Native.UpdateLayeredWindow(Handle, screen, ref position, ref size, memory, ref origin, 0, ref blend, 2);
            }
            finally
            {
                Native.SelectObject(memory, previous);
                Native.DeleteObject(image);
                Native.DeleteDC(memory);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    // Turns of the mouse wheel into steps along the taskbar. The widget slides out from under the mouse at the first step, so
    // for a moment after each one the wheel is still listened to at the place where the turning began.
    sealed class Wheel : IDisposable
    {
        readonly Control ui;
        readonly Action<int> step; // -1: towards the left or top, 1: towards the right or bottom
        readonly Native.HookProc onMouse; // kept in a field so it is not collected while hooked
        readonly System.Windows.Forms.Timer end = new System.Windows.Forms.Timer { Interval = 1300 };
        readonly Stopwatch sinceStep = new Stopwatch();
        Rectangle place;
        IntPtr hook;
        int turned;

        public Wheel(Control ui, Action<int> step)
        {
            this.ui = ui;
            this.step = step;
            onMouse = OnMouse;
            end.Tick += delegate { StopListening(); };
        }

        // `where` is what the mouse was over if that is about to move away, or empty.
        public void Turn(int delta, Rectangle where)
        {
            if (!where.IsEmpty && hook == IntPtr.Zero)
            {
                place = where;
                hook = Native.SetWindowsHookEx(14, onMouse, Native.GetModuleHandle(null), 0); // WH_MOUSE_LL
            }
            if (hook != IntPtr.Zero) { end.Stop(); end.Start(); }
            if (turned != 0 && Math.Sign(delta) != Math.Sign(turned)) turned = 0;
            turned += delta;
            if (Math.Abs(turned) < 120) return; // touchpads send small pieces of a step
            int direction = turned > 0 ? -1 : 1;
            turned = 0;
            if (sinceStep.IsRunning && sinceStep.ElapsedMilliseconds < 140) return; // a flick is one step, not a trip to the end
            sinceStep.Restart();
            step(direction);
        }

        IntPtr OnMouse(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0)
            {
                var at = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
                if (!place.Contains(at)) ui.BeginInvoke((MethodInvoker)StopListening);
                else if ((int)message == 0x020A)
                {
                    int delta = Marshal.ReadInt32(data, 8) >> 16;
                    ui.BeginInvoke((MethodInvoker)delegate { Turn(delta, Rectangle.Empty); });
                    return new IntPtr(1); // ours: nothing under the mouse should scroll too
                }
            }
            return Native.CallNextHookEx(hook, code, message, data);
        }

        void StopListening()
        {
            end.Stop();
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }

        public void Dispose() { StopListening(); end.Dispose(); }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

        [StructLayout(LayoutKind.Sequential)] public struct MARGINS { public int Left, Right, Top, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct ACCENT { public int State, Flags; public uint Color; public int Animation; }
        [StructLayout(LayoutKind.Sequential)] public struct COMPOSITION { public int Attribute; public IntPtr Data; public int Size; }

        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool isInherited, int id);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);

        // Where a process was started from, or null when that cannot be told. Process.MainModule can fail badly for one that is
        // just starting or ending.
        public static string PathOf(Process process)
        {
            IntPtr handle = OpenProcess(0x1000, false, process.Id); // the least access that will do
            if (handle == IntPtr.Zero) return null;
            try
            {
                var path = new System.Text.StringBuilder(1024);
                int length = path.Capacity;
                return QueryFullProcessImageName(handle, 0, path, ref length) ? path.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }

        public delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);

        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        public delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int kind, HookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("ntdll.dll")] public static extern int NtQueryInformationProcess(IntPtr process, int kind, [Out] IntPtr[] about, int size, out int length);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, int key, byte alpha, int flags);
        [DllImport("dwmapi.dll")] public static extern int DwmFlush();
        [DllImport("d2d1.dll")] public static extern int D2D1CreateFactory(int kind, ref Guid id, IntPtr options, out IntPtr factory);
        [DllImport("dwrite.dll")] public static extern int DWriteCreateFactory(int kind, ref Guid id, out IntPtr factory);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, int[] about, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint relation);
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint milliseconds);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint milliseconds);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screen, ref POINT position, ref POINT size, IntPtr source, ref POINT origin, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] public static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref COMPOSITION data);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("dwmapi.dll")] public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int operation);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
    }
}
