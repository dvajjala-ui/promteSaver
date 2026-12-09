// Writes captured text to human-readable Markdown, one file per day, and reads
// those files back for the library view. Everything stays on the local disk.
// Captured text is treated as untrusted data: it is wrapped in a fenced code
// block sized to be longer than any backtick run inside it, so no captured
// content can break out of the document structure.
using System;
using System.Collections.Generic;
using System.Globalization;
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
            return System.IO.Path.Combine(CaptureDir, whenLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".md");
        }

        /// <summary>Append one capture entry. Returns the single-line summary shown in the live feed.</summary>
        internal static string Append(DateTime whenLocal, string app, string title,
                                      string host, string path, string via, string text) {
            if (string.IsNullOrEmpty(text)) return null;
            app = string.IsNullOrEmpty(app) ? "unknown" : app;

            var sb = new StringBuilder();
            sb.Append("### ").Append(whenLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append(" · ").Append(app);
            if (!string.IsNullOrEmpty(host)) {
                sb.Append(" · ").Append(host);
                if (!string.IsNullOrEmpty(path)) sb.Append(path);
            }
            sb.Append('\n');
            if (!string.IsNullOrEmpty(title)) sb.Append("- window: ").Append(OneLine(title)).Append('\n');
            sb.Append("- via: ").Append(via).Append('\n').Append('\n');
            AppendFenced(sb, text);
            sb.Append('\n');

            string dayKey = whenLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            CaptureProtection cp = Protection;
            lock (Gate) {
                EnsureDirs();
                if (cp == null) {
                    // Plaintext (default). Each entry is forced to physical disk with
                    // Flush(true) so a power loss / hard reset / bad sleep can neither lose
                    // the entry nor leave the day file zero-filled: without the force-flush,
                    // NTFS extends the file length in the write cache and a crash before the
                    // lazy flush leaves NUL bytes on disk — the "I typed and the whole day
                    // disappeared" corruption we actually hit. A corrupt or headerless
                    // existing file is quarantined first so it is never appended to blindly.
                    string file = System.IO.Path.Combine(CaptureDir, dayKey + ".md");
                    bool needHeader = PrepareDayFile(file, whenLocal);
                    byte[] bytes = new UTF8Encoding(false)
                        .GetBytes((needHeader ? DayHeader(whenLocal) : "") + sb.ToString());
                    using (var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read)) {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(true); // durable before Append returns
                    }
                } else {
                    // Encrypted: read-decrypt the day, append, re-encrypt, write "<day>.md.enc".
                    // Data-safety: distinguish "file absent" from "file present but unreadable".
                    // If an existing ciphertext cannot be read/decrypted (transient lock, a
                    // corrupt or half-written blob), we must NOT overwrite it — that would
                    // replace the whole day with just this one entry and lose everything
                    // already saved. Preserve the original and let the caller drop/retry.
                    string enc = System.IO.Path.Combine(CaptureDir, dayKey + ".md.enc");
                    string existing = "";
                    if (File.Exists(enc)) {
                        existing = cp.DecryptString(File.ReadAllBytes(enc)); // throws -> caller preserves the file
                        if (existing == null || existing.Length == 0) existing = DayHeader(whenLocal);
                    } else {
                        existing = DayHeader(whenLocal);
                    }
                    WriteBytesAtomic(enc, cp.EncryptString(existing + sb.ToString()));
                }
            }

            string summary = whenLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + app;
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
            // Force the temp file to physical disk BEFORE the rename, so a power loss can
            // never promote a half-written (NUL-padded) temp into the live file.
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); }
            catch { try { if (File.Exists(path)) File.Delete(path); } catch { } File.Move(tmp, path); }
        }

        // Decide whether the plaintext day file needs a fresh header, repairing a corrupt
        // one on the way. A healthy day file starts with the '#' DayHeader. If the file is
        // present but empty, begins with a NUL byte (the power-loss zero-fill signature),
        // or starts with anything other than the header, it is treated as corrupt: it is
        // quarantined to "<day>.md.corrupt-<ts>" (NEVER deleted outright — captured
        // evidence is append-only and the bytes may be partially recoverable) and the
        // caller starts a fresh file with a header. The quarantine name ends in neither
        // ".md" nor ".md.enc", so it is invisible to the library and retention. Returns
        // true when a header must be written (new, empty, or just-quarantined file).
        static bool PrepareDayFile(string file, DateTime whenLocal) {
            try {
                if (!File.Exists(file)) return true;
                long len;
                try { len = new FileInfo(file).Length; } catch { return false; }
                if (len == 0) return true;
                byte[] head = new byte[64];
                int n = 0;
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    n = fs.Read(head, 0, head.Length);
                bool corrupt = true;
                for (int i = 0; i < n; i++) {
                    byte b = head[i];
                    if (b == 0) { corrupt = true; break; }           // leading NUL -> power-loss corruption
                    if (b == (byte)'#') { corrupt = false; break; }  // healthy DayHeader
                    if (b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n') continue;
                    corrupt = true; break;                            // other junk before any header
                }
                if (!corrupt) return false;
                string quarantine = file + ".corrupt-" +
                    whenLocal.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                try { if (File.Exists(quarantine)) File.Delete(file); else File.Move(file, quarantine); }
                catch { try { File.Delete(file); } catch { } }
                return true;
            } catch {
                return false; // never block a write on a diagnosis failure: append without a new header
            }
        }

        static string[] PlaintextDayFiles() {
            if (!Directory.Exists(CaptureDir)) return new string[0];
            string[] all = Directory.GetFiles(CaptureDir, "*.md");
            var real = new List<string>();
            foreach (string p in all)
                if (p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) real.Add(p);
            return real.ToArray();
        }

        internal static bool HasPlaintextDays() {
            try { return PlaintextDayFiles().Length > 0; } catch { return false; }
        }

        internal static bool HasEncryptedDays() {
            try { return Directory.Exists(CaptureDir) && Directory.GetFiles(CaptureDir, "*.md.enc").Length > 0; }
            catch { return false; }
        }

        // Convert every plaintext day file to "<day>.md.enc". Each day is converted
        // atomically: if any step fails the just-written ".enc" is rolled back and the
        // plaintext ".md" kept, so a day is never represented by BOTH files. Protection
        // is flipped ON only when every day converted cleanly and the run was not
        // cancelled, so a partial or cancelled run leaves the plaintext captures visible
        // and writable rather than silently shadowed by a one-entry ".enc".
        // Returns the number of days NOT converted (0 = full success, Protection now ON);
        // -1 if no key is available.
        internal static int EncryptAllToEnc(Func<int, int, bool> onProgress) {
            CaptureProtection cp = Protection;
            if (cp == null) cp = CaptureProtection.Unlock(); // the key was just Enable()d
            if (cp == null) return -1;
            lock (Gate) {
                string[] mds = PlaintextDayFiles();
                int total = mds.Length, done = 0, failures = 0;
                bool cancelled = false;
                for (int i = 0; i < mds.Length; i++) {
                    string encPath = mds[i] + ".enc";
                    bool ok = false;
                    try {
                        string text = File.ReadAllText(mds[i], Encoding.UTF8);
                        WriteBytesAtomic(encPath, cp.EncryptString(text));
                        File.Delete(mds[i]); // if this throws, roll back below
                        ok = true;
                    } catch {
                        try { if (File.Exists(encPath)) File.Delete(encPath); } catch { }
                    }
                    if (!ok) failures++;
                    done++;
                    if (onProgress != null) { try { if (!onProgress(done, total)) { cancelled = true; break; } } catch { } }
                }
                int notConverted = failures + (cancelled ? (total - done) : 0);
                if (notConverted == 0 && !HasPlaintextDays()) Protection = cp; // ON only when fully clean
                return notConverted;
            }
        }

        // Convert every "<day>.md.enc" back to a plaintext "<day>.md"; flip Protection
        // OFF first so new Appends write plaintext. A ".enc" that cannot be decrypted is
        // left untouched (never deleted) so its captures stay recoverable; the caller
        // must keep the key while any ".md.enc" remains. Returns the number of day files
        // NOT converted (0 = full success).
        internal static int DecryptAllToMd(Func<int, int, bool> onProgress) {
            CaptureProtection cp = Protection;
            if (cp == null) cp = CaptureProtection.Unlock();
            lock (Gate) {
                Protection = null; // OFF first
                if (cp == null) return -1;
                string[] encs = Directory.Exists(CaptureDir) ? Directory.GetFiles(CaptureDir, "*.md.enc") : new string[0];
                int total = encs.Length, done = 0, failures = 0;
                bool cancelled = false;
                var enc = new UTF8Encoding(false);
                for (int i = 0; i < encs.Length; i++) {
                    bool ok = false;
                    try {
                        string text = cp.DecryptString(File.ReadAllBytes(encs[i]));
                        string md = encs[i].Substring(0, encs[i].Length - 4); // strip ".enc"
                        WriteBytesAtomic(md, enc.GetBytes(text));
                        File.Delete(encs[i]); // only after the plaintext is safely written
                        ok = true;
                    } catch { }
                    if (!ok) failures++;
                    done++;
                    if (onProgress != null) { try { if (!onProgress(done, total)) { cancelled = true; break; } } catch { } }
                }
                return failures + (cancelled ? (total - done) : 0);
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
            return "# Typing captures — " + whenLocal.ToString("dddd, dd MMMM yyyy", CultureInfo.InvariantCulture) + "\n\n"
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
            // Always emit the fence-terminator newline so the parser (which removes
            // exactly one trailing line) round-trips text that itself ends in '\n'.
            sb.Append('\n');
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
