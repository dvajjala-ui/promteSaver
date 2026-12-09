// Content-free diagnostic trace, OFF unless --trace is passed. It records ONLY
// counts, stage names, app/exe names and via labels so the capture chain can be
// followed end to end (hook -> chunk -> reconciler -> writer -> disk) when a user
// reports "I typed and nothing saved". It NEVER records typed text, window titles,
// hosts or paths. Writes are best-effort and must never throw into capture code.
//
// Thread-safety: Log takes a lock and appends to one file. It must NOT be called on
// the low-level keyboard hook thread (file I/O there could exceed LowLevelHooksTimeout
// and get the hook silently removed) — only the UI timer and the writer thread log.
// C# 5 / .NET Framework 4.7.2.
using System;
using System.IO;

namespace TypingRecorder {

    internal static class Trace {
        internal static volatile bool Enabled;
        static readonly object gate = new object();
        static string path;

        internal static void Init() {
            try {
                string dir = MarkdownStore.DataRoot;
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, "trace.log");
                lock (gate) {
                    File.AppendAllText(path,
                        "=== trace start " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                        " (content-free: counts, stage names, app names, via labels only) ===\n");
                }
            } catch { }
        }

        internal static void Log(string line) {
            if (!Enabled) return;
            try {
                lock (gate) {
                    if (path == null) {
                        string dir = MarkdownStore.DataRoot;
                        Directory.CreateDirectory(dir);
                        path = Path.Combine(dir, "trace.log");
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + line + "\n");
                }
            } catch { }
        }
    }
}
