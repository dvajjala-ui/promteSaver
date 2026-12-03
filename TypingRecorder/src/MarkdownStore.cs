// Writes captured text to human-readable Markdown, one file per day, and reads
// those files back for the library view. Everything stays on the local disk.
// Captured text is treated as untrusted data: it is wrapped in a fenced code
// block sized to be longer than any backtick run inside it, so no captured
// content can break out of the document structure.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TypingRecorder {

    internal sealed class CaptureFile {
        internal readonly string Path;
        internal readonly string Name;   // "2026-11-04.md"
        internal CaptureFile(string path, string name) { Path = path; Name = name; }
        public override string ToString() { return Name; }
    }

    internal static class MarkdownStore {

        static readonly object Gate = new object();

        // Phase 5 encryption seam. null = plaintext (default; zero behaviour change).
        // When set, day files are stored as "<day>.md.enc" and read back decrypted.
        internal static volatile CaptureProtection Protection;

        internal static string DataRoot {
            get {
                string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                return System.IO.Path.Combine(docs, "TypingRecorder");
            }
        }

        internal static string CaptureDir {
            get { return System.IO.Path.Combine(DataRoot, "captures"); }
        }

        internal static void EnsureDirs() {
            Directory.CreateDirectory(CaptureDir);
        }

        static string FileForDay(DateTime whenLocal) {
            return System.IO.Path.Combine(CaptureDir, whenLocal.ToString("yyyy-MM-dd") + ".md");
        }

        /// <summary>Append one capture entry. Returns the single-line summary shown in the live feed.</summary>
        internal static string Append(DateTime whenLocal, string app, string title,
                                      string host, string path, string via, string text) {
            if (string.IsNullOrEmpty(text)) return null;
            app = string.IsNullOrEmpty(app) ? "unknown" : app;

            var sb = new StringBuilder();
            sb.Append("### ").Append(whenLocal.ToString("HH:mm:ss")).Append(" · ").Append(app);
            if (!string.IsNullOrEmpty(host)) {
                sb.Append(" · ").Append(host);
                if (!string.IsNullOrEmpty(path)) sb.Append(path);
            }
            sb.Append('\n');
            if (!string.IsNullOrEmpty(title)) sb.Append("- window: ").Append(OneLine(title)).Append('\n');
            sb.Append("- via: ").Append(via).Append('\n').Append('\n');
            AppendFenced(sb, text);
            sb.Append('\n');

            string dayKey = whenLocal.ToString("yyyy-MM-dd");
            CaptureProtection cp = Protection;
            lock (Gate) {
                EnsureDirs();
                if (cp == null) {
                    // Plaintext (default) — unchanged behaviour.
                    string file = System.IO.Path.Combine(CaptureDir, dayKey + ".md");
                    bool isNew = !File.Exists(file);
                    using (var w = new StreamWriter(file, true, new UTF8Encoding(false))) {
                        if (isNew) w.Write(DayHeader(whenLocal));
                        w.Write(sb.ToString());
                    }
                } else {
                    // Encrypted: read-decrypt the day, append, re-encrypt, write "<day>.md.enc".
                    string enc = System.IO.Path.Combine(CaptureDir, dayKey + ".md.enc");
                    string existing = "";
                    try { if (File.Exists(enc)) existing = cp.DecryptString(File.ReadAllBytes(enc)); } catch { existing = ""; }
                    string full = (existing.Length == 0) ? DayHeader(whenLocal) + sb.ToString() : existing + sb.ToString();
                    WriteBytesAtomic(enc, cp.EncryptString(full));
                }
            }

            string summary = whenLocal.ToString("HH:mm:ss") + "  " + app;
            if (!string.IsNullOrEmpty(host)) summary += "  " + host;
            summary += "  [" + via + "]  " + OneLine(Clip(text, 80));
            return summary;
        }

        internal static List<CaptureFile> ListFiles() {
            var list = new List<CaptureFile>();
            lock (Gate) {
                if (!Directory.Exists(CaptureDir)) return list;
                var all = new List<string>();
                all.AddRange(Directory.GetFiles(CaptureDir, "*.md.enc"));
                all.AddRange(Directory.GetFiles(CaptureDir, "*.md"));
                all.Sort(StringComparer.OrdinalIgnoreCase);
                all.Reverse(); // newest day first
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in all) {
                    string name = System.IO.Path.GetFileName(f);
                    string norm = name.EndsWith(".enc", StringComparison.OrdinalIgnoreCase)
                        ? name.Substring(0, name.Length - 4) : name;   // "<day>.md.enc" -> "<day>.md"
                    if (seen.Add(norm)) list.Add(new CaptureFile(f, norm)); // Name is the plaintext day name
                }
            }
            return list;
        }

        internal static string Read(string path) {
            try {
                lock (Gate) {
                    if (path != null && path.EndsWith(".md.enc", StringComparison.OrdinalIgnoreCase))
                        return DecryptFile(path);
                    if (path != null && !File.Exists(path) && File.Exists(path + ".enc"))
                        return DecryptFile(path + ".enc");
                    return File.ReadAllText(path, Encoding.UTF8);
                }
            } catch (Exception e) {
                return "Could not read file: " + e.Message;
            }
        }

        // Decrypted text for one day ("" if absent). Used by backup/recall seams.
        internal static string ReadDay(string dayKey) {
            if (string.IsNullOrEmpty(dayKey)) return "";
            lock (Gate) {
                string enc = System.IO.Path.Combine(CaptureDir, dayKey + ".md.enc");
                if (File.Exists(enc)) return DecryptFile(enc);
                string md = System.IO.Path.Combine(CaptureDir, dayKey + ".md");
                if (File.Exists(md)) return File.ReadAllText(md, Encoding.UTF8);
                return "";
            }
        }

        static string DecryptFile(string encPath) {
            CaptureProtection cp = Protection;
            if (cp == null) cp = CaptureProtection.Unlock(); // throws if present-but-locked-out
            if (cp == null) return "";
            return cp.DecryptString(File.ReadAllBytes(encPath));
        }

        static void WriteBytesAtomic(string path, byte[] bytes) {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); }
            catch { try { if (File.Exists(path)) File.Delete(path); } catch { } File.Move(tmp, path); }
        }

        // Convert every plaintext day file to "<day>.md.enc"; flip Protection ON last
        // so new Appends encrypt. The caller must quiesce capture first.
        internal static void EncryptAllToEnc(Func<int, int, bool> onProgress) {
            CaptureProtection cp = Protection;
            if (cp == null) cp = CaptureProtection.Unlock(); // the key was just Enable()d
            if (cp == null) return;
            lock (Gate) {
                string[] mds = Directory.Exists(CaptureDir) ? Directory.GetFiles(CaptureDir, "*.md") : new string[0];
                int total = mds.Length, done = 0;
                for (int i = 0; i < mds.Length; i++) {
                    try {
                        string text = File.ReadAllText(mds[i], Encoding.UTF8);
                        WriteBytesAtomic(mds[i] + ".enc", cp.EncryptString(text));
                        File.Delete(mds[i]);
                    } catch { }
                    done++;
                    if (onProgress != null) { try { if (!onProgress(done, total)) break; } catch { } }
                }
                Protection = cp; // ON last
            }
        }

        // Convert every "<day>.md.enc" back to a plaintext "<day>.md"; flip Protection
        // OFF first so new Appends write plaintext. Caller then clears the key.
        internal static void DecryptAllToMd(Func<int, int, bool> onProgress) {
            CaptureProtection cp = Protection;
            if (cp == null) cp = CaptureProtection.Unlock();
            lock (Gate) {
                Protection = null; // OFF first
                if (cp == null) return;
                string[] encs = Directory.Exists(CaptureDir) ? Directory.GetFiles(CaptureDir, "*.md.enc") : new string[0];
                int total = encs.Length, done = 0;
                for (int i = 0; i < encs.Length; i++) {
                    try {
                        string text = cp.DecryptString(File.ReadAllBytes(encs[i]));
                        string md = encs[i].Substring(0, encs[i].Length - 4); // strip ".enc"
                        using (var w = new StreamWriter(md, false, new UTF8Encoding(false))) w.Write(text);
                        File.Delete(encs[i]);
                    } catch { }
                    done++;
                    if (onProgress != null) { try { if (!onProgress(done, total)) break; } catch { } }
                }
            }
        }

        // Retention apply, under Gate: re-list day files older than the cutoff,
        // recompute the fingerprint with RetentionPolicy's shared hashing, and only
        // delete when it still matches the approved preview. Returns the count, or
        // -1 if the on-disk state drifted (TOCTOU guard).
        internal static int RetentionApply(string cutoffDayKey, string digest, int expectedCount) {
            lock (Gate) {
                List<CaptureFile> files = ListFiles();
                List<string> tokens = new List<string>();
                List<string> toDelete = new List<string>();
                foreach (CaptureFile cf in files) {
                    string dayKey;
                    if (!CaptureParser.TryDayKeyFromFileName(cf.Name, out dayKey) || string.IsNullOrEmpty(dayKey)) continue;
                    if (string.CompareOrdinal(dayKey, cutoffDayKey) >= 0) continue;
                    long length = 0, ticks = 0;
                    try { FileInfo fi = new FileInfo(cf.Path); if (fi.Exists) { length = fi.Length; ticks = fi.LastWriteTimeUtc.Ticks; } } catch { }
                    tokens.Add(RetentionPolicy.FileToken(dayKey, length, ticks));
                    toDelete.Add(cf.Path);
                }
                if (!string.Equals(RetentionPolicy.BuildDigest(tokens), digest, StringComparison.Ordinal) ||
                    toDelete.Count != expectedCount) return -1;
                int deleted = 0;
                for (int i = 0; i < toDelete.Count; i++) {
                    try { if (File.Exists(toDelete[i])) { File.Delete(toDelete[i]); deleted++; } } catch { }
                }
                return deleted;
            }
        }

        static string DayHeader(DateTime whenLocal) {
            return "# Typing captures — " + whenLocal.ToString("dddd, dd MMMM yyyy") + "\n\n"
                + "Saved locally by TypingRecorder. Each entry is one block of text you typed or pasted, with the app and website it belongs to. Nothing here was uploaded.\n\n";
        }

        // -- formatting helpers ------------------------------------------------

        static void AppendFenced(StringBuilder sb, string text) {
            int longestRun = 0, run = 0;
            foreach (char c in text) {
                if (c == '`') { run++; if (run > longestRun) longestRun = run; }
                else run = 0;
            }
            int fenceLen = Math.Max(3, longestRun + 1);
            string fence = new string('`', fenceLen);
            sb.Append(fence).Append("text\n");
            sb.Append(text);
            if (text.Length == 0 || text[text.Length - 1] != '\n') sb.Append('\n');
            sb.Append(fence).Append('\n');
        }

        static string OneLine(string s) {
            if (s == null) return "";
            return s.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        static string Clip(string s, int max) {
            if (s == null) return "";
            s = s.Trim();
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }
    }
}
