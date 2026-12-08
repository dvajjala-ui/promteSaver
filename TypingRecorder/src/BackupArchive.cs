// Portable export / import of the capture library.
//
// EXPORT produces a readable ZIP of the DECRYPTED day files plus the overlay and
// an advisory manifest. That ZIP doubles as the encryption feature's "readable
// export". When a passphrase is supplied, the ZIP bytes are wrapped in a single
// self-contained envelope for cross-machine transfer (the local DPAPI / data key
// never travels, so a passphrase is the only portable secret).
//
// IMPORT is additive and idempotent: it unions new day entries by fingerprint
// (never rewriting existing evidence) and propagates overlay pins / soft-deletes /
// purge-tombstones onto the matching local entries. An imported purge can hide a
// local entry, but an older backup can never resurrect a locally purged entry —
// the local purge tombstone always wins.
//
// Ports apps/local-web/backup.ts (the passphrase envelope) and
// packages/local-store/archive.ts (export / import snapshot semantics) to C# 5.
// The TypeScript used AES-256-GCM + scrypt; neither ships in .NET Framework, so
// this uses AES-256-CBC + HMAC-SHA256 Encrypt-then-MAC and PBKDF2-SHA256, exactly
// as the project's P5 spec/corrections require.
//
// Envelope wire format (little else is needed because the payload is a ZIP):
//   magic "TRBKP1" (6) | salt (32) | iv (16) | ciphertext | hmac (32)
//   key    = PBKDF2-SHA256(passphrase, salt, 200000, 64 bytes); first 32 = AES
//            key, next 32 = HMAC key.
//   cipher = AES-256-CBC(PKCS7) over the ZIP bytes.
//   hmac   = HMAC-SHA256 over magic|salt|iv|ciphertext (Encrypt-then-MAC). The
//            MAC is verified in constant time BEFORE any decryption, so there is
//            no padding-oracle surface.
//
// INTEGRATOR / DEPENDENCY NOTES (see the module's deviation list):
//   * This module calls MarkdownStore.ReadDay(dayKey) for ALWAYS-decrypted day
//     text. That method is part of the MarkdownStore encryption seam added during
//     wiring (ReadDay / .md.enc routing); it does not exist in the pre-seam tree.
//     Everything else here uses already-shipped APIs (ListFiles, Append, Read,
//     CaptureParser, CaptureOverlayStore, Fingerprints).
//   * Export/Import/Preview are synchronous and do PBKDF2 (200k) + disk I/O; the
//     caller must run them OFF the WinForms UI thread and marshal results back.
//   * After a successful Import the CALLER triggers CaptureIndex.BeginBuild(). A
//     live CaptureIndex owns overlay.tsv in memory and will overwrite this
//     module's on-disk overlay merge on its next debounced save, so import must
//     run with the index quiesced and the overlay reloaded afterwards.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TypingRecorder {

    /// <summary>Result of a Preview/Import, or the "encrypted?" flag of an Export.</summary>
    internal sealed class ImportResult {
        public int DaysMerged;         // days that gained at least one new entry
        public int EntriesAdded;       // entries appended (would-be-appended on Preview)
        public int EntriesSkipped;     // entries already present (fingerprint union)
        public int TombstonesApplied;  // local entries newly hidden by an imported deletion
        public bool Encrypted;         // the source was a passphrase envelope
    }

    internal static class BackupArchive {

        // ---- limits ----------------------------------------------------------
        // The envelope / ZIP that import reads is bounded so a huge or hostile
        // backup can never exhaust RAM. Decompressed content is separately capped
        // against a zip bomb.
        const long MaxBackupBytes = 64L * 1024 * 1024;        // 64 MiB file cap
        const long MaxEntryBytes = 64L * 1024 * 1024;         // per-entry decompressed cap
        const long MaxDecompressedBytes = 128L * 1024 * 1024; // total decompressed cap

        // ---- envelope / KDF --------------------------------------------------
        const int Pbkdf2Iterations = 200000;
        const int SaltLen = 32;
        const int IvLen = 16;
        const int MacLen = 32;
        const int EncKeyLen = 32;
        const int MinPassphrase = 12;
        const int MaxPassphrase = 1024;

        // "TRBKP1" in ASCII. Built from bytes so the magic is exact regardless of
        // how this source file is itself encoded on disk.
        static readonly byte[] Magic = new byte[] {
            (byte)'T', (byte)'R', (byte)'B', (byte)'K', (byte)'P', (byte)'1'
        };

        // ---- manifest (advisory only) ---------------------------------------
        const int ManifestVersion = 1;
        const string AppVersion = "0.9";

        // ---- zip layout ------------------------------------------------------
        const string CapturesPrefix = "captures/";
        const string OverlayEntryName = "index/overlay.tsv";
        const string ManifestEntryName = "manifest.json";
        const string OverlayFileName = "overlay.tsv";

        // Purge tombstone sentinel. MUST match CaptureIndex: a soft-delete uses a
        // real DateTime, a purge uses DateTime.MinValue.
        static readonly DateTime PurgeTombstone = DateTime.MinValue;

        // =====================================================================
        //  PUBLIC API
        // =====================================================================

        /// <summary>Write a portable backup to <paramref name="destPath"/>. A null
        /// passphrase writes a readable ZIP; a non-null passphrase wraps that ZIP in
        /// an encrypted envelope.</summary>
        internal static void Export(string destPath, string passphrase) {
            if (string.IsNullOrEmpty(destPath))
                throw new ArgumentException("A destination path is required.", "destPath");

            bool encrypt = passphrase != null;
            if (encrypt) ValidatePassphrase(passphrase);

            byte[] zipBytes = BuildZipBytes();
            try {
                if (zipBytes.LongLength > MaxBackupBytes)
                    throw new InvalidOperationException(
                        "The capture library is too large for a single portable backup (over 64 MiB).");

                byte[] output;
                if (encrypt) {
                    output = EncryptEnvelope(zipBytes, passphrase);
                    if (output.LongLength > MaxBackupBytes)
                        throw new InvalidOperationException(
                            "The encrypted backup exceeds the 64 MiB portable limit.");
                } else {
                    output = zipBytes;
                }
                WriteAtomic(destPath, output);
            } finally {
                Array.Clear(zipBytes, 0, zipBytes.Length);
            }
        }

        /// <summary>Compute what an import would change, writing nothing.</summary>
        internal static ImportResult Preview(string srcPath, string passphrase) {
            return Merge(srcPath, passphrase, false);
        }

        /// <summary>Import additively: append new entries and propagate overlay
        /// deletions. Returns the merge counts.</summary>
        internal static ImportResult Import(string srcPath, string passphrase) {
            return Merge(srcPath, passphrase, true);
        }

        // =====================================================================
        //  EXPORT
        // =====================================================================

        static byte[] BuildZipBytes() {
            MemoryStream ms = new MemoryStream();
            try {
                using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, true)) {
                    AddZipText(zip, ManifestEntryName, BuildManifest());

                    List<string> dayKeys = LocalDayKeys();
                    for (int i = 0; i < dayKeys.Count; i++) {
                        string dayKey = dayKeys[i];
                        string plain = ReadLocalDay(dayKey);   // ALWAYS decrypted plaintext
                        if (string.IsNullOrEmpty(plain)) continue;
                        AddZipText(zip, CapturesPrefix + dayKey + ".md", plain);
                    }

                    string overlay = ReadLocalOverlayText();
                    AddZipText(zip, OverlayEntryName, overlay == null ? "" : overlay);
                }
                return ms.ToArray();
            } finally {
                ms.Dispose();
            }
        }

        // Advisory manifest. Hand-rolled on purpose: pulling a JSON package would
        // break the single-exe guarantee, and the authoritative data lives in the
        // day .md files (CaptureParser) and overlay.tsv (CaptureOverlayStore), not
        // here. Import does not depend on this file.
        static string BuildManifest() {
            string iso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            StringBuilder sb = new StringBuilder();
            sb.Append("{");
            sb.Append("\"version\":").Append(ManifestVersion.ToString(CultureInfo.InvariantCulture)).Append(",");
            sb.Append("\"exportedAtUtc\":\"").Append(iso).Append("\",");
            sb.Append("\"appVersion\":\"").Append(AppVersion).Append("\",");
            sb.Append("\"encryptedAtRest\":false");
            sb.Append("}\n");
            return sb.ToString();
        }

        static void AddZipText(ZipArchive zip, string path, string text) {
            ZipArchiveEntry entry = zip.CreateEntry(path, CompressionLevel.Optimal);
            using (Stream s = entry.Open())
            using (StreamWriter w = new StreamWriter(s, new UTF8Encoding(false))) {
                w.Write(text == null ? "" : text);
            }
        }

        // =====================================================================
        //  IMPORT / PREVIEW
        // =====================================================================

        static ImportResult Merge(string srcPath, string passphrase, bool apply) {
            if (string.IsNullOrEmpty(srcPath))
                throw new ArgumentException("A source path is required.", "srcPath");

            ImportResult result = new ImportResult();

            byte[] raw = ReadFileBounded(srcPath, MaxBackupBytes);
            bool encrypted = HasMagic(raw);
            result.Encrypted = encrypted;

            byte[] zipBytes;
            if (encrypted) {
                if (passphrase == null)
                    throw new InvalidOperationException(
                        "This backup is encrypted. Enter its passphrase to import it.");
                ValidatePassphrase(passphrase);
                zipBytes = DecryptEnvelope(raw, passphrase); // throws on wrong passphrase / tamper
            } else {
                zipBytes = raw;
            }

            Dictionary<string, string> importedDays = new Dictionary<string, string>(StringComparer.Ordinal);
            string importedOverlayText = null;

            MemoryStream ms = new MemoryStream(zipBytes, false);
            try {
                using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Read)) {
                    long[] budget = new long[1];
                    foreach (ZipArchiveEntry entry in zip.Entries) {
                        if (entry == null) continue;
                        string full = entry.FullName;
                        if (string.IsNullOrEmpty(full)) continue;

                        // Zip-slip / traversal guard. The derived dayKey and the one
                        // literal overlay name are the ONLY things ever used to route a
                        // write, and never joined to a filesystem path, so traversal is
                        // structurally impossible; these checks reject it up front too.
                        if (full.IndexOf("..", StringComparison.Ordinal) >= 0) continue;
                        if (full.IndexOf('\\') >= 0) continue;

                        if (full.StartsWith(CapturesPrefix, StringComparison.Ordinal)) {
                            string basename = full.Substring(CapturesPrefix.Length);
                            if (basename.IndexOf('/') >= 0) continue;               // no nested path
                            if (!basename.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
                            string dayKey;
                            if (!CaptureParser.TryDayKeyFromFileName(basename, out dayKey) ||
                                string.IsNullOrEmpty(dayKey)) continue;
                            // The only accepted capture name is the sanitized "<yyyy-MM-dd>.md".
                            if (!string.Equals(basename, dayKey + ".md", StringComparison.Ordinal)) continue;
                            importedDays[dayKey] = ReadEntryBounded(entry, budget);
                        } else if (string.Equals(full, OverlayEntryName, StringComparison.Ordinal)) {
                            importedOverlayText = ReadEntryBounded(entry, budget);
                        }
                        // manifest.json and anything else: advisory / ignored.
                    }
                }
            } finally {
                ms.Dispose();
            }

            // Days first, so the overlay step can map imported deletions onto the
            // entries this import just appended as well as the existing ones.
            HashSet<string> addedFps = new HashSet<string>(StringComparer.Ordinal);
            List<string> dayOrder = new List<string>(importedDays.Keys);
            dayOrder.Sort(StringComparer.Ordinal);
            for (int i = 0; i < dayOrder.Count; i++) {
                string dayKey = dayOrder[i];
                MergeDay(dayKey, importedDays[dayKey], apply, result, addedFps);
            }

            if (!string.IsNullOrEmpty(importedOverlayText))
                MergeOverlay(importedOverlayText, apply, result, addedFps);

            if (!object.ReferenceEquals(zipBytes, raw))
                Array.Clear(zipBytes, 0, zipBytes.Length);
            return result;
        }

        // Fingerprint-union append for one day. Entries whose fingerprint already
        // exists locally are skipped; new ones are appended through MarkdownStore
        // (so an encrypted .md.enc day stays encrypted) in append order.
        static void MergeDay(string dayKey, string importedText, bool apply,
                             ImportResult r, HashSet<string> addedFps) {
            if (string.IsNullOrEmpty(dayKey)) return;

            HashSet<string> present = LocalDayFingerprints(dayKey);
            List<ParsedEntry> imported = CaptureParser.Parse(dayKey, importedText);
            if (imported == null) return;

            bool dayChanged = false;
            for (int i = 0; i < imported.Count; i++) {
                ParsedEntry p = imported[i];
                if (p == null) continue;
                // Empty bodies are a no-op for MarkdownStore.Append; skipping them
                // keeps import idempotent (they would never round-trip into 'present').
                if (string.IsNullOrEmpty(p.Body)) { r.EntriesSkipped++; continue; }

                // Defense-in-depth: mask secrets on import too, so every write path is
                // consistent and a hand-edited, foreign, or older-version backup cannot
                // reintroduce an unmasked secret into the vault. Mask BEFORE fingerprinting
                // so the stored body and its dedup fingerprint agree with what a later
                // import computes from disk — import stays idempotent. (Real backups are
                // already masked at capture, so this is a no-op for them.)
                p.Body = Redaction.Mask(p.Body);

                string fp = FingerprintOf(p);
                if (present.Contains(fp)) { r.EntriesSkipped++; continue; }

                if (apply) {
                    try {
                        MarkdownStore.Append(p.When, p.App, p.Title, p.Host, p.PathTail, p.Via, p.Body);
                    } catch {
                        r.EntriesSkipped++;
                        continue;
                    }
                }
                present.Add(fp);   // so a duplicate later in the same import is skipped
                addedFps.Add(fp);
                r.EntriesAdded++;
                dayChanged = true;
            }
            if (dayChanged) r.DaysMerged++;
        }

        // Propagate imported pins / soft-deletes / purge-tombstones onto the local
        // entries that share a fingerprint. Deletion rules (imported-deletion
        // propagation): a local purge always wins; otherwise an imported purge or
        // soft-delete hides the local match.
        static void MergeOverlay(string importedOverlayText, bool apply,
                                 ImportResult r, HashSet<string> addedFps) {
            Dictionary<string, EntryState> importedOverlay = LoadOverlayFromText(importedOverlayText);
            if (importedOverlay == null || importedOverlay.Count == 0) return;

            // Imported state indexed by fingerprint; ambiguous (duplicate) fingerprints
            // are dropped so a pin/delete can never mis-apply.
            Dictionary<string, EntryState> importedByFp = new Dictionary<string, EntryState>(StringComparer.Ordinal);
            HashSet<string> dupImportedFp = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, EntryState> kv in importedOverlay) {
                EntryState st = kv.Value;
                if (st == null || string.IsNullOrEmpty(st.Fingerprint)) continue;
                if (importedByFp.ContainsKey(st.Fingerprint)) dupImportedFp.Add(st.Fingerprint);
                else importedByFp[st.Fingerprint] = st;
            }
            foreach (string fp in dupImportedFp) importedByFp.Remove(fp);
            if (importedByFp.Count == 0) return;

            // Local fingerprint -> entryId. On import the day files were just
            // appended, so this includes the new entries; on preview nothing was
            // written, so would-be-added fingerprints are added as placeholders
            // (treated as "no local state") purely for the TombstonesApplied count.
            Dictionary<string, string> fpToLocalId = new Dictionary<string, string>(StringComparer.Ordinal);
            HashSet<string> dupLocalFp = new HashSet<string>(StringComparer.Ordinal);
            List<string> dayKeys = LocalDayKeys();
            for (int i = 0; i < dayKeys.Count; i++) {
                string text = ReadLocalDay(dayKeys[i]);
                if (string.IsNullOrEmpty(text)) continue;
                List<ParsedEntry> parsed = CaptureParser.Parse(dayKeys[i], text);
                List<EntryMeta> metas = CaptureParser.ToMeta(dayKeys[i], parsed);
                if (metas == null) continue;
                for (int k = 0; k < metas.Count; k++) {
                    EntryMeta m = metas[k];
                    if (m == null || string.IsNullOrEmpty(m.Fingerprint)) continue;
                    if (fpToLocalId.ContainsKey(m.Fingerprint)) dupLocalFp.Add(m.Fingerprint);
                    else fpToLocalId[m.Fingerprint] = m.EntryId;
                }
            }
            if (!apply) {
                foreach (string fp in addedFps) {
                    if (!fpToLocalId.ContainsKey(fp) && !dupLocalFp.Contains(fp))
                        fpToLocalId[fp] = "";   // placeholder (no local overlay row)
                }
            }

            Dictionary<string, EntryState> localOverlay = null;
            try { localOverlay = CaptureOverlayStore.Load(IndexDir); } catch { localOverlay = null; }
            if (localOverlay == null)
                localOverlay = new Dictionary<string, EntryState>(StringComparer.Ordinal);

            bool changed = false;
            foreach (KeyValuePair<string, EntryState> kv in importedByFp) {
                string fp = kv.Key;
                if (dupLocalFp.Contains(fp)) continue;               // ambiguous locally -> skip
                string localId;
                if (!fpToLocalId.TryGetValue(fp, out localId)) continue; // no local entry -> nothing to hide
                bool placeholder = string.IsNullOrEmpty(localId);

                EntryState local = null;
                if (!placeholder) localOverlay.TryGetValue(localId, out local);

                bool countTomb;
                EntryState merged = MergeStates(local, kv.Value, fp, out countTomb);
                if (countTomb) r.TombstonesApplied++;

                if (apply && !placeholder) {
                    if (merged == null) {
                        if (local != null) { localOverlay.Remove(localId); changed = true; }
                    } else if (!StatesEqual(local, merged)) {
                        localOverlay[localId] = merged; changed = true;
                    }
                }
            }

            if (apply && changed) {
                try { CaptureOverlayStore.Save(IndexDir, localOverlay); } catch { }
            }
        }

        // Combine a local and an imported overlay state. Pins and open-counts union;
        // deletions follow the propagation rules. 'countTomb' is set when the import
        // newly hides (or strengthens the hiding of) a local entry.
        static EntryState MergeStates(EntryState local, EntryState imported, string fp, out bool countTomb) {
            countTomb = false;

            bool localPurged = IsPurged(local);
            bool localDeleted = local != null && local.DeletedAt.HasValue && !localPurged;
            bool importedPurged = IsPurged(imported);
            bool importedDeleted = imported != null && imported.DeletedAt.HasValue && !importedPurged;

            EntryState m = new EntryState();
            m.Pinned = (local != null && local.Pinned) || (imported != null && imported.Pinned);
            int localOpen = local != null ? local.OpenCount : 0;
            int importedOpen = imported != null ? imported.OpenCount : 0;
            m.OpenCount = localOpen >= importedOpen ? localOpen : importedOpen;
            m.Fingerprint = fp;

            bool resultPurged = false;
            bool resultDeleted = false;
            if (localPurged) {
                m.DeletedAt = PurgeTombstone; resultPurged = true;      // local purge wins
            } else if (importedPurged) {
                m.DeletedAt = PurgeTombstone; resultPurged = true;      // imported purge hides local
            } else if (localDeleted) {
                m.DeletedAt = local.DeletedAt; resultDeleted = true;    // keep local soft-delete
            } else if (importedDeleted) {
                m.DeletedAt = imported.DeletedAt; resultDeleted = true; // propagate imported soft-delete
            } else {
                m.DeletedAt = null;
            }

            if ((resultPurged && !localPurged) || (resultDeleted && !localDeleted && !localPurged))
                countTomb = true;

            // Nothing worth persisting collapses to no row (matches the overlay's
            // own default-row rule), so an all-default merge removes a stale row.
            if (!m.Pinned && !m.DeletedAt.HasValue && m.OpenCount <= 0) return null;
            return m;
        }

        // =====================================================================
        //  LOCAL STATE HELPERS
        // =====================================================================

        static string IndexDir {
            get { return Path.Combine(MarkdownStore.DataRoot, "index"); }
        }

        // Distinct day keys present locally (a .md and a .md.enc for the same day
        // collapse to one; ReadLocalDay resolves the authoritative file).
        static List<string> LocalDayKeys() {
            List<string> keys = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            List<CaptureFile> files = null;
            try { files = MarkdownStore.ListFiles(); } catch { files = null; }
            if (files != null) {
                for (int i = 0; i < files.Count; i++) {
                    CaptureFile f = files[i];
                    if (f == null) continue;
                    string dayKey;
                    if (!CaptureParser.TryDayKeyFromFileName(f.Name, out dayKey) ||
                        string.IsNullOrEmpty(dayKey)) continue;
                    if (seen.Add(dayKey)) keys.Add(dayKey);
                }
            }
            return keys;
        }

        // Decrypted plaintext for one day via the MarkdownStore seam. Null on any
        // failure or absence.
        static string ReadLocalDay(string dayKey) {
            try { return MarkdownStore.ReadDay(dayKey); }
            catch { return null; }
        }

        static HashSet<string> LocalDayFingerprints(string dayKey) {
            HashSet<string> set = new HashSet<string>(StringComparer.Ordinal);
            string text = ReadLocalDay(dayKey);
            if (string.IsNullOrEmpty(text)) return set;
            List<ParsedEntry> parsed = CaptureParser.Parse(dayKey, text);
            if (parsed == null) return set;
            for (int i = 0; i < parsed.Count; i++) {
                ParsedEntry p = parsed[i];
                if (p == null || string.IsNullOrEmpty(p.Body)) continue;
                set.Add(FingerprintOf(p));
            }
            return set;
        }

        // Same derivation CaptureParser.ToMeta uses, so import dedup agrees exactly
        // with the index/overlay fingerprint space.
        static string FingerprintOf(ParsedEntry p) {
            string timeText = p.When.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            return Fingerprints.Of(timeText, p.App, p.Host, p.Body);
        }

        static string ReadLocalOverlayText() {
            try {
                string path = Path.Combine(IndexDir, OverlayFileName);
                if (!File.Exists(path)) return "";
                return File.ReadAllText(path, Encoding.UTF8);
            } catch { return ""; }
        }

        // Parse an imported overlay TSV through the real CaptureOverlayStore loader
        // (identical validation / drift semantics) via a throwaway temp directory.
        static Dictionary<string, EntryState> LoadOverlayFromText(string text) {
            Dictionary<string, EntryState> empty = new Dictionary<string, EntryState>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(text)) return empty;
            string dir = Path.Combine(Path.GetTempPath(), "TRImport-" + Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, OverlayFileName), text, new UTF8Encoding(false));
                return CaptureOverlayStore.Load(dir);
            } catch {
                return empty;
            } finally {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        static bool IsPurged(EntryState st) {
            return st != null && st.DeletedAt.HasValue && st.DeletedAt.Value == PurgeTombstone;
        }

        static bool StatesEqual(EntryState a, EntryState b) {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            if (a.Pinned != b.Pinned) return false;
            if (a.OpenCount != b.OpenCount) return false;
            bool ad = a.DeletedAt.HasValue, bd = b.DeletedAt.HasValue;
            if (ad != bd) return false;
            if (ad && a.DeletedAt.Value != b.DeletedAt.Value) return false;
            return string.Equals(a.Fingerprint, b.Fingerprint, StringComparison.Ordinal);
        }

        // =====================================================================
        //  CRYPTO (AES-256-CBC + HMAC-SHA256 Encrypt-then-MAC, PBKDF2-SHA256)
        // =====================================================================

        static void ValidatePassphrase(string passphrase) {
            if (passphrase == null || passphrase.Length < MinPassphrase || passphrase.Length > MaxPassphrase)
                throw new ArgumentException("The backup passphrase must be 12 to 1024 characters.");
        }

        static byte[] EncryptEnvelope(byte[] plain, string passphrase) {
            byte[] salt = RandomBytes(SaltLen);
            byte[] iv = RandomBytes(IvLen);
            byte[] dk = Pbkdf2(passphrase, salt, Pbkdf2Iterations, EncKeyLen + MacLen);
            byte[] encKey = new byte[EncKeyLen];
            byte[] macKey = new byte[MacLen];
            try {
                Buffer.BlockCopy(dk, 0, encKey, 0, EncKeyLen);
                Buffer.BlockCopy(dk, EncKeyLen, macKey, 0, MacLen);

                byte[] cipher = AesCbcEncrypt(encKey, iv, plain);
                byte[] mac = HmacSha256(macKey, Concat(Magic, salt, iv, cipher));
                return Concat(Magic, salt, iv, cipher, mac);
            } finally {
                Array.Clear(dk, 0, dk.Length);
                Array.Clear(encKey, 0, encKey.Length);
                Array.Clear(macKey, 0, macKey.Length);
            }
        }

        static byte[] DecryptEnvelope(byte[] env, string passphrase) {
            int minLen = Magic.Length + SaltLen + IvLen + 16 + MacLen; // >= one cipher block
            if (env == null || env.LongLength > MaxBackupBytes || env.Length < minLen || !HasMagic(env))
                throw new InvalidDataException("This is not a recognized TypingRecorder backup, or it is damaged.");

            int offset = Magic.Length;
            byte[] salt = Slice(env, offset, SaltLen); offset += SaltLen;
            byte[] iv = Slice(env, offset, IvLen); offset += IvLen;
            int cipherLen = env.Length - offset - MacLen;
            if (cipherLen <= 0 || (cipherLen % 16) != 0)
                throw new InvalidDataException("The backup is damaged.");
            byte[] cipher = Slice(env, offset, cipherLen);
            byte[] mac = Slice(env, env.Length - MacLen, MacLen);

            byte[] dk = Pbkdf2(passphrase, salt, Pbkdf2Iterations, EncKeyLen + MacLen);
            byte[] encKey = new byte[EncKeyLen];
            byte[] macKey = new byte[MacLen];
            try {
                Buffer.BlockCopy(dk, 0, encKey, 0, EncKeyLen);
                Buffer.BlockCopy(dk, EncKeyLen, macKey, 0, MacLen);

                // Authenticate magic|salt|iv|ciphertext (everything but the tag)
                // BEFORE decrypting, in constant time.
                byte[] expected = HmacSha256(macKey, Slice(env, 0, env.Length - MacLen));
                if (!FixedTimeEquals(expected, mac))
                    throw new CryptographicException("The backup passphrase is incorrect, or the file has been altered.");

                return AesCbcDecrypt(encKey, iv, cipher);
            } finally {
                Array.Clear(dk, 0, dk.Length);
                Array.Clear(encKey, 0, encKey.Length);
                Array.Clear(macKey, 0, macKey.Length);
            }
        }

        static byte[] AesCbcEncrypt(byte[] key, byte[] iv, byte[] plain) {
            using (AesManaged aes = new AesManaged()) {
                aes.KeySize = 256;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = key;
                aes.IV = iv;
                using (ICryptoTransform enc = aes.CreateEncryptor()) {
                    return enc.TransformFinalBlock(plain, 0, plain.Length);
                }
            }
        }

        static byte[] AesCbcDecrypt(byte[] key, byte[] iv, byte[] cipher) {
            using (AesManaged aes = new AesManaged()) {
                aes.KeySize = 256;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = key;
                aes.IV = iv;
                using (ICryptoTransform dec = aes.CreateDecryptor()) {
                    try {
                        return dec.TransformFinalBlock(cipher, 0, cipher.Length);
                    } catch (CryptographicException) {
                        // The MAC already authenticated the ciphertext; a padding
                        // failure here can only mean corruption.
                        throw new InvalidDataException("The backup is damaged.");
                    }
                }
            }
        }

        static byte[] Pbkdf2(string passphrase, byte[] salt, int iters, int len) {
            byte[] pw = Encoding.UTF8.GetBytes(passphrase);
            try {
                // The 4-arg ctor (explicit SHA-256) is a .NET Framework 4.7.2 API,
                // matching the project's pinned target.
                using (Rfc2898DeriveBytes kdf = new Rfc2898DeriveBytes(pw, salt, iters, HashAlgorithmName.SHA256)) {
                    return kdf.GetBytes(len);
                }
            } finally {
                Array.Clear(pw, 0, pw.Length);
            }
        }

        static byte[] HmacSha256(byte[] key, byte[] data) {
            using (HMACSHA256 h = new HMACSHA256(key)) {
                return h.ComputeHash(data);
            }
        }

        static byte[] RandomBytes(int n) {
            byte[] b = new byte[n];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) {
                rng.GetBytes(b);
            }
            return b;
        }

        static bool FixedTimeEquals(byte[] a, byte[] b) {
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static bool HasMagic(byte[] data) {
            if (data == null || data.Length < Magic.Length) return false;
            for (int i = 0; i < Magic.Length; i++)
                if (data[i] != Magic[i]) return false;
            return true;
        }

        static byte[] Concat(params byte[][] parts) {
            long total = 0;
            for (int i = 0; i < parts.Length; i++) total += parts[i].Length;
            byte[] result = new byte[total];
            int off = 0;
            for (int i = 0; i < parts.Length; i++) {
                Buffer.BlockCopy(parts[i], 0, result, off, parts[i].Length);
                off += parts[i].Length;
            }
            return result;
        }

        static byte[] Slice(byte[] src, int offset, int len) {
            byte[] b = new byte[len];
            Buffer.BlockCopy(src, offset, b, 0, len);
            return b;
        }

        // =====================================================================
        //  BOUNDED FILE / ENTRY I/O
        // =====================================================================

        static byte[] ReadFileBounded(string path, long max) {
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists) throw new FileNotFoundException("Backup file not found.", path);
            if (fi.Length > max) throw new InvalidDataException("The backup file is too large (over 64 MiB).");
            byte[] data = File.ReadAllBytes(path);
            if (data.LongLength > max) throw new InvalidDataException("The backup file is too large (over 64 MiB).");
            return data;
        }

        // Stream a zip entry to text with per-entry and cumulative caps so a zip
        // bomb cannot blow up memory. 'budget[0]' carries the running total across
        // all entries of one archive.
        static string ReadEntryBounded(ZipArchiveEntry entry, long[] budget) {
            using (Stream s = entry.Open())
            using (MemoryStream mem = new MemoryStream()) {
                byte[] buf = new byte[65536];
                long entryCount = 0;
                int read;
                while ((read = s.Read(buf, 0, buf.Length)) > 0) {
                    entryCount += read;
                    budget[0] += read;
                    if (entryCount > MaxEntryBytes || budget[0] > MaxDecompressedBytes)
                        throw new InvalidDataException("The backup content exceeds the supported size.");
                    mem.Write(buf, 0, read);
                }
                return new UTF8Encoding(false).GetString(mem.ToArray());
            }
        }

        static void WriteAtomic(string destPath, byte[] data) {
            string dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = destPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool moved = false;
            try {
                File.WriteAllBytes(temp, data);
                if (File.Exists(destPath)) {
                    try {
                        File.Replace(temp, destPath, null);
                        moved = true;
                        return;
                    } catch {
                        try { File.Delete(destPath); } catch { }
                    }
                }
                File.Move(temp, destPath);
                moved = true;
            } finally {
                if (!moved) { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
            }
        }
    }
}
