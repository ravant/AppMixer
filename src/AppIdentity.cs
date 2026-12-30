// Turns an audio session's process id into the app name a person would recognise.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AppMixer
{
    class AppIdentity
    {
        public string Key;      // exe path when known; also the key for saved pan
        public string Name;
        public string ExePath;

        public static readonly AppIdentity SystemSounds = new AppIdentity
        {
            Key = "system-sounds",
            Name = "System sounds",
            ExePath = null
        };

        // Runtimes whose own name says nothing about the app they are running.
        static readonly HashSet<string> Hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "java", "javaw", "python", "pythonw", "electron", "nw", "wwahost"
        };

        static readonly HashSet<string> VagueNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BootstrapPackagedGame", "UnrealGame", "UE4Game", "UE4", "Unity Player", "Application", "Game", "Launcher"
        };

        public static AppIdentity FromProcess(int pid, IntPtr handle, string sessionName)
        {
            string path = PathOf(handle);

            // WebView2 plays audio on behalf of whichever app embeds it.
            if (path != null && Path.GetFileNameWithoutExtension(path).Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase))
            {
                int hostPid = pid;
                string hostPath = FindHost(ref hostPid, path);
                if (hostPath != null) { path = hostPath; pid = hostPid; }
            }

            AppIdentity app = new AppIdentity();
            app.ExePath = path;
            app.Name = NameOf(pid, path, sessionName);
            app.Key = path ?? "pid-" + pid;

            // Two different Java or Python programs should not share a fader.
            if (path != null && Hosts.Contains(Path.GetFileNameWithoutExtension(path))) app.Key = path + "|" + app.Name;
            return app;
        }

        static string NameOf(int pid, string path, string sessionName)
        {
            if (!string.IsNullOrWhiteSpace(sessionName) && !sessionName.StartsWith("@")) return sessionName.Trim();
            string file = path == null ? null : Path.GetFileNameWithoutExtension(path);

            if (file != null && !Hosts.Contains(file))
            {
                FileVersionInfo info = null;
                try { info = FileVersionInfo.GetVersionInfo(path); }
                catch (Exception) { }
                if (info != null)
                {
                    foreach (string candidate in new[] { info.FileDescription, info.ProductName })
                    {
                        if (string.IsNullOrWhiteSpace(candidate)) continue;
                        string name = candidate.Trim();
                        if (!VagueNames.Contains(name) && name.Length <= 60) return name;
                    }
                }
            }

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (!string.IsNullOrWhiteSpace(p.MainWindowTitle)) return p.MainWindowTitle.Trim();
                    if (file == null) file = p.ProcessName;
                }
            }
            catch (Exception) { }

            if (file == null) return "Process " + pid;
            foreach (string suffix in new[] { "-Win64-Shipping", "-WinGDK-Shipping", "-Win32-Shipping" })
                if (file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) file = file.Substring(0, file.Length - suffix.Length);
            return file;
        }

        static string PathOf(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return null;
            StringBuilder path = new StringBuilder(1024);
            int size = path.Capacity;
            return Native.QueryFullProcessImageName(handle, 0, path, ref size) ? path.ToString() : null;
        }

        static string FindHost(ref int pid, string ownPath)
        {
            Dictionary<int, int> parents = new Dictionary<int, int>();
            IntPtr snapshot = Native.CreateToolhelp32Snapshot(2, 0);
            if (snapshot == new IntPtr(-1)) return null;
            Native.ProcessEntry entry = new Native.ProcessEntry();
            entry.Size = Marshal.SizeOf(typeof(Native.ProcessEntry));
            for (bool ok = Native.Process32FirstW(snapshot, ref entry); ok; ok = Native.Process32NextW(snapshot, ref entry))
                parents[entry.Pid] = entry.ParentPid;
            Native.CloseHandle(snapshot);

            int current = pid;
            for (int depth = 0; depth < 6; depth++)
            {
                int parent;
                if (!parents.TryGetValue(current, out parent) || parent == 0) return null;
                IntPtr handle = Native.OpenProcess(Native.ProcessQueryLimited, false, parent);
                string path = PathOf(handle);
                if (handle != IntPtr.Zero) Native.CloseHandle(handle);
                if (path == null) return null;
                if (!path.Equals(ownPath, StringComparison.OrdinalIgnoreCase))
                {
                    pid = parent;
                    return path;
                }
                current = parent;
            }
            return null;
        }
    }
}
