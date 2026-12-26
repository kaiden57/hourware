using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Hourware
{
    static class Program
    {
        public const string Version = "1.0.0";

        // hourware.exe               open the menu
        // hourware.exe --tray        start hidden in the tray (used by "Start with Windows")
        // hourware.exe --list        print owned games and exit (the menu reads this)
        // hourware.exe --idle <id>   internal: the small process that stands in for one game
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--idle") return Idle(args[1]);
            Environment.SetEnvironmentVariable("SteamAppId", null);
            if (args.Length == 1 && args[0] == "--list") return List();
            return RunApp(args.Length > 0 && args[0] == "--tray");
        }

        // Kept separate so the idle processes never load the UI libraries.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static int RunApp(bool tray) { return App.Run(tray); }

        static int List()
        {
            using (System.IO.StreamWriter to = new System.IO.StreamWriter(Console.OpenStandardOutput())) // UTF-8
            {
                try { Library.Load().Print(to); }
                catch (Exception e) { to.WriteLine("error\t" + e.Message.Replace('\t', ' ')); } // shown in the menu
            }
            return 0;
        }

        /// <summary>
        /// Connects to Steam as one game and waits. Prints "ok" once Steam accepts it.
        /// Ends when the main app closes our input (or dies), or when Steam exits.
        /// </summary>
        static int Idle(string idText)
        {
            uint app;
            if (!uint.TryParse(idText, out app) || app == 0) return 1;
            Environment.SetEnvironmentVariable("SteamAppId", idText);
            try
            {
                int steam = SteamInfo.Pid;
                using (SteamPipe pipe = SteamPipe.Open())
                using (ManualResetEvent stop = new ManualResetEvent(false))
                {
                    if (!pipe.Owns(app)) return Say("You don't own this game", 3);
                    if (pipe.AppId != app) return Say("Steam didn't accept the game", 4);
                    Say("ok", 0);

                    Thread input = new Thread(delegate() { while (Console.In.ReadLine() != null) { } stop.Set(); }, 128 * 1024);
                    input.IsBackground = true;
                    input.Start();

                    Memory.Trim();
                    while (!stop.WaitOne(2000))
                    {
                        if (!SteamInfo.IsSteam(steam)) return Say("Steam closed", 5);
                        pipe.DrainCallbacks();
                    }
                    input.Join();
                }
                return 0;
            }
            catch (InvalidOperationException e) { return Say(e.Message, 2); }
        }

        static int Say(string text, int code)
        {
            Console.Out.WriteLine(text);
            Console.Out.Flush();
            return code;
        }
    }

    static class Memory
    {
        [DllImport("psapi")] static extern bool EmptyWorkingSet(IntPtr process);

        /// <summary>Free what we can, then hand unused pages back to Windows.</summary>
        public static void Trim()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using (Process p = Process.GetCurrentProcess()) EmptyWorkingSet(p.Handle);
        }
    }
}
