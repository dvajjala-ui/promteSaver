// TypingRecorder - a visible, consent-first Windows text recorder.
//
// Flow:  open -> agree to monitoring -> press Record -> type anywhere ->
//        text is reconstructed per app (and website for browsers) and written
//        to daily Markdown files -> review them in the Library tab -> Stop.
//
// Everything is local. There is no network code in this app at all.
// Password / credential windows are excluded before any text is read.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TypingRecorder {

    internal static class Program {
        internal const string AppName = "TypingRecorder";

        // Best-effort teardown run if a fatal background exception terminates the
        // process, so no ghost tray icon is left behind. Set by MainForm; must never
        // touch captured text. (A UI-thread exception is instead caught and recovered.)
        internal static Action FatalCleanup;
        static bool reportedThreadError;

        [STAThread]
        static int Main(string[] args) {
            // Hidden field-capture worker: this same exe re-launched with one flag.
            // It runs all UI Automation in its own process and streams field
            // snapshots to the parent over stdio (FieldSnapshotClient / FieldWorkerHost).
            if (args != null && args.Length == 1 && args[0] == "--field-worker")
                return FieldWorkerHost.Run();

            // Launched by the Start-with-Windows entry: come up hidden in the tray,
            // not recording, and defer consent to the first open / Record.
            bool autostart = args != null && Array.IndexOf(args, "--autostart") >= 0;
            bool noField = args != null && Array.IndexOf(args, "--no-field") >= 0; // diagnostic: keystroke path only
            if (args != null && Array.IndexOf(args, "--trace") >= 0) { Trace.Enabled = true; Trace.Init(); } // content-free chain trace

            SingleInstanceGuard guard;
            if (!SingleInstanceGuard.TryAcquire(out guard)) {
                guard.SignalExisting();   // poke the running instance to come forward
                guard.Dispose();
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Process-wide safety net (G5). A stray UI-thread exception is caught and the
            // app keeps running instead of vanishing. A fatal background-thread exception
            // is terminating on .NET Framework, so we only best-effort dispose the tray
            // icon. Neither handler ever logs captured text.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs te) {
                if (reportedThreadError) return;   // show once; don't spam if it recurs
                reportedThreadError = true;
                try {
                    MessageBox.Show("TypingRecorder hit an unexpected error and recovered.\n\n" +
                        (te != null && te.Exception != null ? te.Exception.Message : ""),
                        AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                } catch { }
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs ue) {
                try { Action c = FatalCleanup; if (c != null) c(); } catch { }
            };

            bool consented = false;
            if (!autostart) {
                // Explicit monitoring consent when the user opens the app themselves.
                using (var consent = new ConsentForm()) {
                    if (consent.ShowDialog() != DialogResult.OK) { guard.Dispose(); return 0; }
                }
                consented = true;
            }

            try { MarkdownStore.EnsureDirs(); } catch { }
            Application.Run(new MainForm(guard, autostart, consented, noField));
            return 0;
        }
    }

    // ---------------------------------------------------------------------
    // Consent / monitoring agreement shown before the main window.
    // ---------------------------------------------------------------------
    internal sealed class ConsentForm : Form {
        readonly CheckBox agree;
        readonly Button ok;

        internal ConsentForm() {
            Text = "TypingRecorder — monitoring agreement";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            ClientSize = new Size(560, 430);
            BackColor = Color.FromArgb(24, 26, 31);
            Font = new Font("Segoe UI", 9.75f);
            ForeColor = Color.FromArgb(230, 234, 240);

            var title = new Label();
            title.Text = "This app records your typing";
            title.Font = new Font("Segoe UI Semibold", 15f);
            title.ForeColor = Color.White;
            title.SetBounds(24, 20, 512, 32);
            Controls.Add(title);

            var body = new Label();
            body.Text =
                "While recording is ON, TypingRecorder watches the keyboard across your apps and reconstructs the text you type. For each block of text it also records:\n\n" +
                "   •  the application you were typing in (e.g. chrome.exe, Code.exe)\n" +
                "   •  the window title, and\n" +
                "   •  the active website host + path when that app is a browser.\n\n" +
                "Copy, cut and paste text is recorded too. Everything is written to Markdown files on this PC only — there is no upload and no cloud. Password and Windows credential windows are skipped before any text is read, URL query strings are dropped, and obvious secrets (API keys, tokens, passwords) are masked before saving. An optional end-of-day AI grammar review is OFF unless you turn it on and add your own key; it is the only feature that can send text off this PC, and only the exact text you preview and approve each time.\n\n" +
                "Recording never starts on its own: nothing is captured until you press Record, and Stop ends it at once.";
            body.SetBounds(24, 60, 512, 250);
            Controls.Add(body);

            var where = new Label();
            where.Text = "Files are saved in:  " + MarkdownStore.DataRoot;
            where.ForeColor = Color.FromArgb(150, 170, 200);
            where.SetBounds(24, 300, 512, 24);
            Controls.Add(where);

            agree = new CheckBox();
            agree.Text = "I understand, and I agree to record my own typing on this computer.";
            agree.SetBounds(24, 338, 512, 24);
            agree.ForeColor = Color.FromArgb(230, 234, 240);
            agree.CheckedChanged += delegate { ok.Enabled = agree.Checked; };
            Controls.Add(agree);

            ok = new Button();
            ok.Text = "Agree and continue";
            ok.Enabled = false;
            ok.SetBounds(300, 378, 150, 34);
            ok.FlatStyle = FlatStyle.Flat;
            ok.BackColor = Color.FromArgb(46, 120, 210);
            ok.ForeColor = Color.White;
            ok.DialogResult = DialogResult.OK;
            Controls.Add(ok);

            var cancel = new Button();
            cancel.Text = "Exit";
            cancel.SetBounds(460, 378, 76, 34);
            cancel.FlatStyle = FlatStyle.Flat;
            cancel.BackColor = Color.FromArgb(52, 56, 64);
            cancel.ForeColor = Color.White;
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }
    }

    // ---------------------------------------------------------------------
    // Main window: Record/Stop, live feed, and a file-backed library view.
    // ---------------------------------------------------------------------
    internal sealed class MainForm : Form {
        GlobalKeyboardCapture capture;
        ActiveContextMonitor monitor;
        CaptureWriter writer;
        CaptureReconciler reconciler;
        FieldSnapshotClient fieldClient;
        ClipboardWatch clipboard;
        // Correlates a Ctrl+C / Ctrl+X with the next verified clipboard change.
        string pendingClipOp;
        long pendingClipBaseline;
        DateTime pendingClipExpiry;
        readonly System.Windows.Forms.Timer statusTimer;

        Label statusDot;
        Label statusText;
        Label currentApp;
        Button recordButton;
        TextBox liveBox;
        CaptureIndex captureIndex;
        LibraryPanel libraryPanel;
        AppSettings appSettings;
        SnippetLibrary snippets;
        IdleWatch idleWatch;
        TabControl tabs;

        // Diagnostics / coverage
        Label diagLive;
        TextBox diagBox;
        readonly SortedDictionary<string, int> appCounts =
            new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> skipLog = new List<string>();
        int sessionChunks;
        long sessionChars;
        string lastDiagKey;

        // The field worker's "protected field focused" signal is treated as a short
        // LEASE, renewed by the worker's periodic re-check (~750 ms). If it is not
        // renewed in time (missed UIA focus event, wedged provider, app switch across
        // a process boundary) the keystroke pause expires on its own, so capture can
        // never be silently stuck off in every other app. A password field that is
        // still readable as focused keeps renewing, so it is never resumed on a guess.
        const int SecureLeaseMs = 2500;
        DateTime secureLeaseUntil;
        // The foreground app that held the protected field when the pause began. The pause
        // is keyed on this app: the instant the foreground app changes to a different one,
        // the pause is cleared (a password field in app A must never suppress typing in
        // Teams / Explorer / app B), without waiting for the time lease to run down.
        string secureProcess;
        int secureLeaseExpiries;   // diagnostics only
        // --trace: last content-free counters logged, so a tick only logs on change.
        int lastTraceKeys = -1, lastTraceChunks = -1, lastTraceTyped = -1, lastTraceField = -1;

        bool recording;

        // Phase 4 lifecycle (tray residency, single instance, user exclusions)
        SingleInstanceGuard guard;
        TrayController tray;
        ExclusionStore exclusions;
        bool consented;
        readonly bool startHidden;
        // Diagnostic (--no-field): run capture with the UIA field reader OFF, so the
        // keystroke path is the ONLY path. Because the field snapshot normally supersedes
        // reconstructed typing, this is the one way to see the keystroke path on its own
        // (a via:typed entry) for an app the field reader would otherwise cover. Not for
        // normal use: it drops paste/IME/autocomplete fidelity the field path provides.
        readonly bool noField;
        bool shownOnce;
        bool quitting;

        internal MainForm(SingleInstanceGuard guard, bool startHidden, bool consented, bool noField) {
            this.guard = guard;
            this.startHidden = startHidden;
            this.consented = consented;
            this.noField = noField;
            Text = Program.AppName;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(960, 620);
            MinimumSize = new Size(760, 480);
            BackColor = Color.FromArgb(24, 26, 31);
            Font = new Font("Segoe UI", 9.75f);
            ForeColor = Color.FromArgb(230, 234, 240);

            exclusions = new ExclusionStore();
            monitor = new ActiveContextMonitor(700);
            writer = new CaptureWriter(OnWritten);
            reconciler = new CaptureReconciler(writer.Enqueue);      // finalized sessions -> writer
            clipboard = new ClipboardWatch(OnClipboardChanged);
            fieldClient = new FieldSnapshotClient(this, OnFieldSnapshot, OnFieldGap, OnSecureFocus);
            string indexDir = System.IO.Path.Combine(MarkdownStore.DataRoot, "index");
            try { System.IO.Directory.CreateDirectory(indexDir); } catch { }
            try { MarkdownStore.Protection = CaptureProtection.Unlock(); } catch { MarkdownStore.Protection = null; } // resume an encrypted vault if enabled
            appSettings = AppSettings.Load();
            captureIndex = new CaptureIndex(MarkdownStore.CaptureDir, indexDir);
            libraryPanel = new LibraryPanel(captureIndex);
            snippets = new SnippetLibrary(indexDir);
            // Per-entry library shortcuts into the Phase 5-7 tools (right-click an entry).
            libraryPanel.FindRelatedRequested += OnLibraryFindRelated;
            libraryPanel.ReviewEntryRequested += OnLibraryReviewEntry;
            libraryPanel.SaveSnippetRequested += OnLibrarySaveSnippet;
            capture = new GlobalKeyboardCapture(OnChunk, OnGap);

            BuildUi();

            statusTimer = new System.Windows.Forms.Timer();
            statusTimer.Interval = 500;
            statusTimer.Tick += delegate {
                if (recording) {
                    reconciler.Tick(DateTime.Now);   // idle finalize + paste-window deadline
                    if (pendingClipOp != null && DateTime.Now > pendingClipExpiry) pendingClipOp = null;
                    // Fail-open on two independent signals, so a stale pause can never
                    // silently swallow typing in another app:
                    //   (a) app changed — the protected field was in a different app than the
                    //       one now in the foreground, so its pause does not apply here; clear
                    //       at once (don't wait for the lease).
                    //   (b) lease expired — the worker stopped renewing the "still protected"
                    //       signal (missed focus event, wedged provider), so time it out.
                    if (capture != null && capture.IsSecureField) {
                        ContextSnapshot sc = monitor.Current;
                        string fg = sc != null ? sc.Process : null;
                        if (!string.IsNullOrEmpty(secureProcess) && !string.IsNullOrEmpty(fg)
                                && !string.Equals(fg, secureProcess, StringComparison.OrdinalIgnoreCase)) {
                            capture.SetSecureField(false);
                            secureProcess = null;
                            AppendLive("[field] protected field was in another app — keystroke capture resumed");
                        } else if (DateTime.Now > secureLeaseUntil) {
                            capture.SetSecureField(false);
                            secureProcess = null;
                            secureLeaseExpiries++;
                            AppendLive("[field] protected-field signal not renewed — keystroke capture resumed");
                        }
                    }
                    // Content-free chain trace (only when --trace, and only on change).
                    if (Trace.Enabled && capture != null) {
                        int ks = capture.KeysSeen, ch = capture.ChunksFlushed;
                        int ty = reconciler != null ? reconciler.Stats.KeystrokeOnly : 0;
                        int fl = reconciler != null ? reconciler.Stats.FieldSuperseded : 0;
                        if (ks != lastTraceKeys || ch != lastTraceChunks || ty != lastTraceTyped || fl != lastTraceField) {
                            ContextSnapshot ts = monitor.Current;
                            Trace.Log("tick keysSeen=" + ks + " chunksFlushed=" + ch
                                + " typedEntries=" + ty + " fieldEntries=" + fl
                                + " secure=" + (capture.IsSecureField ? "1" : "0")
                                + " fg=" + (ts != null && ts.Process != null ? ts.Process : "-"));
                            lastTraceKeys = ks; lastTraceChunks = ch; lastTraceTyped = ty; lastTraceField = fl;
                        }
                    }
                }
                RefreshCurrentApp(); RefreshDiagnostics();
                if (tray != null) {
                    ContextSnapshot cs = monitor.Current;
                    string ctx = (recording && cs != null && cs.Process != null)
                        ? cs.Process + (string.IsNullOrEmpty(cs.Host) ? "" : " · " + cs.Host) : null;
                    tray.SetContext(ctx);
                }
            };
            statusTimer.Start();

            captureIndex.BeginBuild();   // start the background library index build

            tray = new TrayController(ShowFromTray, ToggleRecording, ShowExclusions,
                                      ToggleStartup, new Func<bool>(StartupManager.IsEnabled), QuitApp);
            Program.FatalCleanup = delegate { try { if (tray != null) tray.Dispose(); } catch { } };
            if (guard != null) {
                guard.ActivateRequested += delegate {
                    try { BeginInvoke((MethodInvoker)ShowFromTray); } catch { }
                };
            }
            try { SystemEvents.SessionSwitch += OnSessionSwitch; } catch { }

            if (appSettings.IdleLockMinutes > 0) {
                idleWatch = new IdleWatch(appSettings.IdleLockMinutes, delegate {
                    try { BeginInvoke((MethodInvoker)LockNow); } catch { }
                });
                try { idleWatch.Start(); } catch { }
            }

            // Realize the window handle now so background callbacks (writer, field
            // worker, activate) can BeginInvoke even when we start hidden in the tray.
            try { if (!IsHandleCreated) { IntPtr h = Handle; } } catch { }

            UpdateStatus();
        }

        // -- UI layout ------------------------------------------------------
        void BuildUi() {
            var header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = 72;
            header.BackColor = Color.FromArgb(30, 33, 40);
            Controls.Add(header);

            statusDot = new Label();
            statusDot.Text = "●";
            statusDot.Font = new Font("Segoe UI", 16f);
            statusDot.SetBounds(18, 16, 28, 36);
            header.Controls.Add(statusDot);

            statusText = new Label();
            statusText.Font = new Font("Segoe UI Semibold", 13f);
            statusText.SetBounds(48, 12, 360, 28);
            header.Controls.Add(statusText);

            currentApp = new Label();
            currentApp.ForeColor = Color.FromArgb(150, 170, 200);
            currentApp.SetBounds(50, 42, 560, 22);
            header.Controls.Add(currentApp);

            recordButton = new Button();
            recordButton.Text = "●  Record";
            recordButton.Font = new Font("Segoe UI Semibold", 11f);
            recordButton.Size = new Size(150, 42);
            recordButton.FlatStyle = FlatStyle.Flat;
            recordButton.ForeColor = Color.White;
            recordButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            recordButton.Location = new Point(ClientSize.Width - 170, 15);
            recordButton.Click += delegate { ToggleRecording(); };
            header.Controls.Add(recordButton);

            // Action row
            var actions = new Panel();
            actions.Dock = DockStyle.Top;
            actions.Height = 44;
            actions.BackColor = Color.FromArgb(24, 26, 31);
            Controls.Add(actions);
            actions.BringToFront();

            var openFolder = MakeFlat("Open data folder", 12);
            openFolder.Click += delegate { OpenDataFolder(); };
            actions.Controls.Add(openFolder);

            var refresh = MakeFlat("Refresh library", 160);
            refresh.Click += delegate { captureIndex.BeginBuild(); };
            actions.Controls.Add(refresh);

            var tools = MakeFlat("Tools  ▾", 308);
            tools.Click += delegate { ShowToolsMenu(tools); };
            actions.Controls.Add(tools);

            // Tabs
            tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            Controls.Add(tabs);
            tabs.BringToFront();

            var liveTab = new TabPage("Live");
            liveTab.BackColor = Color.FromArgb(24, 26, 31);
            liveBox = new TextBox();
            liveBox.Multiline = true;
            liveBox.ReadOnly = true;
            liveBox.ScrollBars = ScrollBars.Vertical;
            liveBox.Dock = DockStyle.Fill;
            liveBox.BackColor = Color.FromArgb(18, 20, 24);
            liveBox.ForeColor = Color.FromArgb(210, 220, 230);
            liveBox.Font = new Font("Consolas", 9.5f);
            liveBox.BorderStyle = BorderStyle.None;
            liveBox.Text = "Press Record, then type in any app. Captured blocks appear here and are saved to the Library.\r\n";
            liveTab.Controls.Add(liveBox);
            tabs.TabPages.Add(liveTab);

            var libTab = new TabPage("Library");
            libTab.BackColor = Color.FromArgb(24, 26, 31);
            libraryPanel.Dock = DockStyle.Fill;
            libTab.Controls.Add(libraryPanel);
            tabs.TabPages.Add(libTab);

            // ---- What's next tab ----
            // An explicitly-labelled "coming soon" surface so deferred work is honest and
            // visible rather than implied by half-wired UI. Nothing here runs or collects
            // anything; it is static, app-authored text. Each line states its real status
            // (shipped / planned / not implemented) per the project's evidence rules.
            var nextTab = new TabPage("What's next");
            nextTab.BackColor = Color.FromArgb(24, 26, 31);
            var nextBox = new TextBox();
            nextBox.Multiline = true;
            nextBox.ReadOnly = true;
            nextBox.ScrollBars = ScrollBars.Vertical;
            nextBox.Dock = DockStyle.Fill;
            nextBox.BackColor = Color.FromArgb(18, 20, 24);
            nextBox.ForeColor = Color.FromArgb(210, 220, 230);
            nextBox.Font = new Font("Segoe UI", 10f);
            nextBox.BorderStyle = BorderStyle.None;
            nextBox.Text =
                "What's shipped today (local, consent-first)\r\n" +
                "  • Consent-gated recording of typed + pasted text, with Record / Stop.\r\n" +
                "  • Per-app and per-site attribution; protected / password fields are skipped.\r\n" +
                "  • Searchable Library with pin / delete / undo / restore, saved to daily Markdown.\r\n" +
                "  • Optional local encryption of the vault, and idle / manual lock.\r\n" +
                "  • Review, Find related, and Snippets tools (right-click a Library entry).\r\n" +
                "\r\n" +
                "Planned — not implemented yet\r\n" +
                "  • Daily AI review digest — opt-in, preview + fresh consent per request.\r\n" +
                "    (Cloud AI is off by default; keys are configured locally only.)\r\n" +
                "  • Contextual cross-app suggestions — surfacing a past prompt where you type.\r\n" +
                "  • Learned writing preferences — opt-in, excerpts never leave this PC by default.\r\n" +
                "  • Encrypted cloud sync between your own devices.\r\n" +
                "  • macOS build (follows a proven Windows workflow), then mobile companion.\r\n" +
                "\r\n" +
                "These are goals, not promises. This tab will stay honest about what is real:\r\n" +
                "nothing here records, uploads, or runs AI on its own.\r\n";
            nextTab.Controls.Add(nextBox);
            tabs.TabPages.Add(nextTab);

            // ---- Diagnostics tab ----
            var diagTab = new TabPage("Diagnostics");
            diagTab.BackColor = Color.FromArgb(24, 26, 31);

            diagBox = new TextBox();
            diagBox.Multiline = true;
            diagBox.ReadOnly = true;
            diagBox.ScrollBars = ScrollBars.Vertical;
            diagBox.WordWrap = false;
            diagBox.Dock = DockStyle.Fill;
            diagBox.BackColor = Color.FromArgb(18, 20, 24);
            diagBox.ForeColor = Color.FromArgb(210, 220, 230);
            diagBox.Font = new Font("Consolas", 9.5f);
            diagBox.BorderStyle = BorderStyle.None;
            diagTab.Controls.Add(diagBox);

            diagLive = new Label();
            diagLive.Dock = DockStyle.Top;
            diagLive.Height = 54;
            diagLive.TextAlign = ContentAlignment.MiddleLeft;
            diagLive.Padding = new Padding(10, 0, 10, 0);
            diagLive.Font = new Font("Segoe UI Semibold", 12f);
            diagLive.BackColor = Color.FromArgb(30, 33, 40);
            diagLive.ForeColor = Color.FromArgb(230, 234, 240);
            diagLive.Text = "Not recording.";
            diagTab.Controls.Add(diagLive);

            tabs.TabPages.Add(diagTab);

            var footer = new Label();
            footer.Dock = DockStyle.Bottom;
            footer.Height = 26;
            footer.TextAlign = ContentAlignment.MiddleLeft;
            footer.ForeColor = Color.FromArgb(120, 130, 145);
            footer.Text = "  Local only · " + MarkdownStore.DataRoot;
            Controls.Add(footer);
            footer.BringToFront();
        }

        Button MakeFlat(string text, int x) {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(140, 30);
            b.Location = new Point(x, 7);
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = Color.FromArgb(52, 56, 64);
            b.ForeColor = Color.White;
            return b;
        }

        // -- Recording ------------------------------------------------------
        void ToggleRecording() {
            if (recording) { StopRecording(); return; }
            if (!EnsureConsented()) return;   // autostart defers consent to the first Record
            StartRecording();
        }

        void StartRecording() {
            try {
                capture.Start();
                monitor.Start();
                clipboard.Start();
                if (!noField) {
                    fieldClient.Start();   // worker-spawn failure is reported via OnFieldGap, never thrown
                } else {
                    AppendLive("[diag] --no-field: UIA field reader OFF — keystroke path only (via:typed)");
                }
                pendingClipOp = null;
                recording = true;
                try { if (idleWatch != null) idleWatch.Rearm(); } catch { }  // re-arm idle-lock for this session
                appCounts.Clear(); skipLog.Clear();
                sessionChunks = 0; sessionChars = 0; lastDiagKey = null;
                secureLeaseExpiries = 0; secureLeaseUntil = DateTime.MinValue; secureProcess = null;
                lastTraceKeys = -1; lastTraceChunks = -1; lastTraceTyped = -1; lastTraceField = -1;
                Trace.Log("recording STARTED  hook=installed  noField=" + noField);
                AppendLive("--- recording started " + DateTime.Now.ToString("HH:mm:ss") + " ---");
            } catch (Exception e) {
                // Roll back anything already started so the keyboard hook is never left
                // live while recording=false (which would capture with the UI showing
                // "Not recording"). All Stop() calls are idempotent no-ops when unstarted.
                try { capture.Stop(); } catch { }
                try { fieldClient.Stop(); } catch { }
                try { clipboard.Stop(); } catch { }
                try { monitor.Stop(); } catch { }
                recording = false;
                MessageBox.Show("Could not start recording:\n\n" + e.Message, Program.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            UpdateStatus();
        }

        void StopRecording() {
            try { capture.Stop(); } catch { }
            try { fieldClient.Stop(); } catch { }
            try { clipboard.Stop(); } catch { }
            try { reconciler.FlushAll(); } catch { }   // commit any open session
            try { monitor.Stop(); } catch { }
            pendingClipOp = null;
            recording = false;
            AppendLive("--- recording stopped " + DateTime.Now.ToString("HH:mm:ss") + " ---");
            UpdateStatus();
            captureIndex.RefreshToday();   // reflect the just-finalized session
        }

        void UpdateStatus() {
            if (recording) {
                statusDot.ForeColor = Color.FromArgb(230, 70, 70);
                statusText.Text = "Recording";
                recordButton.Text = "■  Stop";
                recordButton.BackColor = Color.FromArgb(180, 54, 54);
            } else {
                statusDot.ForeColor = Color.FromArgb(120, 130, 145);
                statusText.Text = "Stopped";
                currentApp.Text = "Not recording.";
                recordButton.Text = "●  Record";
                recordButton.BackColor = Color.FromArgb(46, 120, 210);
            }
            if (tray != null) tray.SetRecording(recording);
            RefreshDiagnostics();
        }

        void RefreshCurrentApp() {
            if (!recording) return;
            ContextSnapshot s = monitor.Current;
            if (s == null || s.Process == null) { currentApp.Text = "Watching…"; return; }
            string reason;
            bool cap = WillCapture(s.Process, out reason);
            string site = !string.IsNullOrEmpty(s.Host) ? "  ·  " + s.Host + (s.Path == null ? "" : s.Path) : "";
            currentApp.Text = cap
                ? "Capturing: " + s.Process + site
                : "Skipped: " + s.Process + "  —  " + reason;
        }

        // -- Capture callbacks (run on the UI thread) ----------------------
        void OnChunk(KeystrokeChunk chunk) {
            if (chunk == null || !recording) return;   // never record outside a recording session (G1)
            ContextSnapshot s = monitor.Current;
            // User exclusions: drop before anything is grouped or written.
            if (exclusions.IsAppExcluded(chunk.Source) || exclusions.IsSiteExcluded(s != null ? s.Host : null)) return;
            string title = null, host = null, path = null;
            if (s != null && string.Equals(s.Process, chunk.Source, StringComparison.OrdinalIgnoreCase)) {
                title = s.Title; host = s.Host; path = s.Path;
            } else if (s != null) {
                title = s.Title; // app switched mid-flush; keep title only
            }
            // Feed the reconciler: it groups a typing session and supersedes it with
            // a field snapshot / folds pastes before committing one entry via the
            // background writer (redaction + disk I/O stay off the hook thread).
            reconciler.FeedKeystroke(DateTime.Now, chunk.Source, title, host, path, chunk.Text, chunk.IsEnterFlush);
        }

        void OnGap(string code) {
            // Runs on the hook thread; marshal onto the STA UI thread for clipboard
            // access and reconciler calls.
            if (IsDisposed) return;
            try {
                BeginInvoke((MethodInvoker)delegate { HandleGap(code); });
            } catch { }
        }

        void HandleGap(string code) {
            if (!recording) return;   // drop any gap queued across a Stop (G1)
            if (code == "IME_COMPOSING") {
                // The field-value path will capture the composed text; tell the
                // reconciler to prefer it for this session.
                reconciler.NoteIme();
                return;
            }
            if (code == "PASTE_EVENT") {
                // Paste reads (does not write) the clipboard, so grab it now; the
                // reconciler holds it briefly to fold into a field snapshot.
                // Never record a paste into a password / protected field.
                if (capture != null && capture.IsSecureField) return;
                if (ClipboardContextExcluded()) return;
                string text = ReadClipboardText();
                if (!string.IsNullOrEmpty(text))
                    reconciler.FeedClipboard(DateTime.Now, "PASTE", text, monitor.Current);
                return;
            }
            if (code == "COPY_EVENT" || code == "CUT_EVENT") {
                // Copy/cut write the clipboard asynchronously: take a sequence-number
                // baseline now and record only when the next change confirms it
                // advanced (so Ctrl+C with nothing selected records nothing).
                pendingClipOp = (code == "CUT_EVENT") ? "CUT" : "COPY";
                pendingClipBaseline = clipboard.SequenceNumber;
                pendingClipExpiry = DateTime.Now.AddMilliseconds(700);
            }
        }

        // Raised on the UI thread by ClipboardWatch when the OS clipboard changes.
        void OnClipboardChanged() {
            if (!recording) { pendingClipOp = null; return; }
            if (pendingClipOp == null) return;
            if (clipboard.SequenceNumber <= pendingClipBaseline) return; // not genuinely advanced
            string op = pendingClipOp;
            pendingClipOp = null;
            if (capture != null && capture.IsSecureField) return;   // never record a copy/cut from a protected field
            if (ClipboardContextExcluded()) return;
            string text = ReadClipboardText();
            if (!string.IsNullOrEmpty(text))
                reconciler.FeedClipboard(DateTime.Now, op, text, monitor.Current);
        }

        static string ReadClipboardText() {
            try { if (Clipboard.ContainsText()) return Clipboard.GetText(); } catch { }
            return null;
        }

        bool ClipboardContextExcluded() {
            ContextSnapshot s = monitor.Current;
            return s != null && (exclusions.IsAppExcluded(s.Process) || exclusions.IsSiteExcluded(s.Host));
        }

        // Field worker callbacks (marshaled to the UI thread by FieldSnapshotClient).
        void OnFieldSnapshot(string source, string text, string fieldId) {
            if (!recording) return;   // drop a snapshot queued across a Stop (G1)
            ContextSnapshot s = monitor.Current;
            if (exclusions.IsAppExcluded(source) || (s != null && exclusions.IsSiteExcluded(s.Host))) return;
            reconciler.FeedFieldSnapshot(DateTime.Now, source, text, fieldId, s);
        }

        void OnFieldGap(string code) {
            // Field-worker status (FIELD_UNSUPPORTED, WORKER_*, etc.): show it in the
            // live feed for diagnostics; not an error the user must act on.
            if (!string.IsNullOrEmpty(code)) AppendLive("[field] " + code);
        }

        // Raised on the UI thread by the field worker when focus enters (on=true) or
        // leaves (on=false) a password / protected field. Suppress keystroke capture for
        // it — the keystroke-path counterpart to the worker refusing to read its value.
        void OnSecureFocus(bool on) {
            if (capture == null) return;
            if (on) {
                bool was = capture.IsSecureField;
                capture.SetSecureField(true);
                secureLeaseUntil = DateTime.Now.AddMilliseconds(SecureLeaseMs);   // (re)new the lease
                ContextSnapshot sc = monitor.Current;                              // remember WHICH app
                secureProcess = sc != null ? sc.Process : null;
                if (!was) AppendLive("[field] protected field — keystroke capture paused");
            } else {
                bool was = capture.IsSecureField;
                capture.SetSecureField(false);
                secureProcess = null;
                if (was) AppendLive("[field] left protected field — keystroke capture resumed");
            }
        }

        // Called on the writer's background thread after each successful write;
        // marshal the live-feed + counter update back onto the UI thread.
        void OnWritten(string summary, string app, int chars, DateTime when) {
            try { captureIndex.NotifyWrite(when); } catch { }   // update the library index (any thread)
            if (IsDisposed) return;
            try {
                BeginInvoke((MethodInvoker)delegate {
                    sessionChunks++;
                    sessionChars += chars;
                    string key = app != null ? app : "unknown";
                    int cur; appCounts.TryGetValue(key, out cur);
                    appCounts[key] = cur + 1;
                    AppendLive(summary);
                    RefreshDiagnostics();
                });
            } catch { }
        }

        // Whether keystrokes in the given foreground app would be captured, and why not.
        bool WillCapture(string app, out string reason) {
            reason = "";
            if (string.IsNullOrEmpty(app)) { reason = "no foreground app"; return false; }
            string name = app;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            if (string.Equals(name, "TypingRecorder", StringComparison.OrdinalIgnoreCase)) {
                reason = "this recorder window"; return false;
            }
            if (GlobalKeyboardCapture.IsBlockedProcess(app)) {
                reason = "system / credential window"; return false;
            }
            return true;
        }

        void RefreshDiagnostics() {
            if (diagLive == null || diagBox == null) return;

            if (!recording) {
                diagLive.ForeColor = Color.FromArgb(150, 160, 175);
                diagLive.Text = "Not recording.";
            } else {
                ContextSnapshot s = monitor.Current;
                string app = (s != null) ? s.Process : null;
                if (app == null) {
                    diagLive.ForeColor = Color.FromArgb(150, 160, 175);
                    diagLive.Text = "Watching… (no foreground app yet)";
                } else {
                    string reason;
                    bool cap = WillCapture(app, out reason);
                    string site = (s.Host != null) ? "  ·  " + s.Host + (s.Path == null ? "" : s.Path) : "";
                    if (cap) {
                        diagLive.ForeColor = Color.FromArgb(120, 210, 140);
                        diagLive.Text = "● Capturing: " + app + site;
                    } else {
                        diagLive.ForeColor = Color.FromArgb(235, 180, 90);
                        diagLive.Text = "✕ Skipped: " + app + "  —  " + reason;
                    }
                    string key = (cap ? "C:" : "S:") + app;
                    if (!cap && key != lastDiagKey) {
                        skipLog.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + app + " — " + reason);
                        if (skipLog.Count > 60) skipLog.RemoveAt(0);
                    }
                    lastDiagKey = key;
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine("SESSION COVERAGE");
            sb.AppendLine("  blocks saved : " + sessionChunks);
            sb.AppendLine("  chars saved  : " + sessionChars);
            sb.AppendLine("  apps captured: " + appCounts.Count);
            sb.AppendLine();
            // Content-free view of the keystroke path's protected-field pause, so a
            // stuck pause (the "typed in Teams / Explorer, nothing saved" symptom) is
            // visible here instead of silent.
            sb.AppendLine("KEYSTROKE PATH");
            if (!recording || capture == null) {
                sb.AppendLine("  (not recording)");
            } else {
                sb.AppendLine("  state        : " + (capture.IsSecureField
                    ? "PAUSED — a protected / password field is reported focused"
                    : "active"));
                // Decisive, content-free signals for "I typed but nothing saved":
                //   keys seen climbs as you type  -> the hook is alive and delivering.
                //   keys seen stays 0 while typing -> the hook is NOT receiving events.
                //   typed entries saved            -> keystroke path committed via:typed.
                //   field entries saved            -> the UIA field path won for that app.
                sb.AppendLine("  keys seen (hook) : " + capture.KeysSeen);
                sb.AppendLine("  of those, injected : " + capture.InjectedKeys + " (synthesised, e.g. emoji/voice panel)");
                sb.AppendLine("  typed entries saved : " + (reconciler != null ? reconciler.Stats.KeystrokeOnly : 0));
                sb.AppendLine("  field entries saved : " + (reconciler != null ? reconciler.Stats.FieldSuperseded : 0));
                sb.AppendLine("  keys held back while paused: " + capture.SecureSuppressedKeys);
                sb.AppendLine("  stale pauses auto-cleared  : " + secureLeaseExpiries);
                sb.AppendLine("  field worker : " + (noField ? "DISABLED (--no-field diagnostic)"
                    : ((fieldClient != null && fieldClient.WorkerAlive ? "running" : "not running")
                       + (fieldClient != null && fieldClient.LastGap != null ? "  (last: " + fieldClient.LastGap + ")" : ""))));
            }
            sb.AppendLine();
            sb.AppendLine("BY APP");
            if (appCounts.Count == 0) sb.AppendLine("  (nothing captured yet)");
            foreach (var kv in appCounts) sb.AppendLine("  " + kv.Key.PadRight(24) + kv.Value);
            sb.AppendLine();
            sb.AppendLine("RECENT SKIPS  (password and system windows are never recorded)");
            if (skipLog.Count == 0) sb.AppendLine("  (none)");
            for (int i = skipLog.Count - 1; i >= 0 && i >= skipLog.Count - 15; i--)
                sb.AppendLine("  " + skipLog[i]);

            diagBox.Text = sb.ToString();
        }

        // -- Live feed + library -------------------------------------------
        void AppendLive(string line) {
            if (liveBox == null) return;
            const int maxLen = 60000;
            if (liveBox.TextLength > maxLen)
                liveBox.Text = liveBox.Text.Substring(liveBox.TextLength - maxLen / 2);
            liveBox.AppendText(line + "\r\n");
        }

        void OpenDataFolder() {
            try {
                MarkdownStore.EnsureDirs();
                Process.Start("explorer.exe", "\"" + MarkdownStore.CaptureDir + "\"");
            } catch (Exception e) {
                MessageBox.Show("Could not open the folder:\n\n" + e.Message, Program.AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // -- Tray / lifecycle ----------------------------------------------
        protected override void SetVisibleCore(bool value) {
            // Autostart stays hidden on the first show (tray only); the handle is
            // already realized so background BeginInvoke calls still work.
            if (startHidden && !shownOnce && value) { base.SetVisibleCore(false); return; }
            base.SetVisibleCore(value);
        }

        void ShowFromTray() {
            shownOnce = true;
            try {
                if (!Visible) Show();
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                BringToFront();
            } catch { }
            // The idle watch disarms itself after it fires once; re-arm it when the user
            // comes back so a later idle period locks again (IdleWatch.Rearm is a no-op
            // when idle-lock is off / not configured).
            try { if (idleWatch != null) idleWatch.Rearm(); } catch { }
        }

        void QuitApp() { quitting = true; Close(); }

        bool EnsureConsented() {
            if (consented) return true;
            using (var c = new ConsentForm()) {
                IWin32Window owner = (IsHandleCreated && Visible) ? this : null;
                if (c.ShowDialog(owner) == DialogResult.OK) { consented = true; return true; }
            }
            return false;
        }

        void ShowExclusions() {
            ContextSnapshot s = monitor.Current;
            string app = s != null ? s.Process : null;
            string host = s != null ? s.Host : null;
            using (var f = new ExclusionsForm(exclusions, app, host)) {
                IWin32Window owner = (IsHandleCreated && Visible) ? this : null;
                f.ShowDialog(owner);
            }
        }

        void ToggleStartup() {
            try { StartupManager.SetEnabled(!StartupManager.IsEnabled()); }
            catch (Exception e) {
                MessageBox.Show("Could not change the Start-with-Windows setting:\n\n" + e.Message,
                    Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e) {
            // Privacy: stop recording when the desktop locks or the user signs out.
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.SessionLogoff) {
                try { BeginInvoke((MethodInvoker)delegate {
                    if (recording) StopRecording();
                    if (libraryPanel != null) libraryPanel.ClearSensitive(); // wipe shown body text
                }); } catch { }
            } else if (e.Reason == SessionSwitchReason.SessionUnlock) {
                // Re-arm idle-lock after the user unlocks Windows (covers unlocking
                // without reopening the app window).
                try { BeginInvoke((MethodInvoker)delegate { if (idleWatch != null) idleWatch.Rearm(); }); } catch { }
            }
        }

        // -- Tools (Phase 5-7 features) ------------------------------------
        void ShowToolsMenu(Control anchor) {
            var m = new ContextMenuStrip();
            m.Items.Add("Review today…", null, delegate { OpenReview(); });
            m.Items.Add("Find related…", null, delegate { OpenRecall(); });
            m.Items.Add("Snippets…", null, delegate { OpenSnippets(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("AI review settings…", null, delegate { OpenAiSettings(); });
            m.Items.Add("Privacy & data…", null, delegate { OpenPrivacy(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Lock now", null, delegate { LockNow(); });
            m.Show(anchor, new Point(0, anchor.Height));
        }

        void OpenReview() {
            try { using (var f = new ReviewForm(captureIndex, DateTime.Now.ToString("yyyy-MM-dd"))) f.ShowDialog(this); }
            catch (Exception e) { ToolError(e); }
        }
        void OpenRecall() {
            try { using (var f = new RecallForm(captureIndex, null)) f.ShowDialog(this); }
            catch (Exception e) { ToolError(e); }
        }
        void OpenSnippets() {
            try { using (var f = new SnippetsForm(snippets)) f.ShowDialog(this); }
            catch (Exception e) { ToolError(e); }
        }

        // -- per-entry library shortcuts (right-click an entry in the Library) ----
        // "Find related": seed Recall with the entry's own text, same-site boost, and
        // exclude the seed itself. The body read happens here (host side), not in the panel.
        void OnLibraryFindRelated(EntryMeta entry) {
            if (entry == null) return;
            string body = null;
            try { body = captureIndex.GetBody(entry); } catch { }
            RecallRequest seed = new RecallRequest();
            seed.Text = body == null ? "" : body;
            seed.SeedHost = entry.Host;
            seed.ExcludeId = entry.EntryId;
            seed.TopK = 0; // engine default
            try { using (var f = new RecallForm(captureIndex, seed)) f.ShowDialog(this); }
            catch (Exception e) { ToolError(e); }
        }

        // "Review this entry": open the single-entry Review window (AI off by default,
        // preview + fresh consent per request handled inside ReviewForm).
        void OnLibraryReviewEntry(EntryMeta entry) {
            if (entry == null) return;
            try { using (var f = new ReviewForm(captureIndex, entry)) f.ShowDialog(this); }
            catch (Exception e) { ToolError(e); }
        }

        // "Save as snippet": copy the entry's current text into the local snippet
        // library (redaction + clamp applied inside SnippetLibrary.Add).
        void OnLibrarySaveSnippet(EntryMeta entry) {
            if (entry == null || snippets == null) return;
            string body = null;
            try { body = captureIndex.GetBody(entry); } catch { }
            if (string.IsNullOrEmpty(body)) {
                MessageBox.Show(this, "This entry has no readable text to save as a snippet.",
                    Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string title = SnippetTitle(entry, body);
            string source = SnippetSource(entry);
            try { snippets.Add(title, body, source); }
            catch (Exception e) { ToolError(e); return; }
            MessageBox.Show(this, "Saved to Snippets.\n\nOpen Tools → Snippets to reuse it.",
                Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // A short human label for a snippet made from a library entry: prefer the
        // window title, else the first non-empty line of the body, capped.
        static string SnippetTitle(EntryMeta entry, string body) {
            string t = entry != null && entry.Title != null ? entry.Title.Trim() : "";
            if (t.Length == 0 && body != null) {
                string[] lines = body.Replace("\r", "").Split('\n');
                for (int i = 0; i < lines.Length; i++) {
                    string ln = lines[i].Trim();
                    if (ln.Length > 0) { t = ln; break; }
                }
            }
            if (t.Length == 0) t = "Saved from library";
            return t.Length > 80 ? t.Substring(0, 80) : t;
        }

        // Where the snippet came from: the site host if present, else the app name.
        static string SnippetSource(EntryMeta entry) {
            if (entry == null) return "";
            if (!string.IsNullOrEmpty(entry.Host)) return entry.Host;
            return entry.App == null ? "" : entry.App;
        }
        void OpenAiSettings() {
            try { using (var f = new AiSettingsForm()) f.ShowDialog(this); }
            catch (Exception e) { ToolError(e); }
        }
        void OpenPrivacy() {
            try { using (var f = new PrivacyForm(appSettings, LockNow, OnPrivacyChanged)) f.ShowDialog(this); }
            catch (Exception e) { ToolError(e); }
        }

        void OnPrivacyChanged() {
            // Retention / encryption changed files on disk: rebuild the index, and
            // re-arm the idle lock from the possibly-changed setting.
            try { captureIndex.BeginBuild(); } catch { }
            try {
                if (appSettings.IdleLockMinutes > 0) {
                    if (idleWatch == null) {
                        idleWatch = new IdleWatch(appSettings.IdleLockMinutes, delegate { try { BeginInvoke((MethodInvoker)LockNow); } catch { } });
                        idleWatch.Start();
                    } else { idleWatch.SetThreshold(appSettings.IdleLockMinutes); idleWatch.Rearm(); }
                } else if (idleWatch != null) { idleWatch.Stop(); }
            } catch { }
        }

        void LockNow() {
            try { if (recording) StopRecording(); } catch { }  // stop capture
            try { if (libraryPanel != null) libraryPanel.ClearSensitive(); } catch { } // wipe any shown body text
            try { shownOnce = true; Hide(); } catch { }         // leave the screen (tray only)
            try { if (tray != null) tray.ShowFirstMinimizeHint(); } catch { }
        }

        void ToolError(Exception e) {
            MessageBox.Show(this, "Could not open this tool:\n\n" + e.Message, Program.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        protected override void OnFormClosing(FormClosingEventArgs e) {
            // Closing the window (X) hides to the tray and keeps recording; only a
            // real Quit (tray menu) or a Windows shutdown tears the app down.
            if (!quitting && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                shownOnce = true;
                Hide();
                if (tray != null) tray.ShowFirstMinimizeHint();
                return;
            }

            statusTimer.Stop();
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { if (capture != null) capture.Dispose(); } catch { }        // stop new chunks first
            try { if (fieldClient != null) fieldClient.Dispose(); } catch { } // stop the field worker
            try { if (clipboard != null) clipboard.Dispose(); } catch { }     // stop the clipboard listener
            try { if (reconciler != null) reconciler.FlushAll(); } catch { }  // commit any open session
            try { if (writer != null) writer.Dispose(); } catch { }           // then flush the queue
            try { if (idleWatch != null) idleWatch.Dispose(); } catch { }
            try { if (snippets != null) snippets.Dispose(); } catch { }
            try { if (captureIndex != null) captureIndex.Dispose(); } catch { } // persist overlay + stop timers
            try { if (monitor != null) monitor.Dispose(); } catch { }
            try { if (tray != null) tray.Dispose(); } catch { }
            try { if (guard != null) guard.Dispose(); } catch { }
            base.OnFormClosing(e);
        }
    }
}
