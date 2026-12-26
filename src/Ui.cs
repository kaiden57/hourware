using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Hourware
{
    /// <summary>
    /// The menu. Everything is drawn by hand in OnPaint, and each clickable thing registers itself
    /// as it is drawn. The whole window is thrown away when closed, so it costs nothing in the tray.
    /// </summary>
    sealed class Ui : Form
    {
        const int W = 880, H = 580, Side = 172, Left_ = 188, Right_ = 864, RowH = 60;

        static readonly Color Bg = Color.FromArgb(14, 14, 18), SideBg = Color.FromArgb(18, 18, 23), Card = Color.FromArgb(23, 23, 29),
            CardHot = Color.FromArgb(29, 29, 37), Field = Color.FromArgb(32, 32, 41), FieldHot = Color.FromArgb(42, 42, 54),
            Line = Color.FromArgb(37, 37, 46), Fg = Color.FromArgb(232, 232, 238), Dim = Color.FromArgb(142, 142, 158), Bad = Color.FromArgb(255, 107, 107);
        static readonly Color[] Accents = {
            Color.FromArgb(169, 112, 255), Color.FromArgb(255, 77, 94), Color.FromArgb(91, 227, 125),
            Color.FromArgb(77, 163, 255), Color.FromArgb(255, 107, 193), Color.FromArgb(255, 160, 71) };
        static readonly string[] Sorts = { "Most played", "Recent", "A-Z" };

        struct Hit { public Rectangle Area; public string Id; public Action Click; }

        readonly App app;
        readonly float scale;
        readonly Font body, bold, small, title;
        readonly List<Hit> hits = new List<Hit>();
        readonly Dictionary<string, float> slides = new Dictionary<string, float>();
        readonly Dictionary<uint, Bitmap> art = new Dictionary<uint, Bitmap>();
        readonly Timer animation = new Timer();
        Bitmap avatar;
        string avatarFile;

        Graphics g;
        Rectangle clip;          // clicks outside this don't count (used by the scrolling list)
        bool animating;
        string hot;              // id of the thing under the mouse
        int page;
        float scroll, scrollGoal, maxScroll;
        bool draggingBar;
        float dragOffset;
        string search = "", editing, edit = "";
        Action<int> editDone;

        Color Accent { get { return Accents[Math.Max(0, Math.Min(Accents.Length - 1, app.Settings.Accent))]; } }

        public Ui(App app)
        {
            this.app = app;
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) scale = screen.DpiX / 96f;
            Text = "hourware";
            Icon = App.LoadIcon(new Size(32, 32));
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(W), S(H));
            TopMost = app.Settings.OnTop;
            BackColor = Bg;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
            body = new Font("Segoe UI", S(13), GraphicsUnit.Pixel);
            bold = new Font("Segoe UI Semibold", S(13), GraphicsUnit.Pixel);
            small = new Font("Segoe UI", S(11.5f), GraphicsUnit.Pixel);
            title = new Font("Segoe UI Semibold", S(20), GraphicsUnit.Pixel);
            animation.Interval = 15;
            animation.Tick += delegate { Invalidate(); };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                animation.Dispose();
                foreach (Bitmap b in art.Values) if (b != null) b.Dispose();
                art.Clear();
                if (avatar != null) avatar.Dispose();
                body.Dispose(); bold.Dispose(); small.Dispose(); title.Dispose();
                if (Icon != null) Icon.Dispose();
            }
            base.Dispose(disposing);
        }

        // ---- drawing helpers. Positions are in 100% units and scaled here. ----

        int S(float v) { return (int)Math.Round(v * scale); }
        Rectangle R(float x, float y, float w, float h) { return new Rectangle(S(x), S(y), S(x + w) - S(x), S(y + h) - S(y)); }

        void Box(Rectangle r, float radius, Color c)
        {
            using (SolidBrush b = new SolidBrush(c))
            using (GraphicsPath p = Round(r, S(radius))) g.FillPath(b, p);
        }

        static GraphicsPath Round(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d < 2) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        const TextFormatFlags Plain = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter
            | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping;

        void Write(string s, Font f, Color c, Rectangle r, TextFormatFlags align = TextFormatFlags.Left)
        {
            TextRenderer.DrawText(g, s, f, r, c, Plain | align);
        }

        int WidthOf(string s, Font f) { return TextRenderer.MeasureText(g, s, f, new Size(9999, 99), Plain).Width; }

        /// <summary>Makes an area clickable and says whether the mouse is on it.</summary>
        bool Button(string id, Rectangle r, Action click)
        {
            Hit h = new Hit();
            h.Area = Rectangle.Intersect(r, clip);
            h.Id = id;
            h.Click = click;
            if (h.Area.Width > 0 && h.Area.Height > 0) hits.Add(h); // no click action = only lights up
            return hot == id;
        }

        void TextButton(string id, Rectangle r, string label, Color color, Action click)
        {
            Box(r, 5, Button(id, r, click) ? FieldHot : Field);
            Write(label, small, color, r, TextFormatFlags.HorizontalCenter);
        }

        void Switch(string id, float x, float y, bool on, Action click)
        {
            float pos, goal = on ? 1 : 0;
            if (!slides.TryGetValue(id, out pos)) pos = goal;
            pos = Math.Abs(goal - pos) < 0.02f ? goal : pos + (goal - pos) * 0.3f;
            slides[id] = pos;
            if (pos != goal) animating = true;

            Rectangle r = R(x, y, 36, 20);
            bool over = Button(id, Rectangle.Inflate(r, S(6), S(8)), click);
            Box(r, 10, Mix(over ? FieldHot : Field, Accent, pos));
            Box(R(x + 3 + 16 * pos, y + 3, 14, 14), 7, Mix(Dim, Color.White, pos));
        }

        static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        /// <summary>[-] 4h [+] control. Clicking the middle lets you type any time.</summary>
        void TimerBox(string id, float x, float y, int minutes, Action<int> set)
        {
            Rectangle all = R(x, y, 108, 26);
            Box(all, 5, Field);
            if (editing == id)
            {
                using (Pen p = new Pen(Accent, S(1)))
                using (GraphicsPath path = Round(new Rectangle(all.X, all.Y, all.Width - 1, all.Height - 1), S(5))) g.DrawPath(p, path);
                Button(id, all, delegate { });
                Write(edit + "|", body, Fg, all, TextFormatFlags.HorizontalCenter);
                return;
            }
            Rectangle less = R(x, y, 26, 26), more = R(x + 82, y, 26, 26), mid = R(x + 26, y, 56, 26);
            if (Button(id + "-", less, delegate { set(minutes <= 60 ? 0 : (minutes - 1) / 60 * 60); })) Box(less, 5, FieldHot);
            if (Button(id + "+", more, delegate { set(Math.Min(60 * 9999, (minutes / 60 + 1) * 60)); })) Box(more, 5, FieldHot);
            bool over = Button(id, mid, delegate
            {
                editing = id;
                edit = minutes == 0 ? "" : Hourware.Text.Time(minutes * 60).Replace(" ", "");
                editDone = set;
            });
            Write("−", body, Dim, less, TextFormatFlags.HorizontalCenter);
            Write("+", body, Dim, more, TextFormatFlags.HorizontalCenter);
            Write(minutes == 0 ? "no limit" : Hourware.Text.Time(minutes * 60), small, over ? Accent : minutes == 0 ? Dim : Fg, mid, TextFormatFlags.HorizontalCenter);
        }

        // ---- painting ----

        protected override void OnPaint(PaintEventArgs e)
        {
            g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            hits.Clear();
            clip = ClientRectangle;
            animating = false;
            g.Clear(Bg);

            if (page == 0) GamesPage();
            else if (page == 1) FarmingPage();
            else SettingsPage();
            Sidebar();
            WindowButtons();

            using (LinearGradientBrush b = new LinearGradientBrush(R(-1, 0, W + 2, 2), Accent, Mix(Accent, Bg, 0.85f), 0f)) g.FillRectangle(b, R(0, 0, W, 2));
            if (animation.Enabled != animating) animation.Enabled = animating;
        }

        void Sidebar()
        {
            using (SolidBrush b = new SolidBrush(SideBg)) g.FillRectangle(b, R(0, 0, Side, H));
            using (SolidBrush b = new SolidBrush(Line)) g.FillRectangle(b, R(Side - 1, 0, 1, H));

            int hour = WidthOf("hour", title);
            Rectangle logo = R(20, 20, 140, 30);
            Write("hour", title, Fg, logo);
            Write("ware", title, Accent, new Rectangle(logo.X + hour, logo.Y, logo.Width - hour, logo.Height));

            int farming = app.Farming().Count;
            Tab(0, 76, "Games", null);
            Tab(1, 112, "Farming", farming > 0 ? farming.ToString() : null);
            Tab(2, 148, "Settings", null);

            Rectangle pic = R(16, H - 52, 34, 34);
            LoadAvatar(pic.Width);
            Box(pic, 6, Field);
            if (avatar != null)
                using (TextureBrush t = new TextureBrush(avatar))
                using (GraphicsPath p = Round(pic, S(6))) { t.TranslateTransform(pic.X, pic.Y); g.FillPath(t, p); }
            string name = app.Library != null && app.Library.Persona != null ? app.Library.Persona : "Steam";
            Write(name, bold, Fg, R(58, H - 54, Side - 68, 20));
            Box(R(58, H - 27, 6, 6), 3, app.SteamReady ? Color.FromArgb(91, 227, 125) : Bad);
            Write(app.SteamReady ? "connected" : "not running", small, Dim, R(69, H - 33, Side - 78, 18));
        }

        void Tab(int index, float y, string label, string badge)
        {
            Rectangle r = R(12, y, Side - 24, 32);
            bool over = Button("tab" + index, r, delegate { page = index; scroll = scrollGoal = 0; }), on = page == index;
            if (on || over) Box(r, 6, on ? Field : Card);
            if (on) Box(R(12, y + 8, 3, 16), 1.5f, Accent);
            Write(label, on ? bold : body, on || over ? Fg : Dim, R(28, y, 100, 32));
            if (badge == null) return;
            Rectangle b = R(Side - 46, y + 7, 26, 18);
            Box(b, 9, Accent);
            Write(badge, small, Bg, b, TextFormatFlags.HorizontalCenter);
        }

        void WindowButtons()
        {
            Rectangle min = R(W - 72, 10, 28, 24), close = R(W - 40, 10, 28, 24);
            if (Button("min", min, delegate { WindowState = FormWindowState.Minimized; })) Box(min, 5, Field);
            if (Button("close", close, CloseClicked)) Box(close, 5, Field);
            Color a = hot == "min" ? Fg : Dim, b = hot == "close" ? Fg : Dim;
            using (Pen p = new Pen(a, 1.3f * scale)) g.DrawLine(p, S(W - 63), S(22), S(W - 53), S(22));
            using (Pen p = new Pen(b, 1.3f * scale))
            {
                g.DrawLine(p, S(W - 31), S(17), S(W - 21), S(27));
                g.DrawLine(p, S(W - 21), S(17), S(W - 31), S(27));
            }
        }

        void CloseClicked() { if (app.Settings.CloseToTray) Close(); else app.Quit(); }

        void GamesPage()
        {
            Write("Games", title, Fg, R(Left_, 18, 200, 32));

            Rectangle box = R(Left_, 62, 290, 32);
            Button("search", box, delegate { });
            Box(box, 6, hot == "search" ? CardHot : Card);
            Write(search == "" ? "Type to search" : search + "|", body, search == "" ? Dim : Fg, R(Left_ + 12, 62, 240, 32));
            if (search != "") TextButton("clear", R(Left_ + 256, 67, 26, 22), "x", Dim, delegate { search = ""; });

            Settings set = app.Settings;
            TextButton("sort", R(Right_ - 316, 62, 116, 32), "Sort: " + Sorts[set.Sort % Sorts.Length], Fg,
                delegate { set.Sort = (set.Sort + 1) % Sorts.Length; app.ApplySettings(); });
            TextButton("installed", R(Right_ - 192, 62, 110, 32), set.InstalledOnly ? "Installed only" : "All games", set.InstalledOnly ? Accent : Fg,
                delegate { set.InstalledOnly = !set.InstalledOnly; scrollGoal = 0; app.ApplySettings(); });
            TextButton("refresh", R(Right_ - 74, 62, 74, 32), app.LoadingLibrary ? "Loading" : "Refresh", Fg, delegate { app.LoadLibrary(); });

            if (app.Library == null)
            {
                if (!app.SteamReady)
                    Message("Steam isn't running", "Open Steam and sign in. Your games will show up here by themselves.", "Open Steam",
                        delegate { Process.Start("steam://open/main"); });
                else if (app.LibraryError != null) Message("Couldn't load your games", app.LibraryError, "Try again", delegate { app.LoadLibrary(); });
                else Message("Loading your games", "", null, null);
                return;
            }

            List<Game> list = new List<Game>();
            foreach (Game x in app.Games.Values)
            {
                if (x.Info == null || !x.Info.IsGame && !set.ShowSoftware || set.InstalledOnly && !x.Info.Installed) continue;
                if (search != "" && x.Name.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                list.Add(x);
            }
            list.Sort(delegate(Game a, Game b)
            {
                int c = set.Sort == 0 ? b.Info.PlayedMinutes.CompareTo(a.Info.PlayedMinutes) : set.Sort == 1 ? b.Info.LastPlayed.CompareTo(a.Info.LastPlayed) : 0;
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            if (list.Count == 0) { Message("No games match", "Try another search or show all games.", null, null); return; }
            Rows(list);
        }

        void FarmingPage()
        {
            Write("Farming", title, Fg, R(Left_, 18, 200, 32));
            List<Game> list = app.Farming();
            if (list.Count == 0) { Message("Nothing is farming", "Switch a game on in the Games tab and it will show up here.", null, null); return; }
            double total = 0;
            foreach (Game x in list) total += x.Seconds;
            Write(list.Count + (list.Count == 1 ? " game, " : " games, ") + Hourware.Text.Time(total) + " farmed", body, Dim, R(Left_, 62, 400, 32));
            TextButton("stopall", R(Right_ - 90, 62, 90, 32), "Stop all", Fg, app.StopAll);
            Rows(list);
        }

        void Message(string head, string text, string button, Action click)
        {
            Write(head, title, Fg, R(Left_, 230, Right_ - Left_, 32), TextFormatFlags.HorizontalCenter);
            Write(text, body, Dim, R(Left_, 264, Right_ - Left_, 24), TextFormatFlags.HorizontalCenter);
            if (button != null) TextButton("message", R((Left_ + Right_) / 2 - 60, 302, 120, 34), button, Fg, click);
        }

        void Rows(List<Game> list)
        {
            const float top = 128, bottom = H - 12;
            Write("TIMER", small, Dim, R(Right_ - 226, 102, 108, 20), TextFormatFlags.HorizontalCenter);
            Write("AUTOSTART", small, Dim, R(Right_ - 122, 102, 72, 20), TextFormatFlags.HorizontalCenter);
            Write("FARM", small, Dim, R(Right_ - 52, 102, 44, 20), TextFormatFlags.HorizontalCenter);

            maxScroll = Math.Max(0, list.Count * RowH - (bottom - top));
            scrollGoal = Math.Max(0, Math.Min(maxScroll, scrollGoal));
            if (Math.Abs(scrollGoal - scroll) < 0.5f) scroll = scrollGoal;
            else { scroll += (scrollGoal - scroll) * 0.35f; animating = true; }

            Rectangle view = R(Left_, top, Right_ - Left_ + 14, bottom - top);
            clip = view;
            g.SetClip(view);
            for (int i = (int)(scroll / RowH); i < list.Count; i++)
            {
                float y = top + i * RowH - scroll;
                if (y > bottom) break;
                Row(list[i], y);
            }
            if (maxScroll > 0)
            {
                float track = bottom - top, size = Math.Max(30, track * track / (track + maxScroll)), at = top + (track - size) * scroll / maxScroll;
                bool over = Button("bar", R(Right_ + 2, at, 12, size), delegate { });
                Box(R(Right_ + 5, at, 4, size), 2, over || draggingBar ? Dim : FieldHot);
            }
            g.ResetClip();
            clip = ClientRectangle;
        }

        void Row(Game x, float y)
        {
            Rectangle r = R(Left_, y, Right_ - Left_, RowH - 6);
            string id = "game" + x.Id;
            Button(id + "row", r, null);
            Box(r, 7, hot != null && hot.StartsWith(id) && (hot.Length == id.Length || !char.IsDigit(hot[id.Length])) ? CardHot : Card);

            Rectangle pic = R(Left_ + 7, y + 6, 90, 42);
            Bitmap b = Art(x.Id, pic.Size);
            if (b != null) g.DrawImage(b, pic); else Box(pic, 4, Field);

            float text = Left_ + 109, width = Right_ - 240 - text;
            Write(x.Name, bold, Fg, R(text, y + 7, width, 20));
            Color c = Dim;
            string status;
            if (x.Note != null) { status = x.Note; c = x.NoteIsError ? Bad : Accent; }
            else if (x.Running)
            {
                c = Accent;
                status = "Farming, " + Hourware.Text.Time(x.Seconds) + (x.Minutes > 0 ? " done, " + Hourware.Text.Time(x.SecondsLeft) + " left" : "");
            }
            else if (x.Wanted) status = app.SteamReady ? "Starting" : "Waiting for Steam";
            else if (x.Info == null || x.Info.PlayedMinutes == 0) status = "Never played";
            else status = (x.Info.PlayedMinutes / 60.0).ToString("0.0") + " hours played";
            Write(status, small, c, R(text, y + 27, width, 18));

            TimerBox(id + "time", Right_ - 226, y + 14, x.Minutes, delegate(int m) { app.SetTimer(x, m); });

            Rectangle auto = R(Right_ - 108, y + 14, 44, 26);
            bool over = Button(id + "auto", auto, delegate { app.SetAuto(x, !x.Auto); });
            Box(auto, 5, x.Auto ? Mix(Card, Accent, over ? 0.35f : 0.25f) : over ? FieldHot : Field);
            Write(x.Auto ? "on" : "off", small, x.Auto ? Mix(Accent, Color.White, 0.35f) : Dim, auto, TextFormatFlags.HorizontalCenter);

            Switch(id, Right_ - 48, y + 17, x.Wanted, delegate { if (x.Wanted) app.Stop(x); else app.Start(x); });

            if (x.Wanted && x.Minutes > 0)
            {
                float done = (float)Math.Min(1, x.Seconds / (x.Minutes * 60.0));
                Box(R(text, y + 47, width, 2), 1, Field);
                if (done > 0) Box(R(text, y + 47, Math.Max(2, width * done), 2), 1, Accent);
            }
        }

        void SettingsPage()
        {
            Settings s = app.Settings;
            Write("Settings", title, Fg, R(Left_, 18, 200, 32));
            float y = 66;
            bool boot = Settings.StartWithWindows;
            Option(ref y, "boot", "Start with Windows", "Opens hidden in the tray and farms every game with autostart on", boot, delegate { Settings.StartWithWindows = !boot; });
            Option(ref y, "tray", "Closing keeps it running", "The X hides hourware in the tray. Quit from the tray icon", s.CloseToTray, delegate { s.CloseToTray = !s.CloseToTray; });
            Option(ref y, "key", "INSERT key shows and hides the menu", "Works in any program, but that program won't get the key", s.Hotkey, delegate { s.Hotkey = !s.Hotkey; });
            Option(ref y, "top", "Stay on top of other windows", null, s.OnTop, delegate { s.OnTop = !s.OnTop; });
            Option(ref y, "soft", "List software too", "Things like Wallpaper Engine, not just games", s.ShowSoftware, delegate { s.ShowSoftware = !s.ShowSoftware; });

            OptionBack(y, "Default timer", "For games you haven't set a timer on. Type 2.5, 90m or 1:30");
            TimerBox("default", Right_ - 122, y + 13, s.DefaultMinutes, app.SetDefaultTimer);
            y += 58;

            OptionBack(y, "Accent color", null);
            for (int i = 0; i < Accents.Length; i++)
            {
                int n = i;
                float x = Right_ - 34 - (Accents.Length - 1 - i) * 28;
                if (s.Accent == i) Box(R(x - 3, y + 14, 24, 24), 12, Fg);
                if (s.Accent == i) Box(R(x - 1, y + 16, 20, 20), 10, Card);
                Button("accent" + i, R(x - 4, y + 12, 28, 28), delegate { s.Accent = n; app.ApplySettings(); });
                Box(R(x + 1, y + 18, 16, 16), 8, Accents[i]);
            }
            Write("hourware " + Program.Version, small, Dim, R(Left_, H - 36, Right_ - Left_, 18));
        }

        void OptionBack(float y, string name, string about)
        {
            Box(R(Left_, y, Right_ - Left_, 52), 7, Card);
            Write(name, bold, Fg, R(Left_ + 14, about == null ? y + 16 : y + 7, 480, 20));
            if (about != null) Write(about, small, Dim, R(Left_ + 14, y + 27, 500, 18));
        }

        void Option(ref float y, string id, string name, string about, bool on, Action flip)
        {
            OptionBack(y, name, about);
            Switch(id, Right_ - 50, y + 16, on, delegate { flip(); app.ApplySettings(); });
            y += 58;
        }

        // ---- pictures, loaded when first seen and kept small ----

        Bitmap Art(uint id, Size size)
        {
            Bitmap b;
            if (art.TryGetValue(id, out b)) return b;
            if (art.Count >= 80)
            {
                foreach (Bitmap old in art.Values) if (old != null) old.Dispose();
                art.Clear();
            }
            return art[id] = LoadPicture(Hourware.Library.FindHeader(id), size);
        }

        void LoadAvatar(int size)
        {
            string file = app.Library == null ? null : app.Library.AvatarFile;
            if (file == avatarFile) return;
            avatarFile = file;
            if (avatar != null) avatar.Dispose();
            avatar = LoadPicture(file, new Size(size, size));
        }

        static Bitmap LoadPicture(string file, Size size)
        {
            if (file == null || !File.Exists(file)) return null;
            try
            {
                using (MemoryStream data = new MemoryStream(File.ReadAllBytes(file)))
                using (Image full = Image.FromStream(data))
                {
                    Bitmap b = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
                    using (Graphics to = Graphics.FromImage(b))
                    {
                        to.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        to.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        to.DrawImage(full, new Rectangle(Point.Empty, size));
                    }
                    return b;
                }
            }
            catch (IOException) { return null; }
            catch (ArgumentException) { return null; } // not a real picture
        }

        // ---- mouse and keyboard ----

        int HitAt(Point p)
        {
            for (int i = hits.Count - 1; i >= 0; i--) if (hits[i].Area.Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (draggingBar)
            {
                const float top = 128, track = H - 12 - top;
                float size = Math.Max(30, track * track / (track + maxScroll));
                scroll = scrollGoal = Math.Max(0, Math.Min(maxScroll, (e.Y / scale - dragOffset - top) / (track - size) * maxScroll));
                Invalidate();
                return;
            }
            int i = HitAt(e.Location);
            string id = i < 0 ? null : hits[i].Id;
            Cursor = id == null || id == "bar" || hits[i].Click == null ? Cursors.Default : id == "search" ? Cursors.IBeam : Cursors.Hand;
            if (id != hot) { hot = id; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { hot = null; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            int i = HitAt(e.Location);
            Hit h = i < 0 ? new Hit() : hits[i];
            if (editing != null && h.Id != editing) EndEdit(true);
            if (h.Click == null)
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // drag the window from any empty spot
                return;
            }
            if (h.Id == "bar") { draggingBar = true; dragOffset = (e.Y - h.Area.Y) / scale; }
            else h.Click();
            if (!IsDisposed) Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e) { draggingBar = false; Invalidate(); }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            scrollGoal = Math.Max(0, Math.Min(maxScroll, scrollGoal - e.Delta / 120f * RowH * 1.5f));
            Invalidate();
        }

        void EndEdit(bool keep)
        {
            int minutes = Hourware.Text.ParseMinutes(edit);
            editing = null;
            if (keep && minutes >= 0) editDone(minutes);
            Invalidate();
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            e.Handled = true;
            char c = e.KeyChar;
            if (editing != null)
            {
                if (c == '\r') EndEdit(true);
                else if (c == 27) EndEdit(false);
                else if (c == '\b') { if (edit.Length > 0) edit = edit.Substring(0, edit.Length - 1); }
                else if (edit.Length < 8 && "0123456789.,:hmHM".IndexOf(c) >= 0) edit += c;
            }
            else if (c == 27) { if (page == 0 && search != "") search = ""; else CloseClicked(); }
            else if (page == 0)
            {
                if (c == '\b') { if (search.Length > 0) search = search.Substring(0, search.Length - 1); }
                else if (!char.IsControl(c) && search.Length < 40) search += c;
                scroll = scrollGoal = 0;
            }
            if (!IsDisposed) Invalidate();
        }

        [DllImport("user32")] static extern bool ReleaseCapture();
        [DllImport("user32")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.Style |= 0x20000;      // lets the taskbar button minimize it
                p.ClassStyle |= 0x20000; // shadow
                return p;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2;
            DwmSetWindowAttribute(Handle, 33, ref round, 4); // rounded corners on Windows 11, ignored on 10
        }
    }
}
