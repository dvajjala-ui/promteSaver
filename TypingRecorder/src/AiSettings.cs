// Local-only configuration for the optional Phase 6 cloud-AI review. Holds the
// provider settings model (ported from packages/local-store/ai-settings.ts) and
// a DPAPI-backed store that keeps the Groq API key encrypted at rest.
//
// The feature is OFF by default. The API key is NEVER written in plaintext: the
// record (enabled / model / key) is wrapped by the sibling Dpapi helper
// (CurrentUser-scope DPAPI + app entropy) before it ever touches the disk, and
// the blob lives in ai-settings.dat in the DataRoot ROOT - deliberately outside
// captures/ so OpenDataFolder and any future captures export can never pick up
// the key. The key is never logged, never placed in the live feed and never put
// into a diagnostic snapshot; this module only ever hands it back inside the
// AiSettings returned from Load, for AiClient to place in the Authorization
// header of a request the user has explicitly previewed and consented to.
//
// Validate() ports the TypeScript regexes exactly (strict start/end anchors so a
// stray newline cannot sneak into the key or model), returning null on success
// or a fixed, key-free message on failure for AiSettingsForm to display.
//
// Persistence mirrors CaptureOverlayStore: Directory.CreateDirectory(DataRoot)
// then an atomic temp+replace (File.Replace with a delete+move fallback). Load
// never throws - any missing, foreign or corrupt file degrades to the disabled
// defaults, so a copied ai-settings.dat just means "AI off, re-enter the key".
// Save lets a genuine disk/crypto failure propagate so AiSettingsForm can tell
// the user; the thrown message never contains the key.
//
// Compatible with .NET Framework 4.7.2 / C# 5 (csc.exe): classic fields and
// methods, string concatenation (no interpolation), the ?: and ?? operators
// only, no expression-bodied members, tuples or pattern matching.
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace TypingRecorder {

    /// <summary>
    /// Provider settings for the optional cloud-AI review: the Groq API key, the
    /// model id and whether the feature is enabled. A plain data holder with no
    /// behaviour. OFF by default - Enabled defaults to false.
    /// </summary>
    internal sealed class AiSettings {
        public string ApiKey;
        public string Model;
        public bool Enabled;
    }

    /// <summary>
    /// Validates and persists <see cref="AiSettings"/>. The key is stored only as
    /// a DPAPI blob in ai-settings.dat under the DataRoot root, never in plaintext
    /// and never inside captures/.
    /// </summary>
    internal static class AiSettingsStore {

        // Ported from ai-settings.ts (DEFAULT_GROQ_MODEL) and ai.ts (GROQ_ENDPOINT).
        internal const string DefaultModel = "llama-3.3-70b-versatile";
        internal const string Endpoint = "https://api.groq.com/openai/v1/chat/completions";

        // The key blob lives in the DataRoot root (NOT under captures/ or index/)
        // so OpenDataFolder, which opens CaptureDir, and any future captures-folder
        // export can never include it.
        const string FileName = "ai-settings.dat";
        const string TempName = "ai-settings.tmp";

        static readonly object Gate = new object();

        // Ported validation patterns. \A ... \z (not ^ ... $) anchor to the exact
        // start and end of the string, so a trailing newline cannot pass - matching
        // JavaScript's /^...$/ without the multiline flag. A short match timeout
        // mirrors Redaction.cs; these anchored, bounded patterns cannot backtrack.
        static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
        static readonly Regex KeyRx =
            new Regex(@"\Agsk_[A-Za-z0-9_-]{12,200}\z", RegexOptions.CultureInvariant, MatchTimeout);
        static readonly Regex ModelRx =
            new Regex(@"\A[A-Za-z0-9][A-Za-z0-9_./-]{0,99}\z", RegexOptions.CultureInvariant, MatchTimeout);

        // ---- validation ------------------------------------------------------

        /// <summary>
        /// Returns null when <paramref name="s"/> is a valid provider configuration,
        /// or a short, key-free message describing the first problem. Ported from
        /// validateAISettings in ai-settings.ts. In C# the Enabled flag is always an
        /// explicit bool, so only the key and model shapes need checking.
        /// </summary>
        internal static string Validate(AiSettings s) {
            if (s == null)
                return "Enter your Groq API key and model to set up AI review.";
            try {
                if (s.ApiKey == null || !KeyRx.IsMatch(s.ApiKey))
                    return "That does not look like a Groq API key. Groq keys start with \"gsk_\".";
                if (s.Model == null || !ModelRx.IsMatch(s.Model))
                    return "Enter a valid model ID, for example " + DefaultModel + ".";
            } catch (Exception) {
                // Never echo the key or an exception message; fail closed as "invalid".
                return "The settings could not be checked. Review the key and model ID and try again.";
            }
            return null;
        }

        // ---- load ------------------------------------------------------------

        /// <summary>
        /// Loads the stored settings, or returns the disabled defaults when the file
        /// is absent, was protected for another user/machine, or is corrupt. Never
        /// throws; the key, when present, is returned only inside the result.
        /// </summary>
        internal static AiSettings Load() {
            lock (Gate) {
                byte[] plain = null;
                try {
                    string path = Path.Combine(MarkdownStore.DataRoot, FileName);
                    if (!File.Exists(path)) return Defaults();
                    byte[] blob = File.ReadAllBytes(path);
                    if (blob == null || blob.Length == 0) return Defaults();
                    plain = Dpapi.Unprotect(blob);
                    if (plain == null || plain.Length == 0) return Defaults();
                    string text = Encoding.UTF8.GetString(plain);
                    AiSettings parsed = ParsePlaintext(text);
                    return (parsed != null) ? parsed : Defaults();
                } catch (Exception) {
                    return Defaults();
                } finally {
                    if (plain != null) Array.Clear(plain, 0, plain.Length);
                }
            }
        }

        // ---- save ------------------------------------------------------------

        /// <summary>
        /// Encrypts the settings with the sibling DPAPI helper and writes them
        /// atomically (temp + replace, like CaptureOverlayStore) to ai-settings.dat
        /// in the DataRoot root. Throws on a genuine disk or crypto failure so the
        /// caller can surface it; the thrown message never contains the key, and no
        /// plaintext blob is ever written.
        /// </summary>
        internal static void Save(AiSettings s) {
            if (s == null) s = Defaults();

            string enabled = s.Enabled ? "true" : "false";
            string model = (s.Model != null) ? s.Model : "";
            string key = (s.ApiKey != null) ? s.ApiKey : "";
            // Single-line, tab-separated record: enabled \t model \t key. The
            // validated model and key character sets contain no tab, CR or LF, so
            // the three fields are always unambiguous on the way back in.
            string plaintext = enabled + "\t" + model + "\t" + key;

            byte[] plain = Encoding.UTF8.GetBytes(plaintext);
            string temp = null;
            lock (Gate) {
                try {
                    string root = MarkdownStore.DataRoot;
                    Directory.CreateDirectory(root);
                    string final = Path.Combine(root, FileName);
                    temp = Path.Combine(root, TempName);

                    byte[] blob = Dpapi.Protect(plain);
                    if (blob == null || blob.Length == 0)
                        throw new IOException("The API key could not be encrypted for storage.");

                    File.WriteAllBytes(temp, blob);
                    ReplaceFile(temp, final);
                    temp = null; // consumed by the replace/move; nothing left to clean up
                } finally {
                    Array.Clear(plain, 0, plain.Length);
                    if (temp != null) { try { File.Delete(temp); } catch { } }
                }
            }
        }

        // ---- helpers ---------------------------------------------------------

        static AiSettings Defaults() {
            AiSettings s = new AiSettings();
            s.Enabled = false;
            s.Model = DefaultModel;
            s.ApiKey = "";
            return s;
        }

        // The decrypted plaintext is either the tab record this module writes or,
        // for forward/backward compatibility, a MiniJson object. Detect the latter
        // by a leading '{' (the tab record always starts with 't'/'f').
        static AiSettings ParsePlaintext(string text) {
            if (string.IsNullOrEmpty(text)) return null;
            string head = text.TrimStart();
            if (head.Length > 0 && head[0] == '{') return ParseJson(head);
            return ParseRecord(text);
        }

        static AiSettings ParseRecord(string text) {
            // One line; tolerate a stray trailing newline. The field character sets
            // never contain CR or LF, so this cannot truncate a real value.
            string body = text.TrimEnd('\r', '\n');
            string[] parts = body.Split('\t');
            if (parts.Length < 3) return null;
            AiSettings s = new AiSettings();
            s.Enabled = IsTrue(parts[0]);
            s.Model = string.IsNullOrEmpty(parts[1]) ? DefaultModel : parts[1];
            s.ApiKey = parts[2];
            return s;
        }

        // Defensive reader for the MiniJson-object form. Accepts "enabled" as a JSON
        // boolean or a "true"/"false" string, and the key under "apiKey" or "key".
        // Any malformation leaves the result null (-> the disabled defaults). Uses
        // 'as' + null checks and a plain 'is' type test (no C#7 pattern matching).
        static AiSettings ParseJson(string json) {
            try {
                object root = MiniJson.Parse(json);
                if (root == null) return null;

                AiSettings s = new AiSettings();

                object enabledNode = MiniJson.Get(root, "enabled");
                string enabledStr = MiniJson.Str(enabledNode);
                if (enabledStr != null) s.Enabled = IsTrue(enabledStr);
                else s.Enabled = (enabledNode is bool) && (bool)enabledNode;

                string model = MiniJson.Str(MiniJson.Get(root, "model"));
                s.Model = string.IsNullOrEmpty(model) ? DefaultModel : model;

                string key = MiniJson.Str(MiniJson.Get(root, "apiKey"));
                if (key == null) key = MiniJson.Str(MiniJson.Get(root, "key"));
                s.ApiKey = (key != null) ? key : "";

                return s;
            } catch (Exception) {
                return null;
            }
        }

        static bool IsTrue(string v) {
            if (string.IsNullOrEmpty(v)) return false;
            string t = v.Trim();
            return string.Equals(t, "true", StringComparison.OrdinalIgnoreCase) || t == "1";
        }

        // Atomic replace, identical in spirit to CaptureOverlayStore.ReplaceFile:
        // prefer an in-place File.Replace, and fall back to delete+move when Replace
        // is unavailable (the first write, or a temp on another volume).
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
