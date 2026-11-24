// Tiny, self-healing store for the Phase 5 privacy and lifecycle toggles, so that
// Program.cs, the tray and PrivacyForm all read and write ONE shared source of
// truth instead of each keeping its own copy. It persists four small flags to a
// human-readable, hand-editable text file next to the daily captures
// (MarkdownStore.DataRoot\settings.txt), in the same best-effort style as
// ExclusionStore/exclusions.txt.
//
// What it is NOT: this file never holds any captured text, window titles, hosts,
// paths or secrets — only the on/off state of the privacy features themselves.
// Load() never throws (a missing or corrupt file simply yields the documented
// defaults) and Save() is best-effort (a disk error loses at most this one round
// of toggles and never any captured content).
//
// Mutating a property only updates memory and raises Changed; it does NOT touch
// the disk. Callers batch their edits (e.g. in PrivacyForm) and then call Save()
// to persist — which is why the API exposes an explicit Save() distinct from the
// setters. Construct instances with the static Load() factory.
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace TypingRecorder {

    /// <summary>
    /// Shared, persisted Phase 5 toggles: encrypt-at-rest, retention window, and
    /// the idle auto-lock timeout. Obtain an instance from the static
    /// <see cref="Load"/> factory; mutate the typed properties (each raises
    /// <see cref="Changed"/> when the value actually changes); call
    /// <see cref="Save"/> to persist. No captured text is ever stored here.
    /// </summary>
    internal sealed class AppSettings {

        const string FileName = "settings.txt";
        const string TempName = "settings.tmp";
        const int MaxLines = 256;               // bound the parse so a corrupt/huge file can't stall startup

        const int DefaultRetentionDays = 30;
        const int DefaultIdleLockMinutes = 0;   // 0 = idle auto-lock off
        const int MaxIdleLockMinutes = 24 * 60; // clamp so a corrupt file can't arm an absurd timer

        // The only retention windows the UI offers; any other value snaps to the default.
        static readonly int[] AllowedRetentionDays = new int[] { 7, 30, 90, 365 };

        // Backing fields are volatile so a value set on the UI thread is visible to
        // any lifecycle/idle code that happens to read it from another thread.
        // Settings are effectively single-writer (the UI thread), so no lock guards
        // the setters; the gate lock below only serializes the file write in Save().
        volatile bool encryptAtRest;
        volatile bool retentionEnabled;
        volatile int retentionDays;
        volatile int idleLockMinutes;

        readonly object gate = new object();    // serializes disk writes in Save()

        /// <summary>Raised on the mutating thread, outside any lock, after a toggle
        /// value actually changes. Persisting is a separate step — see <see cref="Save"/>.</summary>
        internal event Action Changed;

        // Use Load() to obtain an instance; a fresh object starts at the documented defaults.
        AppSettings() {
            encryptAtRest = false;
            retentionEnabled = false;
            retentionDays = DefaultRetentionDays;
            idleLockMinutes = DefaultIdleLockMinutes;
        }

        // -- typed toggles -----------------------------------------------------

        /// <summary>Whether day files should be encrypted at rest. This is only the
        /// stored preference; the live encryption flag is MarkdownStore.Protection,
        /// flipped by the integrator's quiesce/convert toggle.</summary>
        internal bool EncryptAtRest {
            get { return encryptAtRest; }
            set {
                if (encryptAtRest == value) return;
                encryptAtRest = value;
                RaiseChanged();
            }
        }

        /// <summary>Whether old captures are automatically pruned after RetentionDays.</summary>
        internal bool RetentionEnabled {
            get { return retentionEnabled; }
            set {
                if (retentionEnabled == value) return;
                retentionEnabled = value;
                RaiseChanged();
            }
        }

        /// <summary>Retention window in days; always one of {7, 30, 90, 365}. An
        /// out-of-range assignment snaps to the default (30).</summary>
        internal int RetentionDays {
            get { return retentionDays; }
            set {
                int v = SnapRetentionDays(value);
                if (retentionDays == v) return;
                retentionDays = v;
                RaiseChanged();
            }
        }

        /// <summary>Idle minutes before the vault auto-locks; 0 disables it. Negative
        /// values clamp to 0 and anything above one day clamps down, so a corrupt
        /// file can never arm an absurd or overflowing timer downstream.</summary>
        internal int IdleLockMinutes {
            get { return idleLockMinutes; }
            set {
                int v = ClampIdle(value);
                if (idleLockMinutes == v) return;
                idleLockMinutes = v;
                RaiseChanged();
            }
        }

        // -- load / save -------------------------------------------------------

        /// <summary>Read settings.txt and return a populated instance. Never throws:
        /// a missing file, unreadable file or unparseable lines fall back to the
        /// documented defaults (per field, and whole-file on a hard read error).</summary>
        internal static AppSettings Load() {
            AppSettings s = new AppSettings();   // start from defaults; valid lines overwrite
            try {
                string path = Path.Combine(MarkdownStore.DataRoot, FileName);
                if (File.Exists(path)) {
                    string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                    int limit = lines.Length < MaxLines ? lines.Length : MaxLines;
                    for (int i = 0; i < limit; i++) {
                        string raw = lines[i];
                        if (raw == null) continue;
                        string line = raw.Trim();
                        if (line.Length == 0 || line[0] == '#') continue;   // blank / comment line
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;                              // need a non-empty key
                        string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                        string val = line.Substring(eq + 1).Trim();
                        s.Apply(key, val);
                    }
                }
            } catch {
                // Corrupt or unreadable file: hand back clean defaults rather than fail startup.
                return new AppSettings();
            }
            return s;
        }

        /// <summary>Persist the current toggles to settings.txt via an atomic
        /// temp-write + replace. Best-effort: a disk error silently keeps the
        /// in-memory state and never touches any captured content. Does not raise
        /// <see cref="Changed"/> (that signals value changes, not persistence).</summary>
        internal void Save() {
            try {
                lock (gate) {
                    string root = MarkdownStore.DataRoot;
                    Directory.CreateDirectory(root);
                    string final = Path.Combine(root, FileName);
                    string temp = Path.Combine(root, TempName);

                    StringBuilder sb = new StringBuilder();
                    sb.Append("# TypingRecorder settings\n");
                    sb.Append("# Privacy and lifecycle toggles. Lines starting with # are ignored.\n");
                    sb.Append("# No captured text is ever stored in this file.\n");
                    sb.Append("encryptAtRest=").Append(encryptAtRest ? "true" : "false").Append('\n');
                    sb.Append("retentionEnabled=").Append(retentionEnabled ? "true" : "false").Append('\n');
                    sb.Append("retentionDays=").Append(retentionDays.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    sb.Append("idleLockMinutes=").Append(idleLockMinutes.ToString(CultureInfo.InvariantCulture)).Append('\n');

                    File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                    ReplaceFile(temp, final);
                }
            } catch {
                // Best-effort: never let a disk error reach the UI thread or the capture path.
            }
        }

        // -- internals ---------------------------------------------------------

        // Apply one parsed key=value pair directly to the backing fields (no event:
        // this runs during Load on a brand-new, unsubscribed instance). Unknown keys
        // and unparseable values are ignored, leaving that field at its default, so
        // the store self-heals a partially corrupt file line by line.
        void Apply(string key, string val) {
            if (key == "encryptatrest") {
                encryptAtRest = ParseBool(val, encryptAtRest);
            } else if (key == "retentionenabled") {
                retentionEnabled = ParseBool(val, retentionEnabled);
            } else if (key == "retentiondays") {
                int n;
                if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                    retentionDays = SnapRetentionDays(n);
            } else if (key == "idlelockminutes") {
                int n;
                if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                    idleLockMinutes = ClampIdle(n);
            }
            // any other key is ignored (forward-compatible with future settings)
        }

        void RaiseChanged() {
            Action h = Changed;
            if (h != null) h();
        }

        // Accept the common truthy/falsey spellings; anything else keeps the fallback.
        static bool ParseBool(string s, bool fallback) {
            if (s == null) return fallback;
            string v = s.Trim().ToLowerInvariant();
            if (v == "true" || v == "1" || v == "yes" || v == "on") return true;
            if (v == "false" || v == "0" || v == "no" || v == "off") return false;
            return fallback;
        }

        // Snap an arbitrary day count to one of the allowed windows, else the default.
        static int SnapRetentionDays(int n) {
            for (int i = 0; i < AllowedRetentionDays.Length; i++) {
                if (AllowedRetentionDays[i] == n) return n;
            }
            return DefaultRetentionDays;
        }

        // Clamp idle minutes to [0, MaxIdleLockMinutes]; 0 means off.
        static int ClampIdle(int n) {
            if (n < 0) return 0;
            if (n > MaxIdleLockMinutes) return MaxIdleLockMinutes;
            return n;
        }

        // Prefer an atomic in-place replace; fall back to delete + move on the first
        // write or when Replace is unavailable (e.g. temp on another volume). Mirrors
        // ExclusionStore.ReplaceFile so both settings files behave identically.
        static void ReplaceFile(string temp, string final) {
            if (File.Exists(final)) {
                try {
                    File.Replace(temp, final, null);
                    return;
                } catch {
                    // fall through to delete + move
                }
                try { File.Delete(final); } catch { }
            }
            File.Move(temp, final);
        }
    }
}
