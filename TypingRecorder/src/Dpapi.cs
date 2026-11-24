// Data Protection API (DPAPI) wrapper used to encrypt the optional cloud-AI
// provider API key at rest, tied to the current Windows user account.
//
// Phase 6 stores a Groq provider key in ai-settings.dat (kept in the DataRoot
// root, deliberately outside captures/ so OpenDataFolder and any future
// captures-folder export never include it). The key value is wrapped here with
// CurrentUser-scope DPAPI plus a fixed application entropy, so a copied
// ai-settings.dat is meaningless on another machine or Windows account. That is a
// concrete, second-net defense for the "no provider key in portable backups"
// guardrail - the file must still be excluded from any export; DPAPI does not
// replace that exclusion.
//
// Implementation note: the original P6 spec described hand-rolled crypt32.dll
// P/Invoke (CryptProtectData / CryptUnprotectData over a DATA_BLOB, with a
// LocalFree in a finally) to avoid a new assembly reference. The P6
// adversarial-review correction overrides that and directs the use of the in-box
// System.Security.Cryptography.ProtectedData (DataProtectionScope.CurrentUser +
// entropy) instead: System.Security.dll is already referenced by build.ps1 for
// Phase 5/6, the very same primitive is already used for the desktop vault
// credential, and ProtectedData removes the DATA_BLOB marshaling and LocalFree
// memory-safety hazard the spec itself flagged. The public surface below is
// identical to the spec either way.
//
// Every method is exception-safe: on any failure (null input, non-base64 text,
// corrupt or foreign blob, crypto error) it returns null rather than throwing, so
// a damaged or copied ai-settings.dat degrades to "AI disabled, re-enter key"
// instead of crashing the recorder.
using System;
using System.Security.Cryptography;
using System.Text;

namespace TypingRecorder {

    /// <summary>
    /// CurrentUser-scoped DPAPI wrapper for the provider API key at rest. Protects
    /// and unprotects raw bytes, with convenience string wrappers that carry the
    /// blob as base64. Every method returns null on failure instead of throwing.
    /// </summary>
    internal static class Dpapi {

        // Fixed, app-specific secondary entropy mixed into every protect/unprotect.
        // It is distinct from the desktop vault's entropy so the two protected
        // secrets are not interchangeable, and it scopes the ciphertext to this
        // app's purpose. Changing this string makes every previously protected
        // blob unreadable, so it is versioned and must not be edited casually.
        static readonly byte[] Entropy =
            Encoding.UTF8.GetBytes("TypingRecorder AI provider key v1");

        /// <summary>
        /// Encrypts bytes for the current Windows user (CurrentUser scope, fixed
        /// app entropy). Returns null if the input is null or protection fails; the
        /// caller's array is never modified.
        /// </summary>
        internal static byte[] Protect(byte[] plain) {
            if (plain == null) return null;
            try {
                return ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            } catch {
                // CryptographicException, out-of-memory, etc. Never surface to the caller.
                return null;
            }
        }

        /// <summary>
        /// Decrypts a blob produced by <see cref="Protect"/> on this user account.
        /// Returns null if the input is null, was protected for a different
        /// user/machine/entropy, or is corrupt.
        /// </summary>
        internal static byte[] Unprotect(byte[] blob) {
            if (blob == null) return null;
            try {
                return ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
            } catch {
                return null;
            }
        }

        /// <summary>
        /// UTF-8 encodes a string, protects it, and returns the blob as base64.
        /// Returns null on failure. The intermediate plaintext buffer is zeroed
        /// before returning; the returned base64 is ciphertext and safe to persist.
        /// </summary>
        internal static string ProtectString(string s) {
            if (s == null) return null;
            byte[] plain = null;
            try {
                plain = Encoding.UTF8.GetBytes(s);
                byte[] blob = Protect(plain);
                if (blob == null) return null;
                return Convert.ToBase64String(blob);
            } catch {
                return null;
            } finally {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        /// <summary>
        /// Decodes a base64 blob (as produced by <see cref="ProtectString"/>),
        /// unprotects it, and UTF-8 decodes the result. Returns null on failure,
        /// including non-base64 text or a blob from another user/machine. The
        /// intermediate plaintext buffer is zeroed before returning.
        /// </summary>
        internal static string UnprotectString(string b64) {
            if (b64 == null) return null;
            byte[] plain = null;
            try {
                byte[] blob = Convert.FromBase64String(b64);
                plain = Unprotect(blob);
                if (plain == null) return null;
                return Encoding.UTF8.GetString(plain);
            } catch {
                return null;
            } finally {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }
    }
}
