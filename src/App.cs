using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Hourware
{
    sealed class Game
    {
        public readonly uint Id;
        public string Name;
        public AppEntry Info;        // null until the library has loaded, or if no longer owned
        public int Minutes;          // how long to farm, 0 = no limit
        public bool CustomTimer;     // false = follows the default timer from Settings
        public double Seconds;       // farmed so far on this timer
        public bool Auto;            // start farming when hourware starts
        public bool Wanted;          // switched on (may still be waiting for Steam)
        public bool Running;         // Steam confirmed it
        public string Note;          // last problem or result
        public bool NoteIsError;
        public Process Process;
        public int Crashes;
        public DateTime RetryAt;

        public Game(uint id, string name) { Id = id; Name = name; CustomTimer = true; }
        public double SecondsLeft { get { return Math.Max(0, Minutes * 60.0 - Seconds); } }
    }

    /// <summary>Everything that keeps running while the window is closed: tray icon, timers, idle processes.</summary>
    sealed class App : ApplicationContext
    {
        public const int MaxGames = 32; // Steam counts at most 32 games at once

        public readonly Dictionary<uint, Game> Games = new Dictionary<uint, Game>();
        public readonly Settings Settings = new Settings();
        public LibraryData Library;
        public string LibraryError;
        public bool LoadingLibrary, SteamReady;

        readonly SynchronizationContext ui;
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly HotkeyWindow hotkey;
        DateTime lastTick = DateTime.UtcNow, lastSave = DateTime.UtcNow;
        uint libraryAccount;
        Ui window;

        public static int Run(bool startInTray)
        {
            bool first;
            using (Mutex mutex = new Mutex(true, "hourware_running", out first))
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "hourware_show"))
            {
                if (!first) { show.Set(); return 0; } // already running: bring that one up instead
                Application.EnableVisualStyles();
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                App app = new App();
                RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(show,
                    delegate { app.ui.Post(delegate { app.ShowWindow(); }, null); }, null, -1, false);
                if (startInTray) Memory.Trim(); else app.ShowWindow();
                Application.Run(app);
                wait.Unregister(null);
                GC.KeepAlive(mutex);
            }
            return 0;
        }

        App()
        {
            ui = SynchronizationContext.Current;
            Settings.Load(Games);
            foreach (Game g in Games.Values)
            {
                g.Wanted = g.Auto;
                if (!g.CustomTimer) g.Minutes = Settings.DefaultMinutes;
            }

            tray = new NotifyIcon();
            tray.Icon = LoadIcon(SystemInformation.SmallIconSize);
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ToggleWindow(); };
            ContextMenu menu = new ContextMenu();
            menu.Popup += delegate { BuildMenu(menu); };
            BuildMenu(menu);
            tray.ContextMenu = menu;
            tray.Visible = true;

            hotkey = new HotkeyWindow(ToggleWindow);
            hotkey.Set(Settings.Hotkey);

            timer.Tick += delegate { Tick(); };
            timer.Start();
            Tick();
        }

        public static Icon LoadIcon(Size size)
        {
            using (System.IO.Stream s = typeof(App).Assembly.GetManifestResourceStream("hourware.ico")) return new Icon(s, size);
        }

        // ---- window and tray ----

        public void ShowWindow()
        {
            if (window == null)
            {
                window = new Ui(this);
                window.FormClosed += delegate { window = null; UpdateTimer(); ui.Post(delegate { Memory.Trim(); }, null); };
                UpdateTimer();
                if (SteamReady && Library == null) LoadLibrary();
                window.Show();
            }
            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
        }

        void ToggleWindow()
        {
            if (window != null && window.WindowState != FormWindowState.Minimized) window.Close();
            else ShowWindow();
        }

        void BuildMenu(ContextMenu menu)
        {
            menu.MenuItems.Clear();
            MenuItem open = new MenuItem("Open hourware", delegate { ShowWindow(); });
            open.DefaultItem = true;
            menu.MenuItems.Add(open);
            menu.MenuItems.Add("-");
            foreach (Game g in Farming())
            {
                Game game = g;
                MenuItem item = new MenuItem(g.Name.Replace("&", "&&") + "\t" + (g.Minutes > 0 ? Text.Time(g.SecondsLeft) + " left" : Text.Time(g.Seconds)));
                item.Checked = true;
                item.Click += delegate { Stop(game); };
                menu.MenuItems.Add(item);
            }
            menu.MenuItems.Add(new MenuItem("Start autostart games", delegate { StartAuto(); }));
            menu.MenuItems.Add(new MenuItem("Stop all", delegate { StopAll(); }));
            menu.MenuItems.Add("-");
            menu.MenuItems.Add(new MenuItem("Quit", delegate { Quit(); }));
        }

        public void Quit()
        {
            Save();
            foreach (Game g in Games.Values) EndProcess(g);
            if (window != null) window.Close();
            hotkey.Set(false);
            tray.Visible = false;
            tray.Dispose();
            ExitThread();
        }

        public void ApplySettings()
        {
            hotkey.Set(Settings.Hotkey);
            if (window != null) window.TopMost = Settings.OnTop;
            Changed();
        }

        void Changed()
        {
            Save();
            List<Game> on = Farming();
            string text = on.Count == 0 ? "hourware" : on.Count == 1 ? "hourware: " + on[0].Name : "hourware: farming " + on.Count + " games";
            tray.Text = text.Length > 63 ? text.Substring(0, 60) + "..." : text;
            if (window != null) window.Invalidate();
        }

        void Save() { lastSave = DateTime.UtcNow; Settings.Save(Games.Values); }

        // ---- library ----

        public void LoadLibrary()
        {
            if (LoadingLibrary) return;
            LoadingLibrary = true;
            LibraryError = null;
            libraryAccount = SteamInfo.AccountId;
            Thread t = new Thread(delegate()
            {
                LibraryData data = null;
                string error = null;
                try { data = LibraryData.FromHelper(Application.ExecutablePath); }
                catch (Exception e) { error = e.Message; } // shown in the window with a retry button
                ui.Post(delegate { LibraryLoaded(data, error); }, null);
            });
            t.IsBackground = true;
            t.Start();
        }

        void LibraryLoaded(LibraryData data, string error)
        {
            LoadingLibrary = false;
            LibraryError = error;
            if (data != null)
            {
                Library = data;
                foreach (Game g in Games.Values) g.Info = null;
                foreach (AppEntry a in data.Apps)
                {
                    Game g;
                    if (!Games.TryGetValue(a.Id, out g))
                    {
                        Games[a.Id] = g = new Game(a.Id, a.Name);
                        g.CustomTimer = false;
                        g.Minutes = Settings.DefaultMinutes;
                    }
                    g.Info = a;
                    g.Name = a.Name;
                }
            }
            Changed();
        }

        // ---- farming ----

        public List<Game> Farming()
        {
            List<Game> on = new List<Game>();
            foreach (Game g in Games.Values) if (g.Wanted) on.Add(g);
            on.Sort(delegate(Game a, Game b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); });
            return on;
        }

        public void Start(Game g)
        {
            if (g.Wanted) return;
            if (Farming().Count >= MaxGames) { SetNote(g, "Steam allows " + MaxGames + " games at once", true); Changed(); return; }
            if (g.Minutes > 0 && g.SecondsLeft <= 0) g.Seconds = 0;
            g.Wanted = true;
            g.Crashes = 0;
            g.RetryAt = DateTime.MinValue;
            SetNote(g, null, false);
            Tick();
            Changed();
        }

        /// <summary>Switched off by the user: the timer starts over next time.</summary>
        public void Stop(Game g)
        {
            g.Wanted = false;
            g.Seconds = 0;
            SetNote(g, null, false);
            EndProcess(g);
            Changed();
        }

        public void StopAll() { foreach (Game g in Farming()) Stop(g); }

        public void StartAuto() { foreach (Game g in new List<Game>(Games.Values)) if (g.Auto) Start(g); }

        public void SetTimer(Game g, int minutes)
        {
            g.Minutes = minutes;
            g.CustomTimer = true;
            Changed();
        }

        public void SetDefaultTimer(int minutes)
        {
            Settings.DefaultMinutes = minutes;
            foreach (Game g in Games.Values) if (!g.CustomTimer && !g.Wanted) g.Minutes = minutes;
            Changed();
        }

        public void SetAuto(Game g, bool on) { g.Auto = on; Changed(); }

        static void SetNote(Game g, string text, bool error) { g.Note = text; g.NoteIsError = error; }

        void UpdateTimer() { timer.Interval = window != null ? 1000 : 5000; }

        void Tick()
        {
            DateTime now = DateTime.UtcNow;
            // Big gaps mean the PC was asleep, and Steam doesn't count those either.
            double passed = Math.Max(0, (now - lastTick).TotalSeconds);
            if (passed > 30) passed = 0;
            lastTick = now;

            bool ready = SteamInfo.Ready, changed = ready != SteamReady;
            SteamReady = ready;
            if (ready && window != null && !LoadingLibrary && LibraryError == null && (Library == null || libraryAccount != SteamInfo.AccountId))
                LoadLibrary();

            foreach (Game g in Farming())
            {
                if (g.Running)
                {
                    g.Seconds += passed;
                    if (g.Minutes > 0 && g.SecondsLeft <= 0) { Finish(g); changed = true; }
                }
                else if (g.Process == null && ready && now >= g.RetryAt) Launch(g);
            }

            if (changed || (now - lastSave).TotalMinutes >= 2 && Farming().Count > 0) Changed();
            else if (window != null && Farming().Count > 0) window.Invalidate();
        }

        void Finish(Game g)
        {
            EndProcess(g);
            g.Wanted = false;
            g.Auto = false; // it's done, so don't start it again next time
            g.Seconds = 0;
            SetNote(g, "Done, farmed " + Text.Time(g.Minutes * 60), false);
            tray.ShowBalloonTip(5000, g.Name, "Finished farming " + Text.Time(g.Minutes * 60) + ".", ToolTipIcon.None);
        }

        void Launch(Game g)
        {
            ProcessStartInfo info = new ProcessStartInfo(Application.ExecutablePath, "--idle " + g.Id);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = true;  // closing this tells the process to end
            info.RedirectStandardOutput = true;
            Process p = new Process();
            p.StartInfo = info;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data != null) ui.Post(delegate { Reported(g, p, e.Data); }, null);
            };
            p.Exited += delegate
            {
                int code = 0;
                try { p.WaitForExit(); code = p.ExitCode; }
                catch (InvalidOperationException) { return; } // we already closed it
                ui.Post(delegate { Ended(g, p, code); }, null);
            };
            g.Process = p;
            try { p.Start(); p.BeginOutputReadLine(); }
            catch (System.ComponentModel.Win32Exception e) // usually antivirus blocking it
            {
                g.Process = null;
                g.Wanted = false;
                SetNote(g, e.Message, true);
            }
        }

        void Reported(Game g, Process p, string line)
        {
            if (g.Process != p) return;
            if (line == "ok") { g.Running = true; SetNote(g, null, false); }
            else SetNote(g, line, true);
            Changed();
        }

        void Ended(Game g, Process p, int code)
        {
            if (g.Process != p) { p.Dispose(); return; } // we stopped it ourselves
            p.Dispose();
            g.Process = null;
            g.Running = false;
            g.RetryAt = DateTime.UtcNow.AddSeconds(10);
            if (code == 3 || code == 4) g.Wanted = false;        // not owned or not accepted: no point retrying
            else if (code == 5) SetNote(g, null, false);         // Steam closed: wait for it to come back
            else if (code != 2 && ++g.Crashes > 3) { g.Wanted = false; SetNote(g, "Kept stopping, gave up", true); }
            Changed();
        }

        static void EndProcess(Game g)
        {
            Process p = g.Process;
            g.Process = null;
            g.Running = false;
            if (p == null) return;
            try { p.StandardInput.Close(); }
            catch (System.IO.IOException) { }
            catch (InvalidOperationException) { }
        }

        /// <summary>Invisible window that receives the global INSERT key.</summary>
        sealed class HotkeyWindow : NativeWindow
        {
            [DllImport("user32")] static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
            [DllImport("user32")] static extern bool UnregisterHotKey(IntPtr h, int id);
            readonly Action pressed;
            bool on;

            public HotkeyWindow(Action pressed) { this.pressed = pressed; CreateHandle(new CreateParams()); }

            public void Set(bool enable)
            {
                if (enable == on) return;
                if (enable) on = RegisterHotKey(Handle, 1, 0x4000, 0x2D);
                else { UnregisterHotKey(Handle, 1); on = false; }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0312) pressed();
                base.WndProc(ref m);
            }
        }
    }

    static class Text
    {
        public static string Time(double seconds)
        {
            int m = (int)(seconds / 60);
            if (m == 0) return (int)seconds + "s";
            if (m < 60) return m + "m";
            return m % 60 == 0 ? m / 60 + "h" : m / 60 + "h " + m % 60 + "m";
        }

        /// <summary>Reads "4", "2.5", "1:30", "1h30m" or "90m" as minutes. Plain numbers are hours. Returns -1 if it makes no sense.</summary>
        public static int ParseMinutes(string s)
        {
            s = s.Trim().ToLowerInvariant().Replace(" ", "").Replace(',', '.');
            if (s == "") return 0;
            double hours = 0, minutes = 0;
            bool ok;
            int split = s.IndexOfAny(new[] { ':', 'h' });
            if (split >= 0)
            {
                string rest = s.Substring(split + 1).TrimEnd('m');
                ok = Number(s.Substring(0, split), out hours) && (rest == "" || Number(rest, out minutes));
            }
            else if (s.EndsWith("m")) ok = Number(s.TrimEnd('m'), out minutes);
            else ok = Number(s, out hours);
            double total = hours * 60 + minutes;
            return ok && total <= 60 * 9999 ? (int)Math.Round(total) : -1;
        }

        static bool Number(string s, out double n)
        {
            return double.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n);
        }
    }
}
