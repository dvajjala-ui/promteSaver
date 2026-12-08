// Cheap process-image-name resolution shared by the keyboard hook and the
// active-context poller.
//
// Process.GetProcessById(pid).ProcessName on the .NET Framework takes a snapshot
// of EVERY running process (tens of ms, allocating) just to read one name. That
// ran on the keyboard-hook thread on each window switch (hitching typing) and on
// the context poller every poll interval (recurring idle CPU while recording).
//
// Resolve() replaces it with a single OpenProcess + QueryFullProcessImageName
// (QUERY_LIMITED_INFORMATION, which succeeds for same-user processes without
// elevation), and falls back to the managed path only if that direct query
// fails. The returned name matches Process.ProcessName: no directory, no ".exe".
// C# 5; in-box Win32 only.
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TypingRecorder {

    internal static class ProcessNames {

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        /// <summary>Resolve a PID to its image name without directory or ".exe" (matching
        /// Process.ProcessName). Fast path first; managed fallback; null if both fail.</summary>
        internal static string Resolve(uint pid) {
            if (pid == 0) return null;
            string name = Fast(pid);
            if (name != null) return name;
            try {
                using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) return p.ProcessName;
            } catch { return null; }
        }

        /// <summary>The direct per-PID query. Returns null on any failure so Resolve can
        /// fall back. No process enumeration, no managed Process object.</summary>
        internal static string Fast(uint pid) {
            if (pid == 0) return null;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try {
                StringBuilder sb = new StringBuilder(260); // MAX_PATH
                uint size = (uint)sb.Capacity;
                if (!QueryFullProcessImageName(h, 0, sb, ref size) || size == 0) return null;
                return Strip(sb.ToString(0, (int)size));
            } catch { return null; }
            finally { CloseHandle(h); }
        }

        /// <summary>"C:\...\chrome.exe" -> "chrome" (filename, no directory, no extension).</summary>
        internal static string Strip(string path) {
            if (string.IsNullOrEmpty(path)) return null;
            int slash = path.LastIndexOf('\\');
            string name = slash >= 0 ? path.Substring(slash + 1) : path;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            return name.Length == 0 ? null : name;
        }
    }
}
