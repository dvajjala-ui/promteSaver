// Global low-level keyboard hook that reconstructs typed text per foreground window.
// Compatible with .NET Framework 4.7.2 / C# 5 (csc.exe from Framework v4.0.30319).
// Requires no elevated permissions or UIAccess - WH_KEYBOARD_LL runs at normal user level.
// ToUnicodeEx is used for layout-correct character reconstruction (non-QWERTY safe).
// Emits text chunks on Enter/Return or after a configurable idle period.
// Ctrl+C / Ctrl+X / Ctrl+V are reported as clipboard gaps so the host can record
// the actual clipboard text (copy / cut / paste) as the user asked.
// All methods run on the UI/message-pump thread; no cross-thread mutation of buffers.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace TypingRecorder {

    /// <summary>One reconstructed block of typed text from a single app window.</summary>
    internal sealed class KeystrokeChunk {
        internal readonly string Source;       // e.g. "notepad.exe"
        internal readonly string Text;         // reconstructed printable text
        internal readonly bool IsEnterFlush;   // true = emitted because Enter was pressed
        internal KeystrokeChunk(string source, string text, bool isEnterFlush) {
            Source = source; Text = text; IsEnterFlush = isEnterFlush;
        }
    }

    /// <summary>
    /// System-wide keystroke capture using WH_KEYBOARD_LL.
    /// Reconstructs printable text per foreground process and emits chunks.
    /// All methods must be called on the UI thread that owns the message pump.
    /// </summary>
    internal sealed class GlobalKeyboardCapture : IDisposable {

        // -- Win32 imports ----------------------------------------------------
        const int WH_KEYBOARD_LL = 13;
        const int WM_KEYDOWN     = 0x0100;
        const int WM_SYSKEYDOWN  = 0x0104;

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT {
            public uint   vkCode;
            public uint   scanCode;
            public uint   flags;
            public uint   time;
            public IntPtr dwExtraInfo;
        }

        delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        static extern int ToUnicodeEx(uint wVirtKey, uint wScanCode, byte[] lpKeyState, StringBuilder pwszBuff, int cchBuff, uint wFlags, IntPtr dwhkl);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetKeyboardState(byte[] lpKeyState);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        static extern IntPtr GetModuleHandle(string lpModuleName);

        // Virtual-key codes we care about
        const int VK_BACK      = 0x08;
        const int VK_RETURN    = 0x0D;
        const int VK_ESCAPE    = 0x1B;
        const int VK_DELETE    = 0x2E;
        const int VK_LCONTROL  = 0xA2;
        const int VK_RCONTROL  = 0xA3;
        const int VK_MENU      = 0x12; // Alt (either side)
        const int VK_PROCESSKEY= 0xE5; // key currently being processed by an IME
        const int VK_C         = 0x43; // Ctrl+C (copy)
        const int VK_V         = 0x56; // Ctrl+V (paste)
        const int VK_X         = 0x58; // Ctrl+X (cut)
        // Text inserted with SendInput(KEYEVENTF_UNICODE) - the Windows emoji / voice-typing
        // panels, auto-complete that commits via injection, some RDP paths - arrives as a
        // single VK_PACKET whose UTF-16 code unit is carried in scanCode (not vkCode). The
        // owner's request is to capture the resulting text "any how", so we decode it.
        const int VK_PACKET    = 0xE7;

        // KBDLLHOOKSTRUCT.flags: the event was synthesised rather than physically typed.
        // We still record it (the product captures resulting text, not only hardware keys),
        // but we COUNT it so an injected run is visible in diagnostics and never mistaken
        // for hardware input. (0x02 = injected from a lower integrity level.)
        const uint LLKHF_INJECTED          = 0x10;
        const uint LLKHF_LOWER_IL_INJECTED = 0x02;

        // -- Blocked processes -------------------------------------------------
        // Browsers are intentionally NOT blocked - capturing typing in browsers
        // is a core product requirement. Only OS auth, credential, and password
        // manager processes stay blocked so secrets are never recorded.
        static readonly HashSet<string> BlockedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "credentialuibroker", "credentialui", "logonui", "consent", "lsass", "securityhealthsystray",
            "applicationframehost", "svchost", "systemsettings", "textinputhost", "lockapp",
            "1password", "bitwarden", "keepass", "keepassxc", "lastpass", "dashlane",
            "nordpass", "protonpass", "enpass", "roboform"
        };

        // -- Tunables ----------------------------------------------------------
        const int MaxBufferChars    = 50000;
        const int IdleFlushMs       = 1500;    // flush buffer after idle in same app
        const int MaxTrackedWindows = 32;      // bound the per-window buffer map

        readonly LowLevelKeyboardProc hookProcDelegate; // keep alive to avoid GC
        readonly Action<KeystrokeChunk> onChunk;
        readonly Action<string> onGap;          // called with a gap code string
        readonly Timer idleTimer;
        readonly string ownProcessName;

        // ToUnicodeEx wFlags bit 2: reconstruct the character WITHOUT changing the
        // kernel keyboard state, so our hook never consumes the dead-key / AltGr
        // composition the foreground app is about to use (Windows 10 1607+).
        const uint TU_NOCHANGE = 0x4;

        IntPtr hook = IntPtr.Zero;
        bool enabled;
        bool disposed;

        // Set by the out-of-process UIA field worker (via the host) when focus is on a
        // password / protected field. While true, keystrokes are neither buffered nor
        // recorded, and anything buffered just before we learned is discarded. This is
        // the keystroke-path counterpart to the field worker refusing to read the value.
        volatile bool secureField;
        // Content-free diagnostic: keys dropped because secureField was on. Surfaced in
        // the Diagnostics tab so a stuck "protected field" pause is visible, not silent.
        int secureSuppressedKeys;
        // Content-free diagnostic: total key-down events the hook received this session.
        // If this climbs while you type in an app but no entry is saved, the hook is alive
        // and the drop is downstream; if it stays 0 while typing, the hook is not receiving
        // events at all (desktop / elevation / security-product interference). A COUNT only.
        int keysSeen;
        // Content-free diagnostic: chunks handed to the host (onChunk) this session.
        int chunksFlushed;
        // Content-free diagnostic: key-down events this session whose flags marked them
        // injected (SendInput / automation / dictation) rather than physically typed. A
        // COUNT only; it never says what was injected, only how much was.
        int injectedKeys;

        sealed class WindowBuffer {
            internal string Source;
            internal readonly StringBuilder Buffer = new StringBuilder();
            internal WindowBuffer(string source) { Source = source; }
        }
        readonly Dictionary<IntPtr, WindowBuffer> windowBuffers = new Dictionary<IntPtr, WindowBuffer>();
        readonly LinkedList<IntPtr> lruOrder = new LinkedList<IntPtr>();
        readonly Dictionary<IntPtr, LinkedListNode<IntPtr>> lruNodes = new Dictionary<IntPtr, LinkedListNode<IntPtr>>();

        IntPtr lastWindow = IntPtr.Zero;
        string lastSource = null;

        readonly byte[] keyboardState = new byte[256];
        readonly StringBuilder unicodeBuffer = new StringBuilder(4);

        internal GlobalKeyboardCapture(Action<KeystrokeChunk> onChunk, Action<string> onGap) {
            if (onChunk == null) throw new ArgumentNullException("onChunk");
            this.onChunk = onChunk;
            this.onGap   = onGap;
            hookProcDelegate = HookCallback;
            idleTimer = new Timer();
            idleTimer.Interval = IdleFlushMs;
            idleTimer.Tick += OnIdleFlush;
            using (var p = Process.GetCurrentProcess()) ownProcessName = p.ProcessName;
        }

        internal bool Enabled { get { return enabled; } }
        internal string CurrentSource { get { return enabled ? lastSource : null; } }
        internal bool IsSecureField { get { return secureField; } }
        /// <summary>Keys dropped during this session because a protected field was
        /// (or was still reported as) focused. A count only; never what was typed.</summary>
        internal int SecureSuppressedKeys { get { return secureSuppressedKeys; } }
        /// <summary>Total key-down events the hook has received this session. Proves the
        /// hook is installed and delivering; a count only, never what was typed.</summary>
        internal int KeysSeen { get { return keysSeen; } }
        /// <summary>Chunks handed to the host this session (printable text flushed on
        /// idle/Enter). Count only, never the text.</summary>
        internal int ChunksFlushed { get { return chunksFlushed; } }
        /// <summary>Key-down events this session the OS flagged as injected (synthesised,
        /// not physically typed). Count only, never the text.</summary>
        internal int InjectedKeys { get { return injectedKeys; } }

        /// <summary>True when the hook flags mark an event as injected (SendInput /
        /// keybd_event / automation) rather than physically typed. Pure flag test, so it
        /// is unit-testable without a live hook.</summary>
        internal static bool IsInjected(uint flags) {
            return (flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;
        }

        /// <summary>Decode a VK_PACKET event's UTF-16 code unit (carried in scanCode) into
        /// its character, or null when it is NUL / unusable. Pure, so it is unit-testable
        /// without a live hook. The high word of scanCode is ignored.</summary>
        internal static string DecodePacketChar(uint scanCode) {
            char ch = (char)(scanCode & 0xFFFF);
            return ch == '\0' ? null : ch.ToString();
        }

        /// <summary>
        /// Called on the UI thread when focus enters (on=true) or leaves (on=false) a
        /// password / protected field. Entering one discards any keystrokes buffered in
        /// the brief window before detection, so no secret reaches the writer.
        /// </summary>
        internal void SetSecureField(bool on) {
            if (on && !secureField) DiscardAllBuffers();
            secureField = on;
        }

        internal void Start() {
            if (disposed) throw new ObjectDisposedException("GlobalKeyboardCapture");
            if (enabled) return;
            var module = GetModuleHandle(null);
            hook = SetWindowsHookEx(WH_KEYBOARD_LL, hookProcDelegate, module, 0);
            if (hook == IntPtr.Zero) {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException("Could not install the global keyboard hook (Win32 error " + err + "). This is normal on a locked desktop.");
            }
            secureSuppressedKeys = 0;
            keysSeen = 0;
            chunksFlushed = 0;
            injectedKeys = 0;
            enabled = true;
        }

        internal void Stop() {
            if (!enabled) return;
            enabled = false;
            idleTimer.Stop();
            var old = hook; hook = IntPtr.Zero;
            if (old != IntPtr.Zero) UnhookWindowsHookEx(old);
            FlushAll();
            windowBuffers.Clear();
            lruOrder.Clear();
            lruNodes.Clear();
            lastWindow = IntPtr.Zero; lastSource = null;
            secureField = false;
        }

        // -- Hook callback (runs on UI/message-pump thread) -------------------
        IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam) {
            if (enabled && nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN)) {
                try { ProcessKey(lParam); } catch { /* a hook must never throw */ }
            }
            return CallNextHookEx(hook, nCode, wParam, lParam);
        }

        void ProcessKey(IntPtr lParam) {
            var kbd = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
            uint vk = kbd.vkCode;
            keysSeen++; // content-free proof the hook is delivering key-down events
            if (IsInjected(kbd.flags)) injectedKeys++; // content-free: how much was synthesised

            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero) return;

            string source;
            if (window == lastWindow) {
                source = lastSource;
            } else {
                // Reuse an already-tracked window's resolved source instead of re-querying
                // the process name on every switch-back (FlushWindow keeps the entry, only
                // clearing its buffer). Only a genuinely new window pays the lookup; a
                // window's handle keeps the same process for its lifetime.
                WindowBuffer known;
                if (windowBuffers.TryGetValue(window, out known)) {
                    source = known.Source;
                } else {
                    source = GetProcessName(window);
                }
                lastWindow = window;
                lastSource = source;
            }

            if (source == null || IsBlocked(source)) {
                FlushWindow(window, false);
                return;
            }

            // A password / protected field is focused (per the UIA field worker): never
            // buffer or record anything typed into it. Drop any buffer for this window too.
            if (secureField) {
                secureSuppressedKeys++;
                DiscardWindowBuffer(window);
                idleTimer.Stop();
                return;
            }

            if (!windowBuffers.ContainsKey(window)) {
                if (windowBuffers.Count >= MaxTrackedWindows) PruneOldestBuffer();
                windowBuffers[window] = new WindowBuffer(source);
                lruNodes[window] = lruOrder.AddLast(window);
            } else if (lruNodes.ContainsKey(window)) {
                lruOrder.Remove(lruNodes[window]);
                lruNodes[window] = lruOrder.AddLast(window);
            }

            StringBuilder buf = windowBuffers[window].Buffer;

            // -- Injected Unicode (VK_PACKET): emoji / voice-typing panel, some
            //    auto-complete, RDP. The character is a UTF-16 unit in scanCode, not a
            //    key to reconstruct. We reach here only after the protected-field and
            //    blocked-process gates above, so injected text obeys the same exclusions
            //    as typing. ToUnicodeEx cannot decode VK_PACKET, so decode it directly.
            if (vk == VK_PACKET) {
                string packet = DecodePacketChar(kbd.scanCode);
                if (!string.IsNullOrEmpty(packet)) {
                    if (buf.Length >= MaxBufferChars) {
                        FlushWindow(window, false);
                        if (!windowBuffers.ContainsKey(window)) {
                            windowBuffers[window] = new WindowBuffer(source);
                            lruNodes[window] = lruOrder.AddLast(window);
                        }
                        buf = windowBuffers[window].Buffer;
                    }
                    buf.Append(packet);
                    idleTimer.Stop(); idleTimer.Start();
                }
                return;
            }

            // -- IME composition: this key is being consumed by an input method, so
            //    the final (often CJK) text is produced elsewhere, not by this raw
            //    key. Reconstructing it would record wrong (e.g. romaji) text. The
            //    composed result is best captured by the field-value path (Phase 2).
            if (vk == VK_PROCESSKEY) {
                FlushWindow(window, false);
                if (onGap != null) onGap("IME_COMPOSING");
                idleTimer.Stop(); idleTimer.Start();
                return;
            }

            // -- Ctrl-held shortcuts, but NOT AltGr (Ctrl+Alt), which produces real
            //    text such as EUR or @ on many European layouts. When Alt is also
            //    held we fall through so ToUnicodeEx reconstructs the AltGr char. --
            bool altHeld = IsAltHeld();
            if (IsCtrlHeld() && !altHeld) {
                if (vk == VK_V) {
                    FlushWindow(window, false);
                    if (onGap != null) onGap("PASTE_EVENT");
                } else if (vk == VK_X) {
                    FlushWindow(window, false);
                    if (onGap != null) onGap("CUT_EVENT");
                } else if (vk == VK_C) {
                    if (onGap != null) onGap("COPY_EVENT");
                }
                idleTimer.Stop(); idleTimer.Start();
                return;
            }

            if (vk == VK_BACK) {
                if (buf.Length > 0) buf.Remove(buf.Length - 1, 1);
                idleTimer.Stop(); idleTimer.Start();
                return;
            }

            if (vk == VK_DELETE) {
                idleTimer.Stop(); idleTimer.Start();
                return;
            }

            if (vk == VK_RETURN) {
                buf.Append('\n');
                FlushWindow(window, true);
                idleTimer.Stop();
                return;
            }

            if (vk == VK_ESCAPE) {
                FlushWindow(window, false);
                return;
            }

            string text = VkToText(vk, kbd.scanCode);
            if (string.IsNullOrEmpty(text)) return; // non-printable, dead key, or no mapping

            if (buf.Length >= MaxBufferChars) {
                FlushWindow(window, false);
                if (!windowBuffers.ContainsKey(window)) {
                    windowBuffers[window] = new WindowBuffer(source);
                    lruNodes[window] = lruOrder.AddLast(window);
                }
                buf = windowBuffers[window].Buffer;
            }

            buf.Append(text);
            idleTimer.Stop(); idleTimer.Start();
        }

        // -- Helpers -----------------------------------------------------------
        bool IsCtrlHeld() {
            return (GetKeyState(VK_LCONTROL) & 0x8000) != 0 ||
                   (GetKeyState(VK_RCONTROL) & 0x8000) != 0;
        }

        bool IsAltHeld() {
            return (GetKeyState(VK_MENU) & 0x8000) != 0;
        }

        string VkToText(uint vk, uint scanCode) {
            uint threadId = 0;
            try {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out threadId);
            } catch { }
            IntPtr hkl = GetKeyboardLayout(threadId);
            if (!GetKeyboardState(keyboardState)) return null;
            unicodeBuffer.Length = 0;
            int result = ToUnicodeEx(vk, scanCode, keyboardState, unicodeBuffer, unicodeBuffer.Capacity, TU_NOCHANGE, hkl);
            // result >= 1: one or more real characters (includes dead-key composition
            // like ^ + e = e-circumflex, and ligatures). result == -1: a dead key
            // held for the next keystroke. result == 0: no mapping. Append only
            // genuinely produced characters, all of them.
            if (result >= 1 && unicodeBuffer.Length > 0) return unicodeBuffer.ToString();
            return null;
        }

        string GetProcessName(IntPtr window) {
            if (window == IntPtr.Zero) return null;
            uint pid; GetWindowThreadProcessId(window, out pid);
            if (pid == 0) return null;
            // Shared cheap resolver (fast per-PID query, managed fallback). This used to
            // snapshot every process on the hook thread on each window switch.
            string name = ProcessNames.Resolve(pid);
            if (string.IsNullOrEmpty(name)) return null;
            if (string.Equals(name, ownProcessName, StringComparison.OrdinalIgnoreCase)) return null;
            return name;
        }

        bool IsBlocked(string processName) {
            return BlockedProcesses.Contains(processName);
        }

        /// <summary>
        /// True if a process (with or without a .exe suffix) is on the always-excluded
        /// list. Used by the UI's coverage view to explain why an app is skipped.
        /// </summary>
        internal static bool IsBlockedProcess(string processName) {
            if (string.IsNullOrEmpty(processName)) return true;
            string name = processName;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            return BlockedProcesses.Contains(name);
        }

        void FlushWindow(IntPtr window, bool isEnter) {
            WindowBuffer entry;
            if (!windowBuffers.TryGetValue(window, out entry)) return;
            string src = entry.Source;
            string text = entry.Buffer.ToString();
            entry.Buffer.Length = 0;
            if (string.IsNullOrWhiteSpace(text)) return;
            string sourceName = src.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? src : src + ".exe";
            chunksFlushed++;
            onChunk(new KeystrokeChunk(sourceName, text, isEnter));
        }

        void FlushAll() {
            var keys = new IntPtr[windowBuffers.Count];
            windowBuffers.Keys.CopyTo(keys, 0);
            foreach (var win in keys) FlushWindow(win, false);
        }

        // Clear a buffer WITHOUT emitting it (used when a secure field is focused).
        void DiscardWindowBuffer(IntPtr window) {
            WindowBuffer entry;
            if (windowBuffers.TryGetValue(window, out entry)) entry.Buffer.Length = 0;
        }

        void DiscardAllBuffers() {
            foreach (WindowBuffer entry in windowBuffers.Values) entry.Buffer.Length = 0;
        }

        void OnIdleFlush(object sender, EventArgs e) {
            idleTimer.Stop();
            if (!enabled) return;
            FlushAll();
        }

        void PruneOldestBuffer() {
            if (lruOrder.Count == 0) return;
            IntPtr oldest = lruOrder.First.Value;
            lruOrder.RemoveFirst();
            lruNodes.Remove(oldest);
            WindowBuffer entry;
            if (windowBuffers.TryGetValue(oldest, out entry)) {
                string text = entry.Buffer.ToString();
                if (!string.IsNullOrWhiteSpace(text)) {
                    string src = entry.Source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? entry.Source : entry.Source + ".exe";
                    onChunk(new KeystrokeChunk(src, text, false));
                }
                windowBuffers.Remove(oldest);
            }
        }

        public void Dispose() {
            if (disposed) return;
            disposed = true;
            Stop();
            idleTimer.Dispose();
        }
    }
}
