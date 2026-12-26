using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Win32;

namespace Hourware
{
    /// <summary>Saved choices. Lives in %APPDATA%\hourware\config.txt, one tab-separated item per line.</summary>
    sealed class Settings
    {
        public int Accent, Sort, DefaultMinutes;
        public bool CloseToTray = true, Hotkey = true, OnTop, ShowSoftware, InstalledOnly;

        static string Folder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "hourware"); } }
        static string FileName { get { return Path.Combine(Folder, "config.txt"); } }

        public void Load(Dictionary<uint, Game> games)
        {
            if (!File.Exists(FileName)) return;
            foreach (string line in File.ReadAllLines(FileName))
            {
                string[] p = line.Split('\t');
                if (p[0] == "game" && p.Length == 6) LoadGame(p, games);
                else if (p.Length == 2) LoadOption(p[0], p[1]);
            }
        }

        void LoadOption(string key, string value)
        {
            int n;
            if (!int.TryParse(value, out n)) return;
            switch (key)
            {
                case "accent": Accent = n; break;
                case "sort": Sort = n; break;
                case "defaultMinutes": DefaultMinutes = Math.Max(0, n); break;
                case "closeToTray": CloseToTray = n != 0; break;
                case "hotkey": Hotkey = n != 0; break;
                case "onTop": OnTop = n != 0; break;
                case "showSoftware": ShowSoftware = n != 0; break;
                case "installedOnly": InstalledOnly = n != 0; break;
            }
        }

        static void LoadGame(string[] p, Dictionary<uint, Game> games)
        {
            uint id; int minutes; double seconds;
            if (!uint.TryParse(p[1], out id) || !int.TryParse(p[2], out minutes)) return;
            if (!double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)) return;
            Game g = new Game(id, p[5]);
            g.Minutes = Math.Max(0, minutes);
            g.CustomTimer = minutes >= 0;
            g.Seconds = Math.Max(0, seconds);
            g.Auto = p[4] == "1";
            games[id] = g;
        }

        public void Save(IEnumerable<Game> games)
        {
            List<string> lines = new List<string>();
            lines.Add("accent\t" + Accent);
            lines.Add("sort\t" + Sort);
            lines.Add("defaultMinutes\t" + DefaultMinutes);
            lines.Add("closeToTray\t" + (CloseToTray ? 1 : 0));
            lines.Add("hotkey\t" + (Hotkey ? 1 : 0));
            lines.Add("onTop\t" + (OnTop ? 1 : 0));
            lines.Add("showSoftware\t" + (ShowSoftware ? 1 : 0));
            lines.Add("installedOnly\t" + (InstalledOnly ? 1 : 0));
            foreach (Game g in games)
                if (g.Auto || g.CustomTimer || g.Seconds > 0)
                    lines.Add(string.Join("\t", "game", g.Id.ToString(), g.CustomTimer ? g.Minutes.ToString() : "-1", // -1: follows the default timer
                        g.Seconds.ToString("0", CultureInfo.InvariantCulture), g.Auto ? "1" : "0", g.Name.Replace('\t', ' ')));
            try
            {
                Directory.CreateDirectory(Folder);
                string temp = FileName + ".new";
                File.WriteAllLines(temp, lines.ToArray());
                if (File.Exists(FileName)) File.Replace(temp, FileName, null);
                else File.Move(temp, FileName);
            }
            catch (IOException) { }                 // disk full or file locked: keep farming, try again next save
            catch (UnauthorizedAccessException) { }
        }

        // ---- Start with Windows ----

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static string RunCommand { get { return "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --tray"; } }

        public static bool StartWithWindows
        {
            get
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && string.Equals(k.GetValue("hourware") as string, RunCommand, StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("hourware", RunCommand);
                    else k.DeleteValue("hourware", false);
                }
            }
        }
    }
}
