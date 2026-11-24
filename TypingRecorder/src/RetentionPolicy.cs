// Retention for the whole-day capture files. Ports archive.ts
// captureRetentionPreview / purgeCapturesOlderThan to the one-file-per-day
// Markdown model: work out which WHOLE day files are older than N days, show the
// user an exact preview of what would be removed, and delete those files only
// when the user confirms against a matching, fresh, digest-validated preview.
//
// Evidence-deletion safety (core product guardrail):
//   * Nothing is ever deleted without an approved preview. Preview() is a pure
//     read; Apply() refuses any preview that is stale, from the future, from a
//     different retention window, or whose on-disk fingerprint no longer matches.
//   * The deletion itself removes immutable captured evidence, so it is exactly
//     what the user confirmed in the dialog, never a silent side effect.
//   * The authoritative re-list + re-digest + delete happen UNDER MarkdownStore's
//     own Gate so a concurrent writer cannot race the purge. MarkdownStore.Gate
//     is private, so that step lives in a MarkdownStore seam method
//     (MarkdownStore.RetentionApply) that reuses this class's digest helpers for
//     a byte-for-byte match with the preview. See the header notes in Apply().
//
// This module deliberately does NOT touch the overlay or the index: after Apply()
// returns, the caller removes the matching overlay rows and calls
// CaptureIndex.BeginBuild (per spec), keeping evidence deletion isolated here.
//
// Ported from Node/TypeScript LOGIC only (packages/local-store/archive.ts); no
// runtime, JSON library or anonymous types are carried over.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TypingRecorder {

    /// <summary>
    /// The immutable result of a retention preview: the window, the cutoff day,
    /// how much would be removed, the oldest affected day, a fingerprint of the
    /// exact files in scope, and when it was built. Apply() only ever deletes
    /// against one of these, and only while it is still fresh and still matches
    /// the files on disk.
    /// </summary>
    internal sealed class RetentionPreview {
        public int Days;             // 7, 30, 90 or 365
        public string CutoffDayKey;  // "yyyy-MM-dd"; files with dayKey < this are in scope
        public int FileCount;        // number of whole day files that would be removed
        public int EntryCount;       // total captured entries inside those files
        public string OldestDayKey;  // oldest day in scope, or null when nothing is in scope
        public string Digest;        // SHA-256 over the sorted (dayKey|length|ticks) list
        public DateTime BuiltAtUtc;  // UTC time the preview was computed
    }

    /// <summary>
    /// Computes retention previews and applies approved ones. Static and
    /// stateless: all authority comes from the RetentionPreview passed to Apply().
    /// </summary>
    internal static class RetentionPolicy {

        // The only windows the UI offers; mirrors archive.ts ([7,30,90,365]).
        static readonly int[] AllowedDays = new int[] { 7, 30, 90, 365 };

        // How long an approved preview stays valid after it was built. Beyond
        // this the user is asked to review and confirm again, so a dialog left
        // open for a long time can never delete against a now-stale picture.
        const int FreshnessMinutes = 10;

        // ---- preview ---------------------------------------------------------

        /// <summary>
        /// Build a preview of everything that retention would delete for the given
        /// window, without touching any file. Read-only and best-effort: a preview
        /// that is slightly out of date is caught by the digest re-check in Apply().
        /// </summary>
        internal static RetentionPreview Preview(int days) {
            if (!IsAllowedDays(days))
                throw new ArgumentException("Retention window must be 7, 30, 90 or 365 days.", "days");

            // Local calendar cutoff: delete files strictly older than (today - N).
            // Day keys are local dates (that is how MarkdownStore.Append names the
            // files), so an ordinal string compare is a chronological compare.
            string cutoff = DateTime.Today.AddDays(-days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            List<CaptureFile> files;
            try { files = MarkdownStore.ListFiles(); }
            catch { files = null; }

            List<string> tokens = new List<string>();
            int fileCount = 0;
            int entryCount = 0;
            string oldest = null;

            if (files != null) {
                for (int i = 0; i < files.Count; i++) {
                    CaptureFile cf = files[i];
                    if (cf == null || string.IsNullOrEmpty(cf.Path) || string.IsNullOrEmpty(cf.Name)) continue;

                    // Accepts "yyyy-MM-dd.md" and (once the seam lands) "yyyy-MM-dd.md.enc".
                    string dayKey;
                    if (!CaptureParser.TryDayKeyFromFileName(cf.Name, out dayKey) || string.IsNullOrEmpty(dayKey))
                        continue;
                    if (string.CompareOrdinal(dayKey, cutoff) >= 0) continue;   // not older than cutoff

                    // File metadata is the fingerprint input. Content is not hashed
                    // (it may be encrypted and is expensive to read); length + UTC
                    // mtime detect any change, addition or removal of a file.
                    long length = 0;
                    long ticks = 0;
                    try {
                        FileInfo fi = new FileInfo(cf.Path);
                        if (fi.Exists) { length = fi.Length; ticks = fi.LastWriteTimeUtc.Ticks; }
                    } catch { }

                    tokens.Add(FileToken(dayKey, length, ticks));
                    fileCount++;

                    // Entry count is shown to the user; a read/parse failure on one
                    // day must not abort the whole preview, so it is best-effort.
                    // MarkdownStore.Read transparently decrypts a .md.enc day.
                    try {
                        string text = MarkdownStore.Read(cf.Path);
                        List<ParsedEntry> parsed = CaptureParser.Parse(dayKey, text);
                        if (parsed != null) entryCount += parsed.Count;
                    } catch { }

                    if (oldest == null || string.CompareOrdinal(dayKey, oldest) < 0) oldest = dayKey;
                }
            }

            RetentionPreview preview = new RetentionPreview();
            preview.Days = days;
            preview.CutoffDayKey = cutoff;
            preview.FileCount = fileCount;
            preview.EntryCount = entryCount;
            preview.OldestDayKey = oldest;
            preview.Digest = BuildDigest(tokens);
            preview.BuiltAtUtc = DateTime.UtcNow;
            return preview;
        }

        // ---- apply -----------------------------------------------------------

        /// <summary>
        /// Delete the whole day files described by an approved preview, and return
        /// how many day files were removed. Refuses (throws) when the preview is
        /// invalid, expired, or no longer matches what is on disk.
        ///
        /// The authoritative re-list + re-digest + delete are done atomically under
        /// MarkdownStore's private Gate, inside MarkdownStore.RetentionApply, which
        /// recomputes the fingerprint with FileToken/BuildDigest (below) so it is
        /// bit-identical to the preview's Digest. A negative return from that seam
        /// means the on-disk state drifted since the preview (TOCTOU guard), which
        /// is surfaced here as a refusal rather than a partial delete.
        ///
        /// After this returns, the caller removes the matching overlay rows and
        /// calls CaptureIndex.BeginBuild (per spec); this module does neither.
        /// </summary>
        internal static int Apply(RetentionPreview approved) {
            if (approved == null) throw new ArgumentNullException("approved");
            if (!IsAllowedDays(approved.Days))
                throw new InvalidOperationException("Retention preview has an invalid window.");
            if (string.IsNullOrEmpty(approved.CutoffDayKey) || approved.Digest == null)
                throw new InvalidOperationException("Retention preview is incomplete.");

            // Freshness: within the window, and not from the future (a 30-second
            // grace absorbs minor clock skew between the two UtcNow reads).
            TimeSpan age = DateTime.UtcNow - approved.BuiltAtUtc;
            if (age > TimeSpan.FromMinutes(FreshnessMinutes) || age < TimeSpan.FromSeconds(-30))
                throw new InvalidOperationException(
                    "Retention preview has expired. Review the captures and confirm again.");

            // Re-list + re-digest + delete under MarkdownStore's own Gate. Returns
            // the number of day files removed, or a negative value when the on-disk
            // fingerprint no longer matches the approved preview.
            int deleted = MarkdownStore.RetentionApply(approved.CutoffDayKey, approved.Digest, approved.FileCount);
            if (deleted < 0)
                throw new InvalidOperationException(
                    "The captures changed since this preview was built. Review and confirm again.");
            return deleted;
        }

        // ---- fingerprint (shared with the MarkdownStore.RetentionApply seam) --

        /// <summary>
        /// One file's contribution to the retention fingerprint:
        /// "<dayKey>|<length>|<lastWriteUtcTicks>". The seam that re-verifies under
        /// Gate MUST build tokens with this exact method so its digest matches a
        /// preview's byte-for-byte.
        /// </summary>
        internal static string FileToken(string dayKey, long length, long lastWriteTicks) {
            return (dayKey == null ? "" : dayKey) + "|" +
                   length.ToString(CultureInfo.InvariantCulture) + "|" +
                   lastWriteTicks.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// SHA-256 (lower-case hex) over the ordinally sorted per-file tokens,
        /// joined by '\n'. Order-independent for the caller (the list is copied and
        /// sorted here), so Preview and the Gate-held re-check agree regardless of
        /// directory enumeration order. An empty/null list yields the hash of the
        /// empty string, so "nothing in scope" has a stable, matchable digest.
        /// </summary>
        internal static string BuildDigest(IList<string> perFileTokens) {
            List<string> tokens = new List<string>();
            if (perFileTokens != null) {
                for (int i = 0; i < perFileTokens.Count; i++) {
                    string t = perFileTokens[i];
                    if (t != null) tokens.Add(t);
                }
            }
            tokens.Sort(StringComparer.Ordinal);

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < tokens.Count; i++) {
                if (i > 0) sb.Append('\n');
                sb.Append(tokens[i]);
            }

            byte[] data = Encoding.UTF8.GetBytes(sb.ToString());
            using (SHA256 sha = SHA256.Create()) {
                byte[] hash = sha.ComputeHash(data);
                return ToHex(hash);
            }
        }

        // ---- helpers ---------------------------------------------------------

        static bool IsAllowedDays(int days) {
            for (int i = 0; i < AllowedDays.Length; i++)
                if (AllowedDays[i] == days) return true;
            return false;
        }

        static string ToHex(byte[] bytes) {
            if (bytes == null) return "";
            StringBuilder sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
