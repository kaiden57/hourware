using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Hourware
{
    sealed class AppEntry
    {
        public uint Id;
        public string Name;
        public bool IsGame;       // false = software such as Wallpaper Engine
        public bool Installed;
        public int PlayedMinutes;
        public long LastPlayed;   // unix time
    }

    sealed class LibraryData
    {
        public string Persona, AvatarFile;
        public List<AppEntry> Apps = new List<AppEntry>();

        // The list is built by a second copy of hourware that exits right away ("--list").
        // Steam's library is large and can't be unloaded, so this keeps it out of the main app.

        public void Print(TextWriter to)
        {
            to.WriteLine("user\t" + Persona + "\t" + AvatarFile);
            foreach (AppEntry a in Apps)
                to.WriteLine(string.Join("\t", "app", a.Id.ToString(), a.IsGame ? "game" : "software", a.Installed ? "installed" : "-",
                    a.PlayedMinutes.ToString(), a.LastPlayed.ToString(), a.Name.Replace('\t', ' ')));
        }

        public static LibraryData FromHelper(string exe)
        {
            ProcessStartInfo info = new ProcessStartInfo(exe, "--list");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            LibraryData lib = new LibraryData();
            using (Process p = Process.Start(info))
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    string[] f = line.Split('\t');
                    if (f[0] == "error") throw new InvalidOperationException(f[1]);
                    if (f[0] == "user") { lib.Persona = f[1]; lib.AvatarFile = f[2]; }
                    if (f[0] != "app") continue;
                    AppEntry a = new AppEntry();
                    a.Id = uint.Parse(f[1]);
                    a.IsGame = f[2] == "game";
                    a.Installed = f[3] == "installed";
                    a.PlayedMinutes = int.Parse(f[4]);
                    a.LastPlayed = long.Parse(f[5]);
                    a.Name = f[6];
                    lib.Apps.Add(a);
                }
                p.WaitForExit();
                if (p.ExitCode != 0) throw new InvalidOperationException("Reading the game list failed (" + p.ExitCode + ")");
            }
            return lib;
        }
    }

    /// <summary>Builds the list of owned games from files Steam already keeps on this PC.</summary>
    static class Library
    {
        public static LibraryData Load()
        {
            string steam = SteamInfo.Path;
            LibraryData lib = new LibraryData();
            Dictionary<uint, AppEntry> known = ReadAppInfo(Path.Combine(steam, "appcache"));

            if (known.Count == 0) throw new InvalidOperationException("Couldn't read Steam's game list. Open your Steam library, then refresh.");

            using (SteamPipe pipe = SteamPipe.Open())
            {
                lib.Persona = pipe.PersonaName;
                foreach (AppEntry a in known.Values)
                    if (pipe.Owns(a.Id)) lib.Apps.Add(a);
            }

            ReadInstalled(Path.Combine(steam, @"steamapps\libraryfolders.vdf"), known);
            string account = SteamInfo.AccountId.ToString();
            string avatar = ReadPlaytime(Path.Combine(steam, @"userdata\" + account + @"\config\localconfig.vdf"), account, known);
            if (avatar != null && avatar.Length > 2)
                lib.AvatarFile = Path.Combine(steam, @"appcache\avatarcache\" + avatar.Substring(0, 2) + "\\" + avatar + "_medium.jpg");
            return lib;
        }

        public static string FindHeader(uint app)
        {
            string cache = Path.Combine(SteamInfo.Path, @"appcache\librarycache");
            string old = Path.Combine(cache, app + "_header.jpg");
            if (File.Exists(old)) return old;
            string dir = Path.Combine(cache, app.ToString());
            if (!Directory.Exists(dir)) return null;
            foreach (string name in new[] { "header.jpg", "library_header.jpg" })
            {
                string[] found = Directory.GetFiles(dir, name, SearchOption.AllDirectories);
                if (found.Length > 0) return found[0];
            }
            return null;
        }

        // ---- appinfo: names and types of every app this Steam client knows about ----

        static Dictionary<uint, AppEntry> ReadAppInfo(string appcache)
        {
            Dictionary<uint, AppEntry> found = new Dictionary<uint, AppEntry>();
            string single = Path.Combine(appcache, "appinfo.vdf"), folder = Path.Combine(appcache, "appinfo");
            List<string> files = new List<string>();
            if (File.Exists(single)) files.Add(single);
            if (Directory.Exists(folder)) files.AddRange(Directory.GetFiles(folder, "appinfo_*.vdf"));

            foreach (string f in files)
            {
                // One damaged or half-written file shouldn't hide every other game.
                try { ParseAppInfo(ReadShared(f), found); }
                catch (IOException) { }
                catch (IndexOutOfRangeException) { }
                catch (ArgumentException) { }
                catch (FormatException) { }
            }
            return found;
        }

        static void ParseAppInfo(byte[] b, Dictionary<uint, AppEntry> found)
        {
            if (b.Length < 16) return;
            uint magic = BitConverter.ToUInt32(b, 0);
            if (magic == 0x0756442A) ParseSplit(b, found);
            else if (magic == 0x07564427 || magic == 0x07564428 || magic == 0x07564429) ParseSingle(b, magic, found);
        }

        // Current layout: 256 small files. Header, entry table, key names, then the data.
        static void ParseSplit(byte[] b, Dictionary<uint, AppEntry> found)
        {
            int count = BitConverter.ToInt32(b, 0x10), tableSize = BitConverter.ToInt32(b, 0x14);
            if (count == 0) return;
            int strings = 0x2C + tableSize, data = strings + BitConverter.ToInt32(b, 0x1C);
            string[] keys = ReadKeys(b, strings, BitConverter.ToInt32(b, 0x18));
            int entrySize = tableSize / count;
            for (int i = 0; i < count; i++)
            {
                int e = 0x2C + i * entrySize;
                Add(found, BitConverter.ToUInt32(b, e), b, data + BitConverter.ToInt32(b, e + 4) + 20, keys); // 20: checksum
            }
        }

        // Older layout: everything in one appinfo.vdf.
        static void ParseSingle(byte[] b, uint magic, Dictionary<uint, AppEntry> found)
        {
            int pos = 8;
            string[] keys = null;
            if (magic == 0x07564429)
            {
                int table = (int)BitConverter.ToInt64(b, pos);
                keys = ReadKeys(b, table + 4, BitConverter.ToInt32(b, table));
                pos += 8;
            }
            int skip = magic == 0x07564427 ? 40 : 60;
            while (true)
            {
                uint id = BitConverter.ToUInt32(b, pos);
                if (id == 0) return;
                int size = BitConverter.ToInt32(b, pos + 4);
                Add(found, id, b, pos + 8 + skip, keys);
                pos += 8 + size;
            }
        }

        static string[] ReadKeys(byte[] b, int pos, int count)
        {
            string[] keys = new string[count];
            for (int i = 0; i < count; i++) keys[i] = CString(b, ref pos);
            return keys;
        }

        static void Add(Dictionary<uint, AppEntry> found, uint id, byte[] b, int pos, string[] keys)
        {
            string name = null, type = null;
            Walk(b, ref pos, keys, 0, false, ref name, ref type);
            if (string.IsNullOrEmpty(name) || type == null) return;
            type = type.ToLowerInvariant();
            if (type != "game" && type != "application") return;
            AppEntry a = new AppEntry();
            a.Id = id; a.Name = name; a.IsGame = type == "game";
            found[id] = a;
        }

        // Binary key/values. We only want appinfo > common > name and type.
        static void Walk(byte[] b, ref int pos, string[] keys, int depth, bool inCommon, ref string name, ref string type)
        {
            while (true)
            {
                byte t = b[pos++];
                if (t == 8) return;
                string key;
                if (keys != null) { key = keys[BitConverter.ToInt32(b, pos)]; pos += 4; }
                else key = CString(b, ref pos);

                switch (t)
                {
                    case 0:
                        Walk(b, ref pos, keys, depth + 1, depth == 1 && key == "common", ref name, ref type);
                        break;
                    case 1:
                        string v = CString(b, ref pos);
                        if (inCommon && depth == 2)
                        {
                            if (key == "name") name = v;
                            else if (key == "type") type = v;
                        }
                        break;
                    case 2: case 3: case 4: case 6: pos += 4; break;
                    case 7: case 10: pos += 8; break;
                    default: throw new FormatException("Unknown value type " + t);
                }
                if (depth == 0) return;
            }
        }

        static string CString(byte[] b, ref int pos)
        {
            int end = Array.IndexOf(b, (byte)0, pos);
            if (end < 0) throw new FormatException("Unterminated text");
            string s = Encoding.UTF8.GetString(b, pos, end - pos);
            pos = end + 1;
            return s;
        }

        // ---- text key/values: installed games and playtime ----

        static void ReadInstalled(string file, Dictionary<uint, AppEntry> known)
        {
            ReadText(file, delegate(List<string> path, string key, string value)
            {
                AppEntry a; uint id;
                if (path.Count == 3 && Is(path[2], "apps") && uint.TryParse(key, out id) && known.TryGetValue(id, out a))
                    a.Installed = true;
            });
        }

        // Fills in playtime and returns the name of the user's avatar file.
        static string ReadPlaytime(string file, string account, Dictionary<uint, AppEntry> known)
        {
            string avatar = null;
            ReadText(file, delegate(List<string> path, string key, string value)
            {
                int n = path.Count;
                AppEntry a; uint id; long v;
                if (n > 1 && Is(key, "avatar") && path[n - 1] == account && Is(path[n - 2], "friends")) { avatar = value; return; }
                if (n < 3 || !Is(path[n - 2], "apps") || !Is(path[n - 3], "steam")) return;
                if (!uint.TryParse(path[n - 1], out id) || !known.TryGetValue(id, out a) || !long.TryParse(value, out v)) return;
                if (Is(key, "Playtime")) a.PlayedMinutes = (int)v;
                else if (Is(key, "LastPlayed")) a.LastPlayed = v;
            });
            return avatar;
        }

        static bool Is(string a, string b) { return a.Equals(b, StringComparison.OrdinalIgnoreCase); }

        static void ReadText(string file, Action<List<string>, string, string> onValue)
        {
            string s;
            try { s = Encoding.UTF8.GetString(ReadShared(file)); }
            catch (IOException) { return; }

            List<string> path = new List<string>();
            string key = null;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"')
                {
                    sb.Length = 0;
                    for (i++; i < s.Length && s[i] != '"'; i++)
                    {
                        if (s[i] == '\\' && i + 1 < s.Length) i++;
                        sb.Append(s[i]);
                    }
                    if (key == null) key = sb.ToString();
                    else { onValue(path, key, sb.ToString()); key = null; }
                }
                else if (c == '{') { path.Add(key ?? ""); key = null; }
                else if (c == '}' && path.Count > 0) path.RemoveAt(path.Count - 1);
            }
        }

        // Steam may have the file open for writing.
        static byte[] ReadShared(string file)
        {
            using (FileStream f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (MemoryStream m = new MemoryStream())
            {
                f.CopyTo(m);
                return m.ToArray();
            }
        }
    }
}
