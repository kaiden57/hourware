using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Hourware
{
    /// <summary>What the registry says about the Steam client. No login data is read.</summary>
    static class SteamInfo
    {
        const string Key = @"HKEY_CURRENT_USER\Software\Valve\Steam";

        public static string Path
        {
            get
            {
                string p = Registry.GetValue(Key, "SteamPath", null) as string;
                if (string.IsNullOrEmpty(p))
                    p = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
                return p == null ? null : p.Replace('/', '\\');
            }
        }

        public static int Pid { get { return ReadInt("pid"); } }

        /// <summary>Account number of the signed-in user, 0 when nobody is signed in.</summary>
        public static uint AccountId { get { return unchecked((uint)ReadInt("ActiveUser")); } }

        public static bool Ready { get { return AccountId != 0 && IsSteam(Pid); } }

        [DllImport("kernel32")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);

        static int watchedPid;
        static IntPtr watched;

        /// <summary>Is this process Steam, and still running? Asked every few seconds, so it keeps one handle open.</summary>
        public static bool IsSteam(int pid)
        {
            if (pid == 0) return false;
            if (pid != watchedPid || watched == IntPtr.Zero)
            {
                if (watched != IntPtr.Zero) CloseHandle(watched);
                watched = IntPtr.Zero;
                watchedPid = pid;
                if (!HasSteamName(pid)) return false;
                watched = OpenProcess(0x00100000, false, pid); // permission to wait on it, nothing else
                if (watched == IntPtr.Zero) return true;
            }
            return WaitForSingleObject(watched, 0) == 0x102; // still running
        }

        static bool HasSteamName(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                    return p.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        static int ReadInt(string name)
        {
            object v = Registry.GetValue(Key + @"\ActiveProcess", name, 0);
            return v is int ? (int)v : 0;
        }
    }

    /// <summary>
    /// A connection to the running Steam client, made through Steam's own steamclient64.dll.
    /// If the SteamAppId environment variable is set, Steam treats this process as that game.
    /// </summary>
    sealed class SteamPipe : IDisposable
    {
        // Positions of the functions we use inside Steam's public interfaces.
        const int Client_CreatePipe = 0, Client_ReleasePipe = 1, Client_ConnectUser = 2, Client_ReleaseUser = 4;
        const int Client_GetFriends = 8, Client_GetUtils = 9, Client_GetApps = 15;
        const int Apps_IsSubscribedApp = 6, Utils_GetAppId = 9, Friends_GetPersonaName = 0;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr CreateInterfaceFn(string version, IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool GetCallbackFn(int pipe, IntPtr msg);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] delegate bool FreeCallbackFn(int pipe);

        delegate int CreatePipeFn(IntPtr self);
        [return: MarshalAs(UnmanagedType.I1)] delegate bool ReleasePipeFn(IntPtr self, int pipe);
        delegate int ConnectUserFn(IntPtr self, int pipe);
        delegate void ReleaseUserFn(IntPtr self, int pipe, int user);
        delegate IntPtr GetUserInterfaceFn(IntPtr self, int user, int pipe, string version);
        delegate IntPtr GetUtilsFn(IntPtr self, int pipe, string version);
        [return: MarshalAs(UnmanagedType.I1)] delegate bool IsSubscribedAppFn(IntPtr self, uint app);
        delegate uint GetAppIdFn(IntPtr self);
        delegate IntPtr GetStringFn(IntPtr self);

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryEx(string file, IntPtr zero, uint flags);
        [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)] static extern IntPtr GetProcAddress(IntPtr module, string name);

        static IntPtr module;

        IntPtr client, apps;
        int pipe, user;
        IsSubscribedAppFn isSubscribed;
        GetCallbackFn getCallback;
        FreeCallbackFn freeCallback;
        IntPtr message;

        public static SteamPipe Open()
        {
            SteamPipe p = new SteamPipe();
            try { p.Connect(); return p; }
            catch { p.Dispose(); throw; }
        }

        void Connect()
        {
            if (module == IntPtr.Zero)
            {
                string dll = System.IO.Path.Combine(SteamInfo.Path ?? "", "steamclient64.dll");
                module = LoadLibraryEx(dll, IntPtr.Zero, 0x8); // 0x8: find its helper DLLs next to it
                if (module == IntPtr.Zero) throw new InvalidOperationException("Could not load Steam (" + Marshal.GetLastWin32Error() + ")");
            }

            client = Export<CreateInterfaceFn>("CreateInterface")("SteamClient018", IntPtr.Zero);
            if (client == IntPtr.Zero) throw new InvalidOperationException("Unsupported Steam version");
            getCallback = Export<GetCallbackFn>("Steam_BGetCallback");
            freeCallback = Export<FreeCallbackFn>("Steam_FreeLastCallback");
            message = Marshal.AllocHGlobal(64);

            pipe = Method<CreatePipeFn>(client, Client_CreatePipe)(client);
            if (pipe == 0) throw new InvalidOperationException("Steam is not running");
            user = Method<ConnectUserFn>(client, Client_ConnectUser)(client, pipe);
            if (user == 0) throw new InvalidOperationException("Not signed in to Steam");

            apps = Method<GetUserInterfaceFn>(client, Client_GetApps)(client, user, pipe, "STEAMAPPS_INTERFACE_VERSION008");
            if (apps == IntPtr.Zero) throw new InvalidOperationException("Unsupported Steam version");
            isSubscribed = Method<IsSubscribedAppFn>(apps, Apps_IsSubscribedApp);
        }

        public bool Owns(uint app) { return isSubscribed(apps, app); }

        /// <summary>The game Steam thinks this process is.</summary>
        public uint AppId
        {
            get
            {
                IntPtr utils = Method<GetUtilsFn>(client, Client_GetUtils)(client, pipe, "SteamUtils005");
                return utils == IntPtr.Zero ? 0 : Method<GetAppIdFn>(utils, Utils_GetAppId)(utils);
            }
        }

        public string PersonaName
        {
            get
            {
                IntPtr friends = Method<GetUserInterfaceFn>(client, Client_GetFriends)(client, user, pipe, "SteamFriends015");
                if (friends == IntPtr.Zero) return null;
                IntPtr s = Method<GetStringFn>(friends, Friends_GetPersonaName)(friends);
                if (s == IntPtr.Zero) return null;
                int n = 0;
                while (n < 256 && Marshal.ReadByte(s, n) != 0) n++;
                byte[] b = new byte[n];
                Marshal.Copy(s, b, 0, n);
                return Encoding.UTF8.GetString(b);
            }
        }

        /// <summary>Throw away events Steam queued for us so they don't pile up in memory.</summary>
        public void DrainCallbacks()
        {
            while (getCallback(pipe, message)) freeCallback(pipe);
        }

        public void Dispose()
        {
            if (client != IntPtr.Zero && pipe != 0)
            {
                if (user != 0) Method<ReleaseUserFn>(client, Client_ReleaseUser)(client, pipe, user);
                Method<ReleasePipeFn>(client, Client_ReleasePipe)(client, pipe);
            }
            user = pipe = 0;
            if (message != IntPtr.Zero) { Marshal.FreeHGlobal(message); message = IntPtr.Zero; }
        }

        static T Export<T>(string name) where T : class
        {
            IntPtr f = GetProcAddress(module, name);
            if (f == IntPtr.Zero) throw new InvalidOperationException("Unsupported Steam version (" + name + ")");
            return Marshal.GetDelegateForFunctionPointer(f, typeof(T)) as T;
        }

        static T Method<T>(IntPtr obj, int index) where T : class
        {
            IntPtr table = Marshal.ReadIntPtr(obj);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, index * IntPtr.Size), typeof(T)) as T;
        }
    }
}
