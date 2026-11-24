// Atomic sidecar persistence for reusable snippets / templates — the user's
// saved, renamable copies of useful instructions. This is the ONE new file in
// Phase 7 that stores body TEXT (the recall engine only ever reads the existing
// capture evidence), so it is the chokepoint that masks obvious secrets and
// bounds size on write, exactly as WriteQueue does for the immutable captures.
//
// It deliberately mirrors CaptureOverlayStore.cs: its own Gate lock, a
// temp-file-then-atomic-swap write, and a tolerant line-by-line load in which a
// missing, truncated or hand-mangled file only loses snippets and never throws.
// Snippets are INDEPENDENT copies: SourceLabel is a frozen human provenance
// string (e.g. "chatgpt.com · 2026-11-05"), never a live EntryId, so trashing,
// purging or editing the capture a snippet came from can never disturb it.
//
// File: <indexDir>/snippets.tsv, one line per snippet, tab-separated columns:
//   id  createdAtIso(o)  useCount  base64(utf8 title)  base64(utf8 sourceLabel)  base64(utf8 body)
// The three free-text fields are Base64 so arbitrary captured text — newlines,
// tabs, control chars, Unicode, backtick runs — round-trips with zero escaping
// bugs, the same reason overlay.tsv is an opaque sidecar rather than the
// readable Markdown capture evidence.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace TypingRecorder {

    /// <summary>
    /// A reusable snippet: an independent, user-owned copy of body text plus a
    /// human title and a frozen provenance label. Plain holder, no behaviour.
    /// </summary>
    internal sealed class Snippet {
        public string Id;            // opaque, separator-free id (caller-assigned)
        public string Title;         // human label shown in the snippets list
        public string Body;          // the reusable text itself
        public DateTime CreatedAt;   // when the snippet was saved
        public int UseCount;         // times the snippet has been copied/used
        public string SourceLabel;   // frozen provenance, e.g. "chatgpt.com · 2026-11-05"
    }

    internal static class SnippetStore {

        const string FileName = "snippets.tsv";
        const string TempName = "snippets.tmp";

        // Size caps. The caller (SnippetLibrary) enforces these when it builds the
        // list; Save re-applies them as a last-resort safety net so a caller bug
        // can never persist an over-cap body, title or snippet count. Exposed so
        // the caller can share the exact same values instead of drifting.
        internal const int BodyMax = 20000;
        internal const int TitleMax = 120;
        internal const int MaxSnippets = 500;

        static readonly object Gate = new object();

        /// <summary>Load every well-formed snippet. Returns an empty list when the
        /// file is absent or unreadable; a malformed row is dropped, never thrown.</summary>
        internal static List<Snippet> Load(string indexDir) {
            List<Snippet> list = new List<Snippet>();
            lock (Gate) {
                try {
                    if (string.IsNullOrEmpty(indexDir)) return list;
                    string path = Path.Combine(indexDir, FileName);
                    if (!File.Exists(path)) return list;
                    string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++) {
                        Snippet s = TryParseLine(lines[i]);
                        if (s != null) list.Add(s);
                    }
                } catch {
                    // A damaged sidecar only loses snippets, never captured evidence.
                }
            }
            return list;
        }

        /// <summary>Atomically rewrite the snippet sidecar. Masks obvious secrets
        /// and bounds every field on the way out, so this file can never store a
        /// credential the capture evidence already redacted. A failed write loses
        /// at most this round of snippet edits, never any captured evidence.</summary>
        internal static void Save(string indexDir, IList<Snippet> snippets) {
            lock (Gate) {
                try {
                    if (string.IsNullOrEmpty(indexDir)) return;
                    Directory.CreateDirectory(indexDir);
                    string final = Path.Combine(indexDir, FileName);
                    string temp = Path.Combine(indexDir, TempName);

                    StringBuilder sb = new StringBuilder();
                    int written = 0;
                    if (snippets != null) {
                        for (int i = 0; i < snippets.Count; i++) {
                            if (written >= MaxSnippets) break;   // cap the file at MaxSnippets
                            string line = FormatLine(snippets[i]);
                            if (line != null) { sb.Append(line).Append('\n'); written++; }
                        }
                    }

                    File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                    ReplaceFile(temp, final);
                } catch {
                    // Losing one snippet write only loses snippet edits, never evidence.
                }
            }
        }

        // -- formatting --------------------------------------------------------

        // Returns the encoded line, or null to skip this snippet (no id, an id
        // that would corrupt the grid, or a body still over the hard cap after
        // masking). Body and title are masked for obvious secrets first; the title
        // is then clamped to TitleMax. SourceLabel is app-generated provenance, so
        // it is stored verbatim (Base64 keeps it structurally safe).
        static string FormatLine(Snippet s) {
            if (s == null) return null;
            if (string.IsNullOrEmpty(s.Id)) return null;
            if (HasSeparator(s.Id)) return null;   // the one un-encoded field: keep it grid-safe

            string body = Redaction.Mask(s.Body == null ? "" : s.Body);
            if (body.Length > BodyMax) return null; // over-cap outlier: drop rather than store

            string title = Redaction.Mask(s.Title == null ? "" : s.Title);
            if (title.Length > TitleMax) title = title.Substring(0, TitleMax);

            string label = s.SourceLabel == null ? "" : s.SourceLabel;
            int useCount = s.UseCount < 0 ? 0 : s.UseCount;

            StringBuilder sb = new StringBuilder();
            sb.Append(s.Id).Append('\t');
            sb.Append(s.CreatedAt.ToString("o", CultureInfo.InvariantCulture)).Append('\t');
            sb.Append(useCount.ToString(CultureInfo.InvariantCulture)).Append('\t');
            sb.Append(Encode(title)).Append('\t');
            sb.Append(Encode(label)).Append('\t');
            sb.Append(Encode(body));
            return sb.ToString();
        }

        // Returns the parsed snippet, or null to skip a malformed row. Every field
        // must parse: 6 columns, a non-empty id, a round-trip date, an integer use
        // count and three valid Base64 blobs. Anything else drops just that row.
        static Snippet TryParseLine(string line) {
            if (string.IsNullOrEmpty(line)) return null;
            string[] p = line.Split('\t');
            if (p.Length != 6) return null;

            string id = p[0];
            if (string.IsNullOrEmpty(id)) return null;

            DateTime created;
            if (!DateTime.TryParse(p[1], CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out created)) return null;

            int useCount;
            if (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out useCount))
                return null;
            if (useCount < 0) useCount = 0;

            string title, label, body;
            try {
                title = Decode(p[3]);
                label = Decode(p[4]);
                body = Decode(p[5]);
            } catch {
                return null; // bad Base64 in any field: drop the row, keep the rest
            }

            Snippet s = new Snippet();
            s.Id = id;
            s.CreatedAt = created;
            s.UseCount = useCount;
            s.Title = title;
            s.SourceLabel = label;
            s.Body = body;
            return s;
        }

        static string Encode(string s) {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(s == null ? "" : s));
        }

        static string Decode(string b64) {
            return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        }

        static bool HasSeparator(string s) {
            return s.IndexOf('\t') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0;
        }

        // Prefer an atomic in-place replace; fall back to delete+move when Replace
        // is unavailable (e.g. first write, or a temp dir on another volume).
        static void ReplaceFile(string temp, string final) {
            if (File.Exists(final)) {
                try {
                    File.Replace(temp, final, null);
                    return;
                } catch {
                    // Fall through to delete + move.
                }
                try { File.Delete(final); } catch { }
            }
            File.Move(temp, final);
        }
    }
}
