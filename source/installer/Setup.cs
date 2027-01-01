// Installer and uninstaller for the Claude usage widget, in one file with everything inside it.
//
//   ClaudeUsageWidgetSetup.exe                 a small window: install, update or uninstall
//   ClaudeUsageWidgetSetup.exe /install        without a window; add /nostartup to leave out starting with Windows
//   ClaudeUsageWidgetSetup.exe /uninstall      without a window; add /deletedata to delete settings, history and sign-in too
//
// Installs for the current user only, so it never asks for administrator rights. Nothing is downloaded.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Claude Usage Widget Setup")]
[assembly: AssemblyProduct("Claude Usage Widget")]
[assembly: AssemblyVersion("1.1.1.0")]

namespace UsageTaskbarSetup
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            var options = new List<string>(Array.ConvertAll(args, delegate(string a) { return a.ToLowerInvariant().Replace("--", "/"); }));
            try
            {
                // Windows' list of apps starts the copy in the widget's own folder, which could not delete itself.
                if (Product.IsRunningInstalled) { Product.ContinueFromTemp(options.Count == 0 ? "/uninstall /window" : string.Join(" ", options.ToArray())); return 0; }
                if (options.Contains("/install") && !Product.IsSupported) return 2;
                if (options.Contains("/install")) { Product.Install(!options.Contains("/nostartup")); return 0; }
                if (options.Contains("/uninstall"))
                {
                    if (!options.Contains("/window")) { Product.Uninstall(options.Contains("/deletedata")); return 0; }
                }
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException || e is InvalidOperationException)) throw;
                Console.Error.WriteLine(e.Message);
                return 1;
            }
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm(options.Contains("/uninstall")));
            return 0;
        }
    }

    static class Product
    {
        public const string Name = "Claude Usage Widget", Version = "1.1.1";
        const string FolderName = "usage-taskbar", EntryName = "ClaudeUsageTaskbar", UninstallerName = "Uninstall.exe";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string AppsKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + EntryName;

        static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        static readonly string Data = Path.Combine(Home, FolderName);
        public static readonly string Folder = Path.Combine(Home, "skills", FolderName); // Claude loads add-ons from here
        static readonly string Widget = Path.Combine(Folder, "widget", "UsageTaskbar.exe");
        static readonly string Uninstaller = Path.Combine(Folder, UninstallerName);

        // Name inside this file, and where it goes.
        static readonly string[,] Files = {
            { "widget.exe", @"widget\UsageTaskbar.exe" },
            { "plugin.json", @".claude-plugin\plugin.json" },
            { "hooks.json", @"hooks\hooks.json" },
            { "register.ts", @"hooks\register.ts" } };

        // Windows 10 version 1809 is the first with all that the widget uses.
        public static bool IsSupported
        {
            get
            {
                int build;
                object value = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", null);
                return !int.TryParse(value as string, out build) || build >= 17763;
            }
        }

        public static bool IsInstalled { get { return File.Exists(Widget); } }

        public static bool IsRunningInstalled { get { return string.Equals(Application.ExecutablePath, Uninstaller, StringComparison.OrdinalIgnoreCase); } }

        public static bool HasClaude
        {
            get
            {
                // Claude Code for the terminal: its own installer, npm, or anywhere else that can be called by name.
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
                foreach (string folder in (Path.Combine(home, ".local", "bin") + ";" + npm + ";" + Environment.GetEnvironmentVariable("PATH")).Split(';'))
                    if (folder.Trim().Length > 0 && folder.IndexOfAny(Path.GetInvalidPathChars()) < 0
                        && (File.Exists(Path.Combine(folder.Trim(), "claude.exe")) || File.Exists(Path.Combine(folder.Trim(), "claude.cmd")))) return true;

                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), packages = Path.Combine(local, "Packages");
                return Directory.Exists(Path.Combine(local, "Claude-Data")) || Directory.Exists(Path.Combine(local, "AnthropicClaude"))
                    || (Directory.Exists(packages) && Directory.GetDirectories(packages, "Claude_*").Length > 0);
            }
        }

        public static void Install(bool startsWithWindows)
        {
            StopWidget();
            for (int i = 0; i < Files.GetLength(0); i++) Unpack(Files[i, 0], Path.Combine(Folder, Files[i, 1]));
            if (!IsRunningInstalled) Retry(delegate { File.Copy(Application.ExecutablePath, Uninstaller, true); });

            using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey))
                if (startsWithWindows) run.SetValue(EntryName, "\"" + Widget + "\"");
                else run.DeleteValue(EntryName, false);

            using (RegistryKey app = Registry.CurrentUser.CreateSubKey(AppsKey))
            {
                app.SetValue("DisplayName", Name);
                app.SetValue("DisplayVersion", Version);
                app.SetValue("Publisher", "Unofficial community project");
                app.SetValue("DisplayIcon", Widget);
                app.SetValue("InstallLocation", Folder);
                app.SetValue("UninstallString", "\"" + Uninstaller + "\" /uninstall /window");
                app.SetValue("QuietUninstallString", "\"" + Uninstaller + "\" /uninstall");
                app.SetValue("EstimatedSize", (int)((new FileInfo(Widget).Length + new FileInfo(Uninstaller).Length) / 1024), RegistryValueKind.DWord);
                app.SetValue("NoModify", 1, RegistryValueKind.DWord);
                app.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            StartWidget();
        }

        public static void Uninstall(bool deletesData)
        {
            StopWidget();
            using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey)) run.DeleteValue(EntryName, false);
            for (int i = 0; i < Files.GetLength(0); i++) Remove(Path.Combine(Folder, Files[i, 1]));
            if (!IsRunningInstalled) Remove(Uninstaller);

            // Claude writes these two beside every add-on. Anything else that is not ours stays.
            Remove(Path.Combine(Folder, "tsconfig.json"));
            string types = Path.Combine(Folder, ".claude-plugin", "types");
            if (Directory.Exists(types)) Retry(delegate { Directory.Delete(types, true); });
            foreach (string part in new[] { "widget", "hooks", ".claude-plugin", "" })
            {
                string folder = Path.Combine(Folder, part);
                if (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length == 0) Directory.Delete(folder);
            }
            if (deletesData && Directory.Exists(Data)) Retry(delegate { Directory.Delete(Data, true); });
            Registry.CurrentUser.DeleteSubKeyTree(AppsKey, false);
        }

        public static void ContinueFromTemp(string options)
        {
            string copy = Path.Combine(Path.GetTempPath(), "ClaudeUsageWidget-" + UninstallerName);
            File.Copy(Application.ExecutablePath, copy, true);
            Process.Start(new ProcessStartInfo(copy, options) { UseShellExecute = false }).Dispose();
        }

        static void Unpack(string name, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            Retry(delegate
            {
                using (Stream from = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
                using (var to = new FileStream(path, FileMode.Create, FileAccess.Write)) from.CopyTo(to);
            });
        }

        static void Remove(string path) { if (File.Exists(path)) Retry(delegate { File.Delete(path); }); }

        // The running widget from our own folder, never something else that happens to have its name. A process that is
        // only just starting cannot say yet where it came from: `isUnclear` then asks for another look.
        static Process FindWidget(out bool isUnclear)
        {
            isUnclear = false;
            Process found = null;
            foreach (Process process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Widget)))
            {
                bool isOurs = false;
                try
                {
                    string path = PathOf(process);
                    if (path == null) isUnclear = true;
                    else isOurs = found == null && string.Equals(path, Widget, StringComparison.OrdinalIgnoreCase);
                }
                catch (System.ComponentModel.Win32Exception) { isUnclear = true; }
                catch (InvalidOperationException) { } // it ended by itself
                if (isOurs) found = process; else process.Dispose();
            }
            return found;
        }

        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool isInherited, int id);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder path, ref int length);

        // Where a process was started from, or null when that cannot be told. Process.MainModule can fail badly for one that is
        // just starting or ending.
        static string PathOf(Process process)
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

        static void StopWidget()
        {
            for (int look = 0; look < 20; look++)
            {
                bool isUnclear;
                using (Process widget = FindWidget(out isUnclear))
                {
                    if (widget == null && !isUnclear) return;
                    if (widget != null)
                        try { widget.Kill(); widget.WaitForExit(5000); }
                        catch (System.ComponentModel.Win32Exception) { }
                        catch (InvalidOperationException) { }
                }
                Thread.Sleep(100);
            }
        }

        // Through Explorer, so that the widget does not depend on this program. Then waits until it is really up: Windows
        // shows an error if the file is replaced or deleted while it is still starting.
        static void StartWidget()
        {
            string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, "\"" + Widget + "\"") { UseShellExecute = true }).Dispose();
            Stopwatch waiting = Stopwatch.StartNew();
            while (waiting.ElapsedMilliseconds < 8000)
            {
                bool isUnclear;
                using (Process widget = FindWidget(out isUnclear))
                    if (widget != null) { widget.WaitForExit(1500); return; }
                Thread.Sleep(20);
            }
        }
        // A file that was in use a moment ago, or is being scanned, needs another try.
        static void Retry(Action act)
        {
            for (int attempt = 0; ; attempt++)
                try { act(); return; }
                catch (IOException) { if (attempt == 20) throw; Thread.Sleep(150); }
                catch (UnauthorizedAccessException) { if (attempt == 20) throw; Thread.Sleep(150); }
        }
    }

    sealed class SetupForm : Form
    {
        readonly Label title = new Label(), text = new Label();
        readonly CheckBox option = new CheckBox();
        readonly Button main = new Button(), other = new Button();
        readonly float scale;
        bool isRemoving;

        public SetupForm(bool isRemoving)
        {
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
            Text = Product.Name;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Segoe UI", 9.75f);
            BackColor = Color.White;
            ForeColor = Color.FromArgb(27, 27, 27);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(Px(460), Px(326));

            title.Font = new Font("Segoe UI Semibold", 15f);
            title.SetBounds(Px(24), Px(20), Px(412), Px(34));
            text.SetBounds(Px(24), Px(62), Px(412), Px(164));
            option.SetBounds(Px(26), Px(230), Px(410), Px(26));
            main.SetBounds(Px(316), Px(274), Px(120), Px(34));
            other.SetBounds(Px(186), Px(274), Px(120), Px(34));
            Controls.AddRange(new Control[] { title, text, option, main, other });
            AcceptButton = main;
            main.Click += delegate { Run(); };
            if (isRemoving) AskToRemove(); else Welcome();
        }

        int Px(int units) { return (int)Math.Round(units * scale); }

        void Welcome()
        {
            isRemoving = false;
            bool isUpdate = Product.IsInstalled;
            title.Text = isUpdate ? "Update " + Product.Name : "Install " + Product.Name;
            text.Text = "Shows your 5-hour and weekly Claude limits on the Windows taskbar while Claude Desktop or Claude Code is running.\n\n"
                + "Installs for you only, in\n" + Product.Folder
                + (Product.HasClaude ? "" : "\n\nNeither Claude Desktop nor Claude Code was found on this PC. The widget needs one of them.");
            option.Text = "Start with Windows, so it is there when Claude opens";
            option.Checked = true;
            main.Text = isUpdate ? "Update" : "Install";
            if (!Product.IsSupported)
            {
                text.Text = "This version of Windows is too old. The widget needs Windows 11, or Windows 10 version 1809 or later.";
                main.Enabled = false;
                option.Visible = false;
            }
            other.Text = "Uninstall";
            other.Visible = isUpdate;
            other.Click += delegate { AskToRemove(); };
        }

        void AskToRemove()
        {
            isRemoving = true;
            title.Text = "Uninstall " + Product.Name;
            text.Text = "Removes the widget and its Claude add-on, and stops it from starting with Windows.\n\nYour settings and usage history stay unless you choose to delete them.";
            option.Text = "Also delete my settings, usage history and sign-in";
            option.Checked = false;
            main.Text = "Uninstall";
            other.Visible = false;
        }

        void Run()
        {
            if (isDone) { Close(); return; }
            main.Enabled = other.Enabled = option.Enabled = false;
            Cursor = Cursors.WaitCursor;
            string problem = null;
            try
            {
                if (isRemoving) Product.Uninstall(option.Checked); else Product.Install(option.Checked);
            }
            catch (IOException e) { problem = e.Message; }
            catch (UnauthorizedAccessException e) { problem = e.Message; }
            Cursor = Cursors.Default;
            if (problem != null)
            {
                MessageBox.Show(this, "It did not work:\n\n" + problem + "\n\nClose Claude and try again.", Product.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                main.Enabled = other.Enabled = option.Enabled = true;
                return;
            }
            title.Text = isRemoving ? "Uninstalled" : "Installed";
            text.Text = isRemoving ? "The widget has been removed."
                : "The widget appears on your taskbar whenever Claude Desktop or a new Claude Code session is running.\n\nSigned in to Claude Code in the terminal? Then you are done. Otherwise click the widget, choose \u201cKeep updated during chats\u201d and sign in. "
                    + "Without that, the numbers only refresh while you use Claude Code.\n\nTo remove it later, look for it under Installed apps in Windows Settings.";
            option.Visible = other.Visible = false;
            text.Height = Px(204);
            main.Text = "Close";
            main.Enabled = true;
            AcceptButton = CancelButton = main;
            isDone = true;
        }
        bool isDone;

        protected override void OnShown(EventArgs e) { base.OnShown(e); Activate(); }
    }
}
