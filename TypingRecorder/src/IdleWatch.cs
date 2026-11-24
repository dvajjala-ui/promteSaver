// IdleWatch - idle-lock trigger. Fires a single callback after N minutes with no
// keyboard or mouse input anywhere on the desktop, so the host can lock the vault
// and blank sensitive on-screen text when the user walks away.
//
// It reads ONLY the system-wide last-input timestamp (user32 GetLastInputInfo) and
// compares it to Environment.TickCount. It polls NO captured text, no clipboard and
// no window contents - it cannot see what the user typed, only *that* the machine
// has been idle. That is the whole point: idle-lock without any content polling.
//
// Threading: a System.Threading.Timer wakes ~every 15s on a thread-pool thread and
// runs the (sub-microsecond) GetLastInputInfo probe there, so the UI thread is never
// touched by the poll itself. When the idle threshold is crossed the onIdle callback
// is marshalled back to the SynchronizationContext captured when the watch was
// created/started - the WinForms UI context in this app - so the host's lock handler
// runs on the UI thread. If no context was captured (constructed off the UI thread)
// the callback runs on the timer thread and the host is responsible for marshalling.
//
// Fire-once: crossing the threshold raises onIdle exactly once and disarms the watch;
// it will not fire again until Rearm(), which the host calls after the user unlocks.
//
// .NET Framework 4.7.2 / C# 5 only (csc.exe from Framework64\v4.0.30319): no string
// interpolation, expression-bodied members, auto-property initializers, tuples or
// pattern matching. The ternary ?: / null-coalescing ?? are C# 2/4 and permitted.
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TypingRecorder {

    /// <summary>
    /// Fires a callback once after a configurable period with no user input, using the
    /// system last-input time. Powers idle-lock and reads no captured content. Start and
    /// Stop toggle the watch; SetThreshold reconfigures live (0 disables); Rearm re-enables
    /// firing after the host has handled a previous idle event (for example after unlock).
    /// </summary>
    internal sealed class IdleWatch : IDisposable {

        // System-wide last input time, in milliseconds. dwTime is GetTickCount-based -
        // the same clock as Environment.TickCount - so the two can be subtracted directly.
        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        const int  TickIntervalMs = 15000;   // ~15s poll cadence (per spec)
        const long MsPerMinute    = 60000L;

        readonly object sync = new object();
        readonly Action onIdle;
        readonly SendOrPostCallback postCallback;   // reused; no per-fire delegate alloc

        System.Threading.Timer timer;        // null after Dispose
        SynchronizationContext uiContext;    // where onIdle is delivered (UI thread in-app)
        int  thresholdMinutes;               // <= 0 disables firing
        bool armed;                          // may fire; cleared on fire, set by Start/Rearm
        bool started;                        // between Start() and Stop()
        bool disposed;

        internal IdleWatch(int minutes, Action onIdle) {
            if (onIdle == null) throw new ArgumentNullException("onIdle");
            this.onIdle = onIdle;
            this.thresholdMinutes = minutes;
            this.armed = false;
            this.started = false;
            this.disposed = false;
            // Captured here when constructed on the UI thread; re-checked in Start() in
            // case construction happened before a WinForms context was installed.
            this.uiContext = SynchronizationContext.Current;
            this.postCallback = new SendOrPostCallback(DeliverIdle);
            // Created stopped; Start() begins the cadence.
            this.timer = new System.Threading.Timer(new TimerCallback(OnTick), null,
                                                    Timeout.Infinite, Timeout.Infinite);
        }

        /// <summary>Begin watching: arm the watch and start the ~15s poll. Call on the UI thread.</summary>
        internal void Start() {
            lock (sync) {
                if (disposed) return;
                if (uiContext == null) uiContext = SynchronizationContext.Current;
                armed = true;
                started = true;
                try { if (timer != null) timer.Change(TickIntervalMs, TickIntervalMs); } catch { }
            }
        }

        /// <summary>Stop watching: halt the poll. Does not fire. Start() may be called again.</summary>
        internal void Stop() {
            lock (sync) {
                if (disposed) return;
                started = false;
                try { if (timer != null) timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }
        }

        /// <summary>Reconfigure the idle threshold live. 0 (or negative) disables firing.</summary>
        internal void SetThreshold(int minutes) {
            lock (sync) {
                thresholdMinutes = minutes;
            }
        }

        /// <summary>Re-enable firing after a previous idle event was handled (for example after unlock).</summary>
        internal void Rearm() {
            lock (sync) {
                if (disposed) return;
                armed = true;
            }
        }

        // Thread-pool tick: cheap last-input probe, then decide whether to fire. Must
        // never let an exception escape - an unhandled exception thrown from a Timer
        // callback thread terminates the process.
        void OnTick(object state) {
            try {
                long idleMs = ComputeIdleMs();
                Action cb = null;
                SynchronizationContext ctx = null;
                lock (sync) {
                    if (disposed || !started || !armed) return;
                    int tm = thresholdMinutes;
                    if (tm <= 0) return;                       // disabled
                    if (idleMs < 0L) return;                   // last-input time unavailable
                    if (idleMs < (long)tm * MsPerMinute) return;
                    armed = false;                             // fire exactly once until Rearm()
                    cb = onIdle;
                    ctx = uiContext;
                }
                if (cb == null) return;
                if (ctx != null) {
                    try {
                        ctx.Post(postCallback, cb);            // deliver on the UI thread
                    } catch {
                        // Pump gone or post refused: re-arm so a later tick can retry,
                        // rather than silently never locking.
                        lock (sync) { if (!disposed) armed = true; }
                    }
                } else {
                    SafeInvoke(cb);                            // no UI context: host marshals
                }
            } catch {
                // A poll or dispatch failure must never crash the timer thread.
            }
        }

        // Runs on the UI thread via SynchronizationContext.Post; state is the Action.
        void DeliverIdle(object state) {
            SafeInvoke(state as Action);
        }

        static void SafeInvoke(Action cb) {
            if (cb == null) return;
            try { cb(); } catch { /* a host handler must not take down the thread or pump */ }
        }

        // Milliseconds since the last system-wide input, or -1 when it cannot be read.
        long ComputeIdleMs() {
            LASTINPUTINFO lii = new LASTINPUTINFO();
            lii.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            bool ok;
            try { ok = GetLastInputInfo(ref lii); }
            catch { return -1L; }
            if (!ok) return -1L;
            uint now = unchecked((uint)Environment.TickCount);
            uint delta = unchecked(now - lii.dwTime);   // unsigned: correct across the ~49.7-day wrap
            // A tiny clock skew (dwTime momentarily ahead of TickCount) would underflow to
            // a near-uint.MaxValue "idle". Anything beyond ~24.9 days is implausible for an
            // idle lock, so treat it as freshly active instead of firing a false positive.
            if (delta > (uint)int.MaxValue) return 0L;
            return (long)delta;
        }

        public void Dispose() {
            System.Threading.Timer t;
            lock (sync) {
                if (disposed) return;
                disposed = true;
                started = false;
                armed = false;
                t = timer;
                timer = null;
            }
            // Dispose outside the lock: Timer.Dispose can interact with an in-flight
            // callback that itself takes 'sync'.
            if (t != null) { try { t.Dispose(); } catch { } }
        }
    }
}
