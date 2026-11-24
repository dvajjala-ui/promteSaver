// At-rest encryption engine for the daily capture files. When the user turns on
// "encrypt captures at rest", a single random 64-byte data key is generated, split
// into a 32-byte AES encryption key and a 32-byte HMAC key, and the whole 64-byte
// key is wrapped with Windows DPAPI (CurrentUser scope + fixed app entropy) and
// stored at <DataRoot>/vault/datakey.bin. The wrapped key is meaningless on another
// machine or Windows account, and the unwrapped key never touches the disk.
//
// Each day file is encrypted independently with AES-256-CBC and authenticated with
// HMAC-SHA256 in an Encrypt-then-MAC construction: the HMAC is recomputed and
// compared in constant time BEFORE any AES decryption, so a tampered or truncated
// file is rejected without ever exposing a CBC padding oracle. AES-GCM and scrypt
// are not available in the in-box .NET Framework, so this is the correct
// authenticated-encryption shape for a single-exe build; the only primitives used
// are AesManaged, HMACSHA256, RNGCryptoServiceProvider and ProtectedData, all in
// assemblies build.ps1 already references (System.Core, System.Security).
//
// This module is self-contained. It owns the key lifecycle (Enable/Unlock/Disable)
// and the string<->blob transform (EncryptString/DecryptString). MarkdownStore
// routes its day-file reads and writes through a CaptureProtection instance held in
// a separate, integrator-added seam; nothing here touches MarkdownStore, the UI, or
// Program.cs. Protection is OFF unless datakey.bin exists.
//
// Ported in discipline (not in runtime) from apps/local-web/{vault,key-envelope,
// backup}.ts and packages/local-store/archive.ts: a random data key wrapped by an
// OS credential primitive, authenticated encryption with a magic-tagged envelope,
// atomic key-file writes, constant-time MAC comparison, and zeroing of every
// transient key buffer in a finally. The Node GCM/scrypt primitives and JSON
// envelopes are intentionally NOT carried over.
//
// Threading: an unlocked instance is published to readers through MarkdownStore's
// volatile Protection seam, so its key fields are safely visible after construction.
// EncryptString/DecryptString only read the key fields and build fresh AesManaged /
// HMACSHA256 objects per call, so concurrent capture-thread encrypts and UI-thread
// decrypts are safe. The toggle quiesces capture before Enable/Disable, so Disable's
// key-zeroing never races a live Encrypt/Decrypt.
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TypingRecorder {

    /// <summary>
    /// Raised when capture protection cannot complete an operation: the key file is
    /// present but cannot be unwrapped for this Windows user (a "locked out" state
    /// the caller must surface without ever deleting the encrypted captures), a
    /// ciphertext fails authentication or is malformed, or the key file cannot be
    /// created or removed. Distinct from "protection is simply off" (Unlock returns
    /// null), so a caller never mistakes a locked-out vault for an unencrypted one.
    /// </summary>
    internal class CaptureProtectionException : Exception {
        internal CaptureProtectionException(string message) : base(message) { }
        internal CaptureProtectionException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Owns the DPAPI-wrapped data key and performs AES-256-CBC + HMAC-SHA256
    /// (Encrypt-then-MAC) of a day file's Markdown text to and from its on-disk
    /// bytes. Open or create an instance with the static factories; an instance
    /// holds the unwrapped key in memory for the life of the unlocked session and
    /// drops it on Disable.
    /// </summary>
    internal sealed class CaptureProtection {

        // -- on-disk envelope layout -------------------------------------------

        // Envelope: Magic(6) | Version(1) | IV(16) | HMAC(32) | ciphertext(...).
        // The HMAC authenticates Magic|Version|IV|ciphertext (everything except the
        // HMAC field itself). Offsets are fixed so a reader validates and slices
        // without parsing.
        static readonly byte[] Magic = new byte[] {
            (byte)'T', (byte)'R', (byte)'E', (byte)'N', (byte)'C', (byte)'1'
        };
        const byte Version = 1;
        const int IvLen = 16;
        const int MacLen = 32;
        const int VerOffset = 6;      // after Magic
        const int IvOffset = 7;       // after Magic + Version
        const int MacOffset = 23;     // after Magic + Version + IV
        const int HeaderLen = 55;     // Magic + Version + IV + MAC; ciphertext follows

        const int DataKeyLen = 64;    // 32 AES + 32 HMAC, unwrapped
        const int SubKeyLen = 32;

        // Fixed, app- and purpose-specific DPAPI entropy for the wrapped data key.
        // Deliberately distinct from Dpapi.cs's AI-provider-key entropy so the two
        // protected secrets are not interchangeable. Versioned: changing it makes
        // every previously wrapped key unreadable, so it must not be edited casually.
        static readonly byte[] KeyEntropy =
            Encoding.UTF8.GetBytes("TypingRecorder:vault:v1");

        // No-BOM UTF-8, matching MarkdownStore's writer so a day file round-trips
        // exactly. Lenient on decode; by then the HMAC has proven authenticity.
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        // -- in-memory key material (dropped on Disable) -----------------------

        byte[] encKey;   // AES-256 key, 32 bytes
        byte[] macKey;   // HMAC-SHA256 key, 32 bytes

        CaptureProtection(byte[] encKey, byte[] macKey) {
            this.encKey = encKey;
            this.macKey = macKey;
        }

        // -- key-store locations -----------------------------------------------

        static string VaultDir {
            get { return Path.Combine(MarkdownStore.DataRoot, "vault"); }
        }

        static string KeyPath {
            get { return Path.Combine(VaultDir, "datakey.bin"); }
        }

        /// <summary>True when a wrapped data key exists on disk, i.e. the user has
        /// turned capture protection on. Does not attempt to unwrap it.</summary>
        internal static bool KeyExists() {
            try {
                return File.Exists(KeyPath);
            } catch {
                return false;
            }
        }

        /// <summary>
        /// Opens the existing vault. Returns null when protection is off (no key
        /// file). Throws <see cref="CaptureProtectionException"/> when the key file
        /// is present but cannot be unwrapped for this Windows user (wrong account,
        /// corrupt profile, damaged file) so the caller can show a clear locked-out
        /// state and MUST NOT delete the encrypted captures.
        /// </summary>
        internal static CaptureProtection Unlock() {
            string path = KeyPath;
            if (!File.Exists(path)) return null;      // protection is off

            byte[] wrapped = null;
            byte[] raw = null;
            byte[] ek = null;
            byte[] mk = null;
            try {
                try {
                    wrapped = File.ReadAllBytes(path);
                } catch (Exception e) {
                    throw new CaptureProtectionException("The capture vault key could not be read.", e);
                }
                try {
                    raw = ProtectedData.Unprotect(wrapped, KeyEntropy, DataProtectionScope.CurrentUser);
                } catch (Exception e) {
                    // Present but unwrappable: a different Windows user/machine or a
                    // corrupt profile. Surface a locked-out state; never return null
                    // (that would look like "off" and risk the caller discarding .enc).
                    throw new CaptureProtectionException(
                        "The capture vault is locked: its key belongs to a different Windows account or is damaged.", e);
                }
                if (raw == null || raw.Length != DataKeyLen) {
                    throw new CaptureProtectionException("The capture vault key is corrupt.");
                }
                ek = new byte[SubKeyLen];
                mk = new byte[SubKeyLen];
                Array.Copy(raw, 0, ek, 0, SubKeyLen);
                Array.Copy(raw, SubKeyLen, mk, 0, SubKeyLen);
                CaptureProtection result = new CaptureProtection(ek, mk);
                ek = null;   // ownership transferred to the instance; keep in finally
                mk = null;
                return result;
            } finally {
                if (wrapped != null) Array.Clear(wrapped, 0, wrapped.Length);
                if (raw != null) Array.Clear(raw, 0, raw.Length);
                if (ek != null) Array.Clear(ek, 0, ek.Length);
                if (mk != null) Array.Clear(mk, 0, mk.Length);
            }
        }

        /// <summary>
        /// Turns protection on: generates a fresh random 64-byte data key, wraps it
        /// with DPAPI and writes it atomically, then returns an unlocked instance.
        /// Refuses (throws) when a key already exists, so an accidental second call
        /// can never orphan already-encrypted captures by replacing their key. The
        /// caller enables protection only from the OFF state (no key present); to
        /// reopen an existing vault it calls <see cref="Unlock"/> instead.
        /// </summary>
        internal static CaptureProtection Enable() {
            if (KeyExists()) {
                throw new CaptureProtectionException("Capture protection is already enabled.");
            }
            byte[] raw = null;
            byte[] wrapped = null;
            byte[] ek = null;
            byte[] mk = null;
            try {
                raw = new byte[DataKeyLen];
                using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) {
                    rng.GetBytes(raw);
                }
                try {
                    wrapped = ProtectedData.Protect(raw, KeyEntropy, DataProtectionScope.CurrentUser);
                } catch (Exception e) {
                    throw new CaptureProtectionException("The capture vault key could not be protected.", e);
                }
                try {
                    WriteAtomic(KeyPath, wrapped);
                } catch (Exception e) {
                    throw new CaptureProtectionException("The capture vault key could not be saved.", e);
                }
                ek = new byte[SubKeyLen];
                mk = new byte[SubKeyLen];
                Array.Copy(raw, 0, ek, 0, SubKeyLen);
                Array.Copy(raw, SubKeyLen, mk, 0, SubKeyLen);
                CaptureProtection result = new CaptureProtection(ek, mk);
                ek = null;
                mk = null;
                return result;
            } finally {
                if (raw != null) Array.Clear(raw, 0, raw.Length);
                if (wrapped != null) Array.Clear(wrapped, 0, wrapped.Length);
                if (ek != null) Array.Clear(ek, 0, ek.Length);
                if (mk != null) Array.Clear(mk, 0, mk.Length);
            }
        }

        /// <summary>
        /// Turns protection off: drops the in-memory key and deletes the wrapped key
        /// file. The caller MUST have already rewritten every day file back to
        /// plaintext before calling this; afterwards this instance is dead and
        /// EncryptString/DecryptString throw. Throws if the key file cannot be
        /// removed, so a half-off state (plaintext files but a lingering key) is
        /// visible to the caller rather than silent.
        /// </summary>
        internal void Disable() {
            byte[] ek = encKey;
            byte[] mk = macKey;
            encKey = null;
            macKey = null;
            if (ek != null) Array.Clear(ek, 0, ek.Length);
            if (mk != null) Array.Clear(mk, 0, mk.Length);
            try {
                string path = KeyPath;
                if (File.Exists(path)) File.Delete(path);
            } catch (Exception e) {
                throw new CaptureProtectionException("The capture vault key could not be removed.", e);
            }
        }

        // -- string <-> blob transform -----------------------------------------

        /// <summary>
        /// Encrypts a day file's text into a self-describing authenticated blob
        /// (Magic|Version|IV|HMAC|ciphertext). A null string is treated as empty.
        /// Throws <see cref="CaptureProtectionException"/> if the instance has been
        /// disabled.
        /// </summary>
        internal byte[] EncryptString(string text) {
            byte[] ek = encKey;
            byte[] mk = macKey;
            if (ek == null || mk == null) {
                throw new CaptureProtectionException("Capture protection is not unlocked.");
            }
            if (text == null) text = "";

            byte[] plain = null;
            try {
                plain = Utf8.GetBytes(text);
                byte[] iv = new byte[IvLen];
                using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) {
                    rng.GetBytes(iv);
                }
                byte[] cipher;
                using (AesManaged aes = new AesManaged()) {
                    aes.KeySize = 256;
                    aes.BlockSize = 128;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = ek;
                    aes.IV = iv;
                    using (ICryptoTransform enc = aes.CreateEncryptor()) {
                        cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                    }
                }
                byte[] blob = new byte[HeaderLen + cipher.Length];
                Array.Copy(Magic, 0, blob, 0, Magic.Length);
                blob[VerOffset] = Version;
                Array.Copy(iv, 0, blob, IvOffset, IvLen);
                Array.Copy(cipher, 0, blob, HeaderLen, cipher.Length);
                // HMAC over Magic|Version|IV (blob[0..MacOffset)) then the ciphertext
                // tail. The MAC field itself (blob[MacOffset..HeaderLen)) is excluded.
                byte[] mac = ComputeMac(mk, blob, 0, MacOffset, blob, HeaderLen, cipher.Length);
                Array.Copy(mac, 0, blob, MacOffset, MacLen);
                return blob;
            } finally {
                // Only the plaintext is secret; IV, ciphertext and MAC are public
                // once inside the authenticated blob.
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        /// <summary>
        /// Verifies and decrypts a blob produced by <see cref="EncryptString"/>. The
        /// HMAC is recomputed and compared in constant time BEFORE any AES
        /// decryption; a malformed, truncated or tampered blob throws
        /// <see cref="CaptureProtectionException"/> and never reaches the cipher.
        /// </summary>
        internal string DecryptString(byte[] blob) {
            byte[] ek = encKey;
            byte[] mk = macKey;
            if (ek == null || mk == null) {
                throw new CaptureProtectionException("Capture protection is not unlocked.");
            }
            if (blob == null || blob.Length < HeaderLen || !StartsWithMagic(blob) || blob[VerOffset] != Version) {
                throw new CaptureProtectionException("The encrypted capture file is not in a recognized format.");
            }

            int cipherLen = blob.Length - HeaderLen;
            byte[] plain = null;
            try {
                byte[] expected = ComputeMac(mk, blob, 0, MacOffset, blob, HeaderLen, cipherLen);
                byte[] actual = new byte[MacLen];
                Array.Copy(blob, MacOffset, actual, 0, MacLen);
                if (!FixedTimeEquals(expected, actual)) {
                    throw new CaptureProtectionException("The encrypted capture file failed its integrity check.");
                }
                byte[] iv = new byte[IvLen];
                Array.Copy(blob, IvOffset, iv, 0, IvLen);
                using (AesManaged aes = new AesManaged()) {
                    aes.KeySize = 256;
                    aes.BlockSize = 128;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = ek;
                    aes.IV = iv;
                    using (ICryptoTransform dec = aes.CreateDecryptor()) {
                        try {
                            plain = dec.TransformFinalBlock(blob, HeaderLen, cipherLen);
                        } catch (CryptographicException e) {
                            // Already authenticated above, so a padding/format fault
                            // here is not expected; convert it to the typed error
                            // rather than leaking a raw CryptographicException.
                            throw new CaptureProtectionException("The encrypted capture file could not be decrypted.", e);
                        }
                    }
                }
                return Utf8.GetString(plain);
            } finally {
                if (plain != null) Array.Clear(plain, 0, plain.Length);
            }
        }

        /// <summary>
        /// Cheap magic-bytes probe: true when the given head (the first bytes of a
        /// file) begins with this format's magic. Lets a reader decide whether bytes
        /// should be routed through <see cref="DecryptString"/> without unwrapping a
        /// key. The head must hold at least the 6 magic bytes.
        /// </summary>
        internal static bool LooksEncrypted(byte[] head) {
            return StartsWithMagic(head);
        }

        // -- helpers -----------------------------------------------------------

        static bool StartsWithMagic(byte[] data) {
            if (data == null || data.Length < Magic.Length) return false;
            for (int i = 0; i < Magic.Length; i++) {
                if (data[i] != Magic[i]) return false;
            }
            return true;
        }

        // HMAC-SHA256 over (prefix[prefixOffset..+prefixCount)) followed by
        // (tail[tailOffset..+tailCount)), computed incrementally so a large day file
        // is never copied into one contiguous MAC buffer. A null output buffer in
        // TransformBlock hashes without copying; .Hash returns a fresh array that is
        // independent of the algorithm's disposal.
        static byte[] ComputeMac(byte[] key, byte[] prefix, int prefixOffset, int prefixCount,
                                 byte[] tail, int tailOffset, int tailCount) {
            using (HMACSHA256 h = new HMACSHA256(key)) {
                h.TransformBlock(prefix, prefixOffset, prefixCount, null, 0);
                h.TransformFinalBlock(tail, tailOffset, tailCount);
                byte[] mac = h.Hash;
                return mac;
            }
        }

        // Equality for two equal-length MACs that inspects every byte and never
        // short-circuits, so verification does not leak where a forged tag first
        // differs. Both inputs here are a fixed 32 bytes.
        static bool FixedTimeEquals(byte[] a, byte[] b) {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }

        // Atomic key-file write: same-directory temp, then replace/move, so the live
        // key file is never left truncated. Mirrors ExclusionStore.ReplaceFile.
        static void WriteAtomic(string finalPath, byte[] data) {
            string dir = Path.GetDirectoryName(finalPath);
            Directory.CreateDirectory(dir);
            string temp = finalPath + ".tmp";
            bool committed = false;
            try {
                File.WriteAllBytes(temp, data);
                ReplaceFile(temp, finalPath);
                committed = true;
            } finally {
                if (!committed) {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
            }
        }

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
