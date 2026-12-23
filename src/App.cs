using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DeskWidgets
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // --background: started by Windows at sign-in, so restore widgets without opening the window.
            bool background = args.Contains("--background");
            // Started by the update batch after the new exe failed to replace this one.
            AppUpdater.SwapFailed = args.Contains("--update-failed");
            // deskwidgets://install/<id>/<version>, opened from the website (Community.HandleUrl checks it).
            string url = args.FirstOrDefault(a => a.StartsWith("deskwidgets:", StringComparison.OrdinalIgnoreCase));
            bool first;
            using (new Mutex(true, "DeskWidgets.SingleInstance", out first))
            using (var showLibrary = new EventWaitHandle(false, EventResetMode.AutoReset, "DeskWidgets.ShowLibrary"))
            {
                // Launching the app again (Start menu, exe) just opens the window of the running instance.
                if (!first)
                {
                    if (url != null)
                    {
                        Native.AllowSetForegroundWindow(-1); // so its install prompt can come forward
                        App.SendUrlToRunningInstance(url);
                    }
                    else if (!background)
                    {
                        Native.AllowSetForegroundWindow(-1); // let the running instance bring its window forward
                        showLibrary.Set();
                    }
                    return;
                }
                Native.SetProcessDPIAware();
                using (var g = Graphics.FromHwnd(IntPtr.Zero)) WidgetWindow.Dpi = g.DpiX / 96f;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                // A crash in a community widget turns that widget off instead of taking the app down.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += OnThreadException;
                AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
                Application.Run(new App(showLibrary, !background && url == null, url));
            }
        }

        static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            string plugin = Plugins.FromException(e.Exception);
            if (plugin != null) { Plugins.Crashed(plugin, e.Exception); return; }
            // Not a plugin: same choice WinForms offers without a handler.
            using (var d = new ThreadExceptionDialog(e.Exception))
                if (d.ShowDialog() == DialogResult.Abort) Environment.Exit(1);
        }

        static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            string plugin = ex != null ? Plugins.FromException(ex) : null;
            if (plugin != null) Plugins.CrashedFatally(plugin, ex);
        }
    }

    // Owns the tray icon, the config file and all widget windows (one process for all widgets).
    sealed class App : ApplicationContext
    {
        const string AppName = "Desk Widgets";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "DeskWidgets";

        // True when the app was installed from an MSIX package. Autostart, URL protocol
        // and Start menu entry are all declared in the manifest instead of registry/shortcuts.
        public static readonly bool IsPackaged = DetectPackaged();

        static bool DetectPackaged()
        {
            try { return Windows.ApplicationModel.Package.Current != null; }
            catch { return false; }
        }

        public static App Current { get; private set; }
        // Folder holding widgets.ini and caches (AppData, or next to the exe in portable mode).
        public static string DataDir { get; private set; }
        public static readonly Icon AppIcon = LoadIcon(Size.Empty);

        public event Action WidgetsChanged;

        // Events published by Calendar widgets, for widgets that show them too (Reminders).
        public event Action CalendarEventsChanged;
        readonly Dictionary<WidgetWindow, List<CalEvent>> calendarFeeds = new Dictionary<WidgetWindow, List<CalEvent>>();

        public void PublishCalendar(WidgetWindow source, List<CalEvent> events)
        {
            if (events == null) calendarFeeds.Remove(source); else calendarFeeds[source] = events;
            if (CalendarEventsChanged != null) CalendarEventsChanged();
        }

        public List<CalEvent> CalendarEvents { get { return calendarFeeds.Values.SelectMany(e => e).ToList(); } }
        public bool HasCalendar { get { return calendarFeeds.Count > 0; } }

        readonly Config config;
        readonly NotifyIcon tray;
        readonly List<WidgetWindow> widgets = new List<WidgetWindow>();
        readonly MessageWindow messageWindow;
        readonly RegisteredWaitHandle showLibraryWait;
        LibraryWindow library;
        readonly Control invoker = new Control(); // brings background results to the UI thread
        readonly System.Windows.Forms.Timer updateTimer = new System.Windows.Forms.Timer { Interval = 24 * 60 * 60 * 1000 };
        FileSystemWatcher wallpaperWatcher;
        readonly System.Windows.Forms.Timer wallpaperDebounce = new System.Windows.Forms.Timer { Interval = 50 };
        readonly System.Windows.Forms.Timer pixelShiftTimer = new System.Windows.Forms.Timer { Interval = 5 * 60 * 1000 };
        readonly System.Windows.Forms.Timer workAreaDebounce = new System.Windows.Forms.Timer { Interval = 250 };
        string workAreas; // the screens' free space as it was when the widgets were last placed

        public App(EventWaitHandle showLibrary, bool openWindow, string url)
        {
            Current = this;
            invoker.CreateControl();
            messageWindow = new MessageWindow(ReopenAll, OpenLibrary, u => Ui.Later(delegate { Community.HandleUrl(u); }));

            string configPath = ConfigPath();
            DataDir = Path.GetDirectoryName(configPath);
            config = Config.Load(configPath);
            OpenAll();
            // Community widgets wait only when one of them has to be compiled: that is the
            // compile-and-execute pattern, and it is worth keeping out of the window right after
            // sign-in where antivirus behavioral monitoring is most aggressive. Once a widget has
            // a cached build for this exe -- which is every start but the first after an update --
            // loading it is just reading a DLL off disk, so there is nothing to wait for and the
            // desktop fills immediately instead of five seconds late.
            int widgetDelay = Plugins.AllCached() ? 1 : 5000;
            Ui.Later(delegate
            {
                Plugins.LoadAll();
                foreach (var p in Plugins.Installed)
                    if (p.Type != null) OpenType(p.Id);
                NotifyOrphanedWidgets();
                WidgetRegistry.RaiseChanged();
            }, widgetDelay);

            tray = new NotifyIcon { Icon = LoadIcon(SystemInformation.SmallIconSize), Text = AppName, Visible = true };
            tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) OpenLibrary();
                else if (e.Button == MouseButtons.Right) ShowAppMenu();
            };

            LoadAppTheme();
            ApplyProcessPriority(HighPriority);
            // Never touch the autostart entry on launch: it only changes when the user toggles it.
            // MSIX declares the Start menu entry and deskwidgets:// protocol in the manifest.
            if (!IsPackaged)
            {
                EnsureStartMenuShortcut();
                EnsureUrlProtocol();
            }
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            DesktopBackdrop.BackdropChanged += delegate { foreach (var w in widgets.ToArray()) w.BackdropChanged(); };
            StartWallpaperWatcher();
            pixelShiftTimer.Tick += delegate { WidgetWindow.AdvancePixelShift(); foreach (var w in widgets.ToArray()) w.Reposition(); };
            workAreaDebounce.Tick += delegate { workAreaDebounce.Stop(); WorkAreaChanged(); };
            workAreas = WorkAreaSignature();
            if (PixelShift) pixelShiftTimer.Start();
            showLibraryWait = ThreadPool.RegisterWaitForSingleObject(showLibrary,
                delegate { messageWindow.PostOpenLibrary(); }, null, Timeout.Infinite, false);

            if (openWindow) OpenLibrary();
            if (url != null) Ui.Later(delegate { Community.HandleUrl(url); }, 300);

            // Newer approved versions of installed community widgets: shortly after start, then daily.
            Ui.Later(Community.CheckForUpdates, 30000);
            ForgetOldAccount();
            updateTimer.Tick += delegate { Community.CheckForUpdates(); };
            updateTimer.Start();

            // Check for a newer release of the app itself (once, 15 s after start).
            if (AppUpdater.SwapFailed) Ui.Later(AppUpdater.ReportSwapFailed, 2000);
            Ui.Later(AppUpdater.CheckInBackground, 15000);

            // Long after everything is on screen: the logon task is written once and then lives in
            // Task Scheduler, so a fix to it only reaches people who already have one if we rewrite
            // it. Deferred because asking schtasks.exe anything costs a process launch, and this is
            // the one thing here that must not slow the start it exists to speed up.
            Ui.Later(UpgradeScheduledTask, 20000);
        }

        // Runs on the UI thread (from a background thread, or later when already on it).
        public static void RunOnUi(Action action)
        {
            if (Current != null && Current.invoker.IsHandleCreated) Current.invoker.BeginInvoke(action);
            else action();
        }

        // ---- deskwidgets:// ----

        const string ProtocolKey = @"Software\Classes\deskwidgets";

        // Registers deskwidgets:// for this user (no admin rights). Like the Start menu entry, it's created
        // when missing or when the exe it points to is gone, and never taken over from another copy.
        static void EnsureUrlProtocol()
        {
            try
            {
                string exe = Application.ExecutablePath;
                using (var cmd = Registry.CurrentUser.OpenSubKey(ProtocolKey + @"\shell\open\command"))
                {
                    string current = cmd != null ? cmd.GetValue(null) as string : null;
                    int end = current != null && current.StartsWith("\"") ? current.IndexOf('"', 1) : -1;
                    if (end > 1 && File.Exists(current.Substring(1, end - 1))) return;
                }
                using (var k = Registry.CurrentUser.CreateSubKey(ProtocolKey))
                {
                    k.SetValue(null, "URL:Desk Widgets");
                    k.SetValue("URL Protocol", "");
                    using (var icon = k.CreateSubKey("DefaultIcon")) icon.SetValue(null, "\"" + exe + "\",0");
                    using (var cmd = k.CreateSubKey(@"shell\open\command")) cmd.SetValue(null, "\"" + exe + "\" \"%1\"");
                }
            }
            catch (Exception) { } // without it, Get on the website does nothing; not worth failing startup
        }

        // A second copy was started with a URL: hand it to the running one, which shows the prompt.
        public static void SendUrlToRunningInstance(string url)
        {
            if (url.Length > 512) return;
            IntPtr target = IntPtr.Zero;
            for (int i = 0; i < 50 && target == IntPtr.Zero; i++) // the running copy may still be starting
            {
                target = Native.FindWindow(null, MessageWindow.Caption);
                if (target == IntPtr.Zero) Thread.Sleep(100);
            }
            if (target == IntPtr.Zero) return;
            byte[] text = System.Text.Encoding.Unicode.GetBytes(url);
            IntPtr data = Marshal.AllocHGlobal(text.Length);
            IntPtr cds = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Native.COPYDATASTRUCT)));
            try
            {
                Marshal.Copy(text, 0, data, text.Length);
                Marshal.StructureToPtr(new Native.COPYDATASTRUCT { dwData = (IntPtr)MessageWindow.UrlMessage, cbData = text.Length, lpData = data }, cds, false);
                Native.SendMessage(target, Native.WM_COPYDATA, IntPtr.Zero, cds);
            }
            finally
            {
                Marshal.FreeHGlobal(cds);
                Marshal.FreeHGlobal(data);
            }
        }

        // Portable mode if a widgets.ini sits next to the exe (e.g. on a USB stick),
        // otherwise per-user settings in %APPDATA%\DeskWidgets.
        static string ConfigPath()
        {
            string portable = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "widgets.ini");
            if (File.Exists(portable)) return portable;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskWidgets", "widgets.ini");
        }

        public void OpenLibrary()
        {
            if (library != null)
            {
                if (library.WindowState == FormWindowState.Minimized) library.WindowState = FormWindowState.Normal;
                library.Activate();
                return;
            }
            library = new LibraryWindow();
            library.FormClosed += delegate
            {
                library.Dispose();
                library = null;
                GC.Collect(); // hand the previews' memory back right away
            };
            library.Show();
            library.Activate();
        }

        public int CountOf(string typeId)
        {
            return widgets.Count(w => w.Settings.Type == typeId);
        }

        // ---- profiles (src/Profiles.cs owns the rules; the config lives here) ----

        internal Config Store { get { return config; } }

        internal string ActiveProfileName
        {
            get { return AppSection.Get("profile", Profiles.DefaultName); }
            set { AppSection.Set("profile", value); }
        }

        internal string ProfileList
        {
            get { return AppSection.Get("profiles", ""); }
            set { AppSection.Set("profiles", value); }
        }

        // Puts this profile's widgets on the desktop and takes the last one's off. Settings and
        // positions stay in the config either way, so switching back finds everything in place.
        internal void SwitchProfile(string name)
        {
            if (name == null || name.Length == 0) return;
            Arrange.Exit();
            foreach (var w in widgets) w.Dispose();
            widgets.Clear();
            ActiveProfileName = name;
            OpenAll();
            foreach (var w in widgets.ToArray()) w.AnimateAppear();
            RaiseWidgetsChanged();
        }

        // A profile was renamed: the same widgets are on screen, but the library's lists aren't.
        internal void RefreshAfterProfileChange()
        {
            RaiseWidgetsChanged();
        }

        // Every widget currently on screen, as a snapshot: arrange mode and Tidy Up walk this
        // while removing from it. Internal, so it adds nothing to the plugin API.
        internal IList<WidgetWindow> OpenWidgets { get { return widgets.ToArray(); } }

        // Removes a whole selection behind one confirmation.
        internal void RemoveWidgets(IEnumerable<WidgetWindow> set)
        {
            var doomed = set.Where(w => w != null && !w.IsDisposed).Distinct().ToList();
            if (doomed.Count == 0) return;
            if (doomed.Count == 1) { RemoveWidget(doomed[0]); return; }
            if (!AlertDialog.Confirm("Remove " + doomed.Count + " Widgets?",
                "These widgets and their settings will be removed.", "Remove")) return;
            foreach (var w in doomed)
            {
                widgets.Remove(w);
                config.Remove(w.Settings);
                w.AnimateRemove();
            }
            RaiseWidgetsChanged();
        }

        void RaiseWidgetsChanged()
        {
            if (WidgetsChanged != null) WidgetsChanged();
        }

        void OpenAll()
        {
            foreach (var section in config.Sections.ToArray())
                if (Profiles.Belongs(section)) Open(section);
        }

        void NotifyOrphanedWidgets()
        {
            var orphaned = config.Sections.Where(s => Profiles.Belongs(s) && WidgetRegistry.IsOrphaned(s.Type)).ToList();
            if (orphaned.Count == 0) return;
            var names = orphaned.Select(s => s.Type).Distinct()
                .Select(t => System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(t.Replace('-', ' ')))
                .ToList();
            string list = string.Join(", ", names);
            Ui.Later(delegate
            {
                Toast.Show("Widgets moved to Explore",
                    list + (names.Count == 1 ? " is" : " are") + " now on the Explore page.");
            });
        }

        public void MigrateSections(string oldType, string newType)
        {
            foreach (var s in config.Sections.Where(s => s.Type == oldType).ToList())
                s.Values["type"] = newType;
        }

        // Sections of a type that isn't registered (plugin removed or turned off) are kept but not shown.
        WidgetWindow Open(Section section)
        {
            var type = WidgetRegistry.Find(section.Type);
            if (type == null) return null;
            var w = Plugins.Guard(type, () =>
            {
                var created = type.Create(section);
                created.Show(); // first render runs here
                return created;
            });
            if (w != null) widgets.Add(w);
            return w;
        }

        // Closes the windows of one widget type but keeps their settings (plugin turned off or updated).
        public void CloseType(string typeId)
        {
            foreach (var w in widgets.Where(w => w.Settings.Type == typeId).ToArray())
            {
                widgets.Remove(w);
                w.Dispose();
            }
            RaiseWidgetsChanged();
        }

        // Opens every saved widget of a type that isn't on screen yet.
        public void OpenType(string typeId)
        {
            foreach (var section in config.Sections.Where(s => s.Type == typeId && Profiles.Belongs(s)).ToArray())
                if (!widgets.Any(w => w.Settings == section)) Open(section);
            RaiseWidgetsChanged();
        }

        // Closes a type's windows and forgets their settings (plugin uninstalled).
        public void RemoveType(string typeId)
        {
            CloseType(typeId);
            foreach (var section in config.Sections.Where(s => s.Type == typeId).ToArray()) config.Remove(section);
        }

        // Explorer restarted: our windows were owned by the old desktop window, so rebuild them.
        void ReopenAll()
        {
            Arrange.Exit(); // it holds references to the windows we're about to throw away
            foreach (var w in widgets) w.Dispose();
            widgets.Clear();
            OpenAll();
            RaiseWidgetsChanged();
        }

        // Adds a widget centred on 'center' (screen coordinates), or mid-screen when null.
        public void AddWidget(WidgetType type, Point? center)
        {
            AddWidget(type, center, false, null);
        }

        // As above, with the two things a widget needs when it puts another widget down itself
        // (PluginApi.AddWidget): 'seed' writes the new widget's settings before it is built, so a
        // note peeled off a pad carries its text across, and 'followCursor' hands the new widget
        // to the mouse so it keeps moving with the pointer until the button is let go.
        public void AddWidget(WidgetType type, Point? center, bool followCursor, Action<Section> seed)
        {
            if (WidgetRegistry.Find(type.Id) != type) return; // turned off or uninstalled meanwhile
            var section = config.Add(type.Id);
            section.Set("profile", Profiles.Active);
            if (type.Defaults != null) type.Defaults(section);
            if (seed != null && Plugins.Guard(type, () => { seed(section); return type; }) == null)
            {
                config.Remove(section);
                return;
            }
            var w = Plugins.Guard(type, () => type.Create(section));
            if (w == null) { config.Remove(section); return; }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Point c = center ?? new Point(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2);
            Size sz = w.WidgetSize;
            w.MoveTo(new Point(c.X - sz.Width / 2, c.Y - sz.Height / 2));
            if (Plugins.Guard(type, () => { w.Show(); return w; }) == null) { w.Dispose(); config.Remove(section); return; }
            w.AnimateAppear();
            widgets.Add(w);
            if (followCursor) HandToCursor(w);
            RaiseWidgetsChanged();
        }

        // Starts the window's own move loop on a widget that has just been placed, so one peeled or
        // dragged out of another widget stays under the pointer. Deferred with BeginInvoke because
        // WM_NCLBUTTONDOWN runs a modal loop until the mouse is let go: the caller's own mouse
        // handler has to finish first. Does nothing if the button was already released by then.
        static void HandToCursor(WidgetWindow w)
        {
            if (!w.IsHandleCreated) return;
            try
            {
                w.BeginInvoke((Action)delegate
                {
                    if (w.IsDisposed || !w.IsHandleCreated) return;
                    if ((Control.MouseButtons & MouseButtons.Left) == 0) return;
                    Native.ReleaseCapture();
                    Native.SendMessage(w.Handle, Native.WM_NCLBUTTONDOWN, (IntPtr)Native.HTCAPTION, IntPtr.Zero);
                });
            }
            catch (InvalidOperationException) { } // handle went away between the check and the call
        }

        public void MergeSection(Section s)
        {
            int n = 1;
            while (config.Sections.Exists(x => x.Name == "widget" + n)) n++;
            var section = new Section("widget" + n);
            foreach (var kv in s.Values) section.Values[kv.Key] = kv.Value;
            // A backup keeps each widget's profile; one made before profiles existed joins the
            // profile that's active now.
            if (!section.Values.ContainsKey("profile")) section.Values["profile"] = Profiles.Active;
            config.Sections.Add(section);
            section.Owner = config;
            config.Save();
        }

        public void OpenMerged()
        {
            foreach (var section in config.Sections.ToArray())
                if (Profiles.Belongs(section) && !widgets.Any(w => w.Settings == section)) Open(section);
            RaiseWidgetsChanged();
        }

        public void RemoveWidget(WidgetWindow w)
        {
            if (!AlertDialog.Confirm("Remove Widget?", "This widget and its settings will be removed.", "Remove")) return;
            RemoveWidgetNow(w);
        }

        // The same removal with nothing asked, for a widget that takes itself off the desktop
        // (PluginApi.RemoveWidget): the person's own action was the answer, and the widget asks
        // first where that isn't plain. Ignores a widget that is already gone.
        internal void RemoveWidgetNow(WidgetWindow w)
        {
            if (w == null || !widgets.Remove(w)) return;
            config.Remove(w.Settings);
            w.AnimateRemove();
            RaiseWidgetsChanged();
        }

        void ShowAppMenu()
        {
            var menu = new PopupMenu();
            menu.Add("Open " + AppName, OpenLibrary);
            menu.AddCheck("Start with Windows", StartWithWindows, delegate { StartWithWindows = !StartWithWindows; });
            menu.Add("Settings…", delegate { OpenLibrary(); if (library != null) library.OpenSettings(); });
            menu.AddSeparator();
            if (widgets.Count > 0)
            {
                menu.Add("Arrange Widgets…", delegate { Arrange.Enter(); });
                menu.Add("Tidy Up", delegate { WidgetLayout.TidyAll(false); });
                menu.Add("Shuffle", delegate { WidgetLayout.TidyAll(true); });
            }
            var names = Profiles.Names;
            if (names.Count > 1)
            {
                var profile = menu.AddSubmenu("Profile");
                foreach (string name in names)
                {
                    string n = name;
                    profile.AddChoice(n, n == Profiles.Active, delegate { SwitchProfile(n); });
                }
            }
            if (widgets.Count > 0 || names.Count > 1) menu.AddSeparator();
            menu.Add("Export Backup…", Backup.Export);
            menu.Add("Restore from Backup…", Backup.Import);
            menu.AddSeparator();
            menu.Add("Quit " + AppName, Exit);
            menu.Show(Cursor.Position);
        }

        public static void InstallFromFile()
        {
            using (var pick = new OpenFileDialog { Title = "Install Widget from File", Filter = "C# widget (*.cs)|*.cs" })
                if (pick.ShowDialog() == DialogResult.OK) Plugins.InstallFromFile(pick.FileName);
        }

        // ---- publishing ----

        // Widgets are published by pull request on GitHub; the website explains how. The app has
        // no account and uploads nothing.
        public static void PublishWidget()
        {
            OpenWebsite("develop.html#publish");
        }

        // Versions before 1.9 could sign in to the old gallery and kept its token here. There is
        // nothing to sign in to any more, so the file is removed rather than left behind.
        static void ForgetOldAccount()
        {
            try { File.Delete(Path.Combine(DataDir, "account.dat")); }
            catch (Exception) { }
        }

        public static void OpenWebsite(string path)
        {
            try { System.Diagnostics.Process.Start(Community.Website + path); }
            catch (Exception) { }
        }

        public static void ConfirmUninstall(PluginInfo plugin)
        {
            if (AlertDialog.Confirm("Uninstall " + Plugins.DisplayName(plugin) + "?",
                "Its widgets are removed from your desktop, along with their settings.", "Uninstall"))
                Plugins.Uninstall(plugin);
        }

        static string RunCommand { get { return "\"" + Application.ExecutablePath + "\" --background"; } }

        // On only if the entry starts this exe (registry Run key, scheduled task, or MSIX startup task).
        public static bool StartWithWindows
        {
            get
            {
                if (IsPackaged) return GetPackagedAutostart();
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    if (k != null && string.Equals(k.GetValue(RunName) as string, RunCommand, StringComparison.OrdinalIgnoreCase))
                        return true;
                return HasScheduledTask();
            }
            set
            {
                if (IsPackaged) { SetPackagedAutostart(value); return; }
                SetAutostart(value, Current != null && Current.HighPriority);
            }
        }

        static bool GetPackagedAutostart()
        {
            try
            {
                var task = WaitAsync(Windows.ApplicationModel.StartupTask.GetAsync("DeskWidgetsStartup"));
                return task.State == Windows.ApplicationModel.StartupTaskState.Enabled;
            }
            catch (Exception) { return false; }
        }

        static void SetPackagedAutostart(bool enabled)
        {
            try
            {
                var task = WaitAsync(Windows.ApplicationModel.StartupTask.GetAsync("DeskWidgetsStartup"));
                if (enabled) WaitAsync(task.RequestEnableAsync());
                else task.Disable();
            }
            catch (Exception) { }
        }

        static T WaitAsync<T>(Windows.Foundation.IAsyncOperation<T> op)
        {
            using (var done = new System.Threading.ManualResetEvent(false))
            {
                op.Completed = delegate { done.Set(); };
                done.WaitOne(5000);
                return op.GetResults();
            }
        }

        // 'interactive': the user just flipped a switch, so it's a fair moment to ask Windows for
        // permission and to report what happened. False when this runs by itself at startup.
        static void SetAutostart(bool enabled, bool highPriority) { SetAutostart(enabled, highPriority, true); }

        static void SetAutostart(bool enabled, bool highPriority, bool interactive)
        {
            if (!enabled)
            {
                ClearRunKey();
                if (Current != null) Current.DeleteScheduledTask();
                return;
            }

            if (highPriority)
            {
                if (Current != null) Current.CreateScheduledTask(interactive);
                if (HasScheduledTask())
                {
                    ClearRunKey();
                }
                else
                {
                    // No task: Windows will start us from the Run key instead, which the shell
                    // holds back for several seconds on purpose. Say so rather than leave the
                    // switch looking like it did something.
                    WriteRunKey();
                    if (interactive)
                        Toast.Show("Starting the Normal Way",
                            "Without permission for a sign-in task, Windows holds Desk Widgets back a few seconds after you sign in.");
                }
            }
            else
            {
                WriteRunKey();
                if (HasRunKey())
                {
                    if (Current != null) Current.DeleteScheduledTask();
                }
            }
        }

        static void WriteRunKey()
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue(RunName, RunCommand); }
            catch (Exception) { }
        }

        static void ClearRunKey()
        {
            try { using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.DeleteValue(RunName, false); }
            catch (Exception) { }
        }

        static bool HasRunKey()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue(RunName) != null;
            }
            catch (Exception) { return false; }
        }

        static bool HasScheduledTask()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe",
                    "/query /tn \"" + TaskName + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    return p.ExitCode == 0;
                }
            }
            catch (Exception) { return false; }
        }

        // Start menu entry (so the app is searchable). Created when missing, or when the exe it
        // pointed to no longer exists (the folder was moved); never taken over by another copy.
        static void EnsureStartMenuShortcut()
        {
            string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");
            string exe = Application.ExecutablePath;
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            object shell = null, shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                Type t = shortcut.GetType();
                if (File.Exists(lnk) && File.Exists((string)t.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null)))
                    return;
                t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exe });
                t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(exe) });
                t.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "Lightweight desktop widgets" });
                t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { exe + ",0" });
                t.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            catch (Exception) { } // no Start menu entry is not worth failing startup over
            finally
            {
                if (shortcut != null) Marshal.FinalReleaseComObject(shortcut);
                if (shell != null) Marshal.FinalReleaseComObject(shell);
            }
        }

        // Stop all drawing while the PC is locked.
        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason != SessionSwitchReason.SessionLock && e.Reason != SessionSwitchReason.SessionUnlock) return;
            bool locked = e.Reason == SessionSwitchReason.SessionLock;
            if (locked) Arrange.Exit();
            foreach (var w in widgets.ToArray()) w.SetPaused(locked);
        }

        // Resolution/monitor changed: re-apply each widget's relative position.
        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            // The overlay is sized to the old desktop and the grid to the old screens.
            Arrange.Exit();
            DesktopBackdrop.Invalidate();
            foreach (var w in widgets.ToArray()) { w.Reposition(); w.BackdropChanged(); }
        }

        // New wallpaper: vibrant widgets re-sample what's behind them.
        //
        // The same notification also covers a change to the desktop's free space, which is what a
        // dock reserving room for itself does (MyDockFinder, and every other app that posts an
        // appbar). That is not a display change, so DisplaySettingsChanged never hears about it,
        // and positions are fractions of the free space — so without this the widgets stay where
        // they were and end up under the dock until something else moves them.
        void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.Desktop && e.Category != UserPreferenceCategory.General) return;
            // After the other handlers: Screen caches its working area until the same notification
            // clears it, and a dock settles its bar in more than one step.
            RunOnUi(delegate { workAreaDebounce.Stop(); workAreaDebounce.Start(); });
            if (e.Category != UserPreferenceCategory.Desktop) return;
            RefreshBackdrop();
        }

        static string WorkAreaSignature()
        {
            var sb = new StringBuilder();
            foreach (Screen s in Screen.AllScreens)
                sb.Append(s.DeviceName).Append('=').Append(s.WorkingArea).Append(';');
            return sb.ToString();
        }

        // Puts every widget back on the fraction of the free space it is kept at. Reposition only
        // moves the window — it never writes fx and fy back — so a dock coming and going leaves
        // the widgets exactly where they started.
        void WorkAreaChanged()
        {
            string now = WorkAreaSignature();
            if (now == workAreas) return;
            workAreas = now;
            Arrange.Exit(); // its overlay is the size of the old free space
            foreach (var w in widgets.ToArray()) w.Reposition();
        }

        void RefreshBackdrop()
        {
            DesktopBackdrop.RebuildAsync(delegate(Bitmap newMap, Rectangle newVirt)
            {
                RunOnUi(delegate
                {
                    DesktopBackdrop.Apply(newMap, newVirt);
                    foreach (var w in widgets.ToArray()) w.BackdropChanged();
                });
            });
        }

        // FileSystemWatcher on the Themes folder fires within ~100ms of a wallpaper change,
        // much faster than the WM_SETTINGCHANGE broadcast that UserPreferenceChanged waits for.
        void StartWallpaperWatcher()
        {
            wallpaperDebounce.Tick += delegate { wallpaperDebounce.Stop(); RefreshBackdrop(); };
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Themes");
            if (!Directory.Exists(dir)) return;
            try
            {
                wallpaperWatcher = new FileSystemWatcher(dir, "TranscodedWallpaper")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true
                };
                wallpaperWatcher.Changed += OnWallpaperFile;
                wallpaperWatcher.Created += OnWallpaperFile;
            }
            catch (Exception) { }
        }

        void OnWallpaperFile(object sender, FileSystemEventArgs e)
        {
            RunOnUi(delegate { wallpaperDebounce.Stop(); wallpaperDebounce.Start(); });
        }

        // ---- app-level settings (stored in an [app] section of widgets.ini) ----

        Section AppSection
        {
            get
            {
                var s = config.Sections.FirstOrDefault(x => x.Name == "app");
                if (s == null) { s = new Section("app") { Owner = config }; config.Sections.Insert(0, s); }
                return s;
            }
        }

        void LoadAppTheme()
        {
            string v = AppSection.Get("appearance", "system").ToLowerInvariant();
            if (v == "light") Theme.Appearance = AppTheme.Light;
            else if (v == "dark") Theme.Appearance = AppTheme.Dark;
            else Theme.Appearance = AppTheme.System;
        }

        public AppTheme AppThemeChoice
        {
            get { return Theme.Appearance; }
            set
            {
                Theme.Appearance = value;
                string name = value == AppTheme.Light ? "light" : value == AppTheme.Dark ? "dark" : "system";
                AppSection.Set("appearance", name);
            }
        }

        // High Priority: a Task Scheduler logon task (above-normal priority, no delay) instead of the
        // Run registry key, so the app starts alongside the shell rather than after it, and raises the
        // process priority while running. Adding a logon task needs permission once; without it,
        // Windows starts us from the Run key several seconds into the session instead.
        const string TaskName = "DeskWidgets";

        public bool PixelShift
        {
            get { return AppSection.GetBool("pixel_shift", false); }
            set
            {
                AppSection.Set("pixel_shift", value);
                if (value) pixelShiftTimer.Start();
                else { pixelShiftTimer.Stop(); WidgetWindow.ResetPixelShift(); foreach (var w in widgets.ToArray()) w.Reposition(); }
            }
        }

        // How the widgets were last arranged ("Block3:TopRight"), so Shuffle can pick a different
        // arrangement rather than dealing the same one again.
        internal string LastArrangement
        {
            get { return AppSection.Get("arrange_last", ""); }
            set { AppSection.Set("arrange_last", value); }
        }

        // Odds and ends that belong in [app] but don't deserve a property each (the widget area
        // of every monitor). A null value removes the key.
        internal string GetAppSetting(string key, string def) { return AppSection.Get(key, def); }

        internal void SetAppSetting(string key, string value)
        {
            if (value == null) AppSection.Remove(key);
            else AppSection.Set(key, value);
        }

        // The library's sidebar narrowed to its icons. Remembered, like the window's other choices.
        public bool SidebarCollapsed
        {
            get { return AppSection.GetBool("sidebar_collapsed", false); }
            set { AppSection.Set("sidebar_collapsed", value); }
        }

        public bool HighPriority
        {
            get { return AppSection.GetBool("high_priority", false); }
            set
            {
                AppSection.Set("high_priority", value);
                ApplyProcessPriority(value);
                SyncAutostart();
            }
        }

        void ApplyProcessPriority(bool high)
        {
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().PriorityClass =
                    high ? System.Diagnostics.ProcessPriorityClass.AboveNormal
                         : System.Diagnostics.ProcessPriorityClass.Normal;
            }
            catch (Exception) { }
        }

        // Re-applies autostart with the current high-priority preference.
        void SyncAutostart()
        {
            if (StartWithWindows)
                SetAutostart(true, HighPriority);
        }

        // Bumped whenever the task XML changes, so an existing task is rewritten once.
        const int TaskRevision = 2;

        void UpgradeScheduledTask()
        {
            if (IsPackaged) return;
            if (AppSection.GetInt("task_rev", 1) >= TaskRevision) return;
            try
            {
                if (HighPriority && HasScheduledTask()) CreateScheduledTask(false);
                AppSection.Set("task_rev", TaskRevision);
            }
            catch (Exception) { }
        }

        void CreateScheduledTask(bool allowPrompt)
        {
            try
            {
                string exe = Application.ExecutablePath;
                string xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    // No <Delay>: the whole point of the task is to be on screen before the shell
                    // has finished bringing everything else up. Starting before Explorer is safe --
                    // widgets that find no Progman to own them are rebuilt when it broadcasts
                    // TaskbarCreated (MessageWindow below).
                    "  <Triggers>\r\n" +
                    "    <LogonTrigger><Enabled>true</Enabled></LogonTrigger>\r\n" +
                    "  </Triggers>\r\n" +
                    "  <Principals>\r\n" +
                    "    <Principal><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal>\r\n" +
                    "  </Principals>\r\n" +
                    // Task Scheduler's <Priority> is not a process priority class: 0 is realtime,
                    // 1 high, 2-3 above normal, 4-6 normal. This asked for 4 and got plain Normal
                    // with normal I/O priority -- which, at sign-in, is a queue behind every other
                    // startup app. 2 is the above-normal the setting actually promises, and it
                    // raises the I/O and memory priority of the launch too, which is what makes
                    // the difference while the disk is busy.
                    "  <Settings>\r\n" +
                    "    <Priority>2</Priority>\r\n" +
                    "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                    "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                    "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                    "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                    "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                    "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                    "    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n" +
                    "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                    "  </Settings>\r\n" +
                    "  <Actions>\r\n" +
                    "    <Exec>\r\n" +
                    "      <Command>" + System.Security.SecurityElement.Escape(exe) + "</Command>\r\n" +
                    "      <Arguments>--background</Arguments>\r\n" +
                    "      <WorkingDirectory>" + System.Security.SecurityElement.Escape(Path.GetDirectoryName(exe)) + "</WorkingDirectory>\r\n" +
                    "    </Exec>\r\n" +
                    "  </Actions>\r\n" +
                    "</Task>";
                string tmp = Path.Combine(Path.GetTempPath(), "DeskWidgets_task.xml");
                File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
                string args = "/create /tn \"" + TaskName + "\" /xml \"" + tmp + "\" /f";

                // Windows only lets an administrator add a task that runs at sign-in, so this
                // fails for an ordinary account. It used to fail silently and fall back to the
                // Run key, which is exactly the slow start the setting is meant to avoid -- so
                // ask for permission once, and only when the user asked for this.
                if (!RunSchtasks(args, false) && allowPrompt && AlertDialog.Confirm("Start Earlier at Sign-in?",
                        "Only an administrator can add a sign-in task. Without one, Windows holds Desk Widgets "
                        + "back for several seconds after you sign in.", "Continue"))
                    RunSchtasks(args, true);

                try { File.Delete(tmp); } catch (Exception) { }
            }
            catch (Exception) { }
        }

        static bool RunSchtasks(string args, bool elevated)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
                {
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                if (elevated) { psi.UseShellExecute = true; psi.Verb = "runas"; }
                else psi.UseShellExecute = false;
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    // Elevated means a consent prompt the user has to answer first.
                    p.WaitForExit(elevated ? 120000 : 10000);
                    return p.HasExited && p.ExitCode == 0;
                }
            }
            catch (Exception) { return false; } // including the user dismissing the prompt
        }

        void DeleteScheduledTask()
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe",
                    "/delete /tn \"" + TaskName + "\" /f")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
                using (var p = System.Diagnostics.Process.Start(psi))
                    p.WaitForExit(5000);
            }
            catch (Exception) { }
        }

        // ---- uninstall the app itself ----

        public void UninstallApp()
        {
            if (!AlertDialog.Confirm("Uninstall Desk Widgets?",
                "This removes the app from your Start menu and startup, and deletes its settings and caches. " +
                "You can delete the app folder yourself afterwards.", "Uninstall"))
                return;

            // Remove autostart entry.
            StartWithWindows = false;

            if (!IsPackaged)
            {
                // Remove Start menu shortcut.
                try
                {
                    string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName + ".lnk");
                    if (File.Exists(lnk)) File.Delete(lnk);
                }
                catch (Exception) { }

                // Remove URL protocol registration.
                try { Registry.CurrentUser.DeleteSubKeyTree(ProtocolKey, false); }
                catch (Exception) { }
            }

            // Delete settings and caches.
            string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskWidgets");
            string localData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskWidgets");
            try { if (Directory.Exists(appData)) Directory.Delete(appData, true); }
            catch (Exception) { }
            try { if (Directory.Exists(localData)) Directory.Delete(localData, true); }
            catch (Exception) { }

            Exit();
        }

        void Exit()
        {
            if (library != null) library.Close();
            if (wallpaperWatcher != null) { wallpaperWatcher.EnableRaisingEvents = false; wallpaperWatcher.Dispose(); }
            wallpaperDebounce.Dispose();
            pixelShiftTimer.Dispose();
            workAreaDebounce.Dispose();
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            showLibraryWait.Unregister(null);
            messageWindow.DestroyHandle();
            tray.Visible = false;
            tray.Dispose();
            foreach (var w in widgets) w.Dispose();
            widgets.Clear();
            config.FlushPending();
            ExitThread();
        }

        // The app icon is embedded by build.bat (assets\app.ico).
        static Icon LoadIcon(Size size)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DeskWidgets.app.ico"))
                return size.IsEmpty ? new Icon(stream) : new Icon(stream, size);
        }

        // Hidden top-level window: owns popup menus, hears the "TaskbarCreated" broadcast after
        // Explorer restarts, and brings "open the window" requests from other threads to the UI thread.
        sealed class MessageWindow : NativeWindow
        {
            public const string Caption = "DeskWidgets.Messages"; // how a second copy finds us
            public const int UrlMessage = 0x4457; // WM_COPYDATA tag: a deskwidgets:// URL
            const int WM_OPEN_LIBRARY = 0x8001; // WM_APP + 1
            readonly int taskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
            readonly Action onExplorerRestart, onOpenLibrary;
            readonly Action<string> onUrl;

            public MessageWindow(Action onExplorerRestart, Action onOpenLibrary, Action<string> onUrl)
            {
                this.onExplorerRestart = onExplorerRestart;
                this.onOpenLibrary = onOpenLibrary;
                this.onUrl = onUrl;
                CreateHandle(new CreateParams { Caption = Caption });
            }

            public void PostOpenLibrary()
            {
                Native.PostMessage(Handle, WM_OPEN_LIBRARY, IntPtr.Zero, IntPtr.Zero);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == taskbarCreated) onExplorerRestart();
                else if (m.Msg == WM_OPEN_LIBRARY) onOpenLibrary();
                else if (m.Msg == Native.WM_COPYDATA && m.LParam != IntPtr.Zero)
                {
                    // Untrusted text from another process: bounded here, parsed strictly by Community.
                    var cds = (Native.COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(Native.COPYDATASTRUCT));
                    if (cds.dwData == (IntPtr)UrlMessage && cds.cbData > 0 && cds.cbData <= 1024 && cds.lpData != IntPtr.Zero)
                        onUrl(Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2)); // handled later, not while the sender waits
                    m.Result = (IntPtr)1;
                    return;
                }
                else if (m.Msg == Native.WM_SETTINGCHANGE && m.LParam != IntPtr.Zero &&
                         Marshal.PtrToStringUni(m.LParam) == "ImmersiveColorSet")
                    Theme.Refresh(); // Windows light/dark switch: the app's own UI follows
                base.WndProc(ref m);
            }
        }
    }
}
