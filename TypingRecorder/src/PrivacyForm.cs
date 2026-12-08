// Phase 5 "Privacy & data control" dialog. One visible surface that ties the
// data-protection sub-features together: encryption at rest, backup export /
// import, retention preview + confirm, idle-lock minutes and Lock-now.
//
// This form is deliberately thin. It holds NO privacy state of its own beyond
// the shared AppSettings it is handed: every durable decision lives in a sibling
// (CaptureProtection, MarkdownStore, BackupArchive, RetentionPolicy, IdleWatch)
// and this dialog only drives them and reports counts. It NEVER shows any
// captured prompt body — only identifiers, counts and day keys.
//
// Threading: crypto, zip and disk work are heavy and must never run on the UI
// thread (see the v0.8 responsiveness boundary). Each long operation runs on a
// background thread behind a small modal wait/progress dialog; the worker
// marshals progress and completion back with Control.BeginInvoke, exactly like
// the rest of the app.
//
// Integrator seam: the encryption toggle calls MarkdownStore.EncryptAllToEnc /
// DecryptAllToMd and signals the host through the settingsChanged callback so it
// can rebuild the capture index, re-arm IdleWatch and quiesce capture around the
// conversion (this form has no capture handle). See the deviation notes in the
// handoff for the exact contract.
//
// Compatible with .NET Framework 4.7.2 / C# 5 (csc.exe): classic properties,
// string concatenation, anonymous delegates (no lambdas / interpolation /
// null-conditional / nameof / pattern matching). Dark palette matches
// ExclusionsForm / ConsentForm / MainForm.
using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace TypingRecorder {

    internal sealed class PrivacyForm : Form {

        // -- Palette (matches ExclusionsForm / ConsentForm / MainForm) ---------
        readonly Color colBack     = Color.FromArgb(24, 26, 31);
        readonly Color colFore     = Color.FromArgb(230, 234, 240);
        readonly Color colListBack = Color.FromArgb(18, 20, 24);
        readonly Color colListFore = Color.FromArgb(210, 220, 230);
        readonly Color colAccent   = Color.FromArgb(150, 170, 200);
        readonly Color colPrimary  = Color.FromArgb(46, 120, 210);
        readonly Color colButton    = Color.FromArgb(52, 56, 64);
        readonly Color colWarn      = Color.FromArgb(160, 60, 60);
        readonly Color colWarnBack   = Color.FromArgb(60, 38, 38);
        readonly Color colWarnFore   = Color.FromArgb(240, 200, 200);

        // Day-age choices offered by the retention selector.
        static readonly int[] RetentionChoices = new int[] { 7, 30, 90, 365 };
        const int MinPassphrase = 12;
        const int MaxPassphrase = 1024;
        const int MaxIdleMinutes = 1440;   // 24h; 0 = never

        // -- Immutable inputs (the only state this form touches) ---------------
        readonly AppSettings settings;
        readonly Action lockNow;          // MainForm.LockNow (may be null)
        readonly Action settingsChanged;  // "I changed something; please refresh" (may be null)

        // -- Transient UI flags ------------------------------------------------
        bool loading;                 // suppress change handlers while loading controls
        volatile bool encCancel;      // cooperative cancel for the encryption conversion
        bool lockedOut;               // the encrypted vault can't be unlocked on this account
        RetentionPreview lastPreview; // the approved preview that a Delete must match

        // -- Controls ----------------------------------------------------------
        Label lblLocked;
        CheckBox chkEncrypt;
        Button btnExportReadable;
        Button btnExportEncrypted;
        Button btnImport;
        CheckBox chkRetention;
        ComboBox cboDays;
        Button btnPreview;
        Button btnDelete;
        Label lblRetention;
        Button btnLockNow;
        NumericUpDown numIdle;

        internal PrivacyForm(AppSettings settings, Action lockNow, Action settingsChanged) {
            if (settings == null) throw new ArgumentNullException("settings");
            this.settings = settings;
            this.lockNow = lockNow;
            this.settingsChanged = settingsChanged;

            Text = "TypingRecorder — privacy & data control";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(640, 600);
            BackColor = colBack;
            ForeColor = colFore;
            Font = new Font("Segoe UI", 9.75f);

            BuildUi();
            ApplySettingsToControls();   // fill controls from settings (suppressed)
            ProbeProtection();           // detect a locked-out vault, set the banner
            ApplyLockedState();

            // Subscribe last so construction never double-fires; detached in Dispose.
            settings.Changed += OnSettingsChanged;
        }

        // -- Layout ------------------------------------------------------------
        void BuildUi() {
            Label title = new Label();
            title.Text = "Privacy & data control";
            title.Font = new Font("Segoe UI Semibold", 15f);
            title.ForeColor = Color.White;
            title.SetBounds(20, 16, 600, 30);
            Controls.Add(title);

            Label subtitle = new Label();
            subtitle.Text = "These settings stay on this PC. They apply to the captured text already saved on disk.";
            subtitle.ForeColor = colAccent;
            subtitle.SetBounds(20, 50, 600, 34);
            Controls.Add(subtitle);

            // Locked-out banner (reserved row; shown only when the vault won't unlock).
            lblLocked = new Label();
            lblLocked.Text = "The encrypted captures can't be unlocked on this Windows account. " +
                             "Encryption, backup and cleanup are unavailable until this is resolved.";
            lblLocked.BackColor = colWarnBack;
            lblLocked.ForeColor = colWarnFore;
            lblLocked.TextAlign = ContentAlignment.MiddleLeft;
            lblLocked.Padding = new Padding(8, 0, 8, 0);
            lblLocked.SetBounds(20, 88, 600, 34);
            lblLocked.Visible = false;
            Controls.Add(lblLocked);

            // ---- (A) Encryption at rest ----
            Controls.Add(Header("Encryption at rest", 20, 132, 600));

            chkEncrypt = new CheckBox();
            chkEncrypt.Text = "Encrypt saved captures on this PC (AES-256)";
            chkEncrypt.ForeColor = colFore;
            chkEncrypt.SetBounds(20, 158, 600, 24);
            chkEncrypt.CheckedChanged += new EventHandler(OnEncryptToggle);
            Controls.Add(chkEncrypt);

            Label encHelp = new Label();
            encHelp.Text = "When on, daily files are stored encrypted (.md.enc) and unlocked automatically on " +
                           "your Windows account. Turning it off converts them back to readable Markdown.";
            encHelp.ForeColor = colAccent;
            encHelp.SetBounds(40, 184, 580, 34);
            Controls.Add(encHelp);

            // ---- (B) Backup & restore ----
            Controls.Add(Header("Backup & restore", 20, 228, 600));

            btnExportReadable = NewButton("Export (readable .zip)…", 20, 256, 190, false);
            btnExportReadable.Click += delegate { DoExportReadable(); };
            Controls.Add(btnExportReadable);

            btnExportEncrypted = NewButton("Export encrypted…", 218, 256, 170, false);
            btnExportEncrypted.Click += delegate { DoExportEncrypted(); };
            Controls.Add(btnExportEncrypted);

            btnImport = NewButton("Import…", 396, 256, 120, false);
            btnImport.Click += delegate { DoImport(); };
            Controls.Add(btnImport);

            Label bkHelp = new Label();
            bkHelp.Text = "Export copies your captures elsewhere. Import merges another backup into this " +
                          "library; it adds entries and never overwrites what you already have.";
            bkHelp.ForeColor = colAccent;
            bkHelp.SetBounds(20, 292, 600, 34);
            Controls.Add(bkHelp);

            // ---- (C) Delete old captures (retention) ----
            Controls.Add(Header("Delete old captures", 20, 336, 600));

            chkRetention = new CheckBox();
            chkRetention.Text = "Automatically delete captures older than the age below";
            chkRetention.ForeColor = colFore;
            chkRetention.SetBounds(20, 362, 560, 24);
            chkRetention.CheckedChanged += delegate {
                if (loading) return;
                settings.RetentionEnabled = chkRetention.Checked;
                SafeSave();
                SafeSettingsChanged();
            };
            Controls.Add(chkRetention);

            Label ageLbl = new Label();
            ageLbl.Text = "Age:";
            ageLbl.ForeColor = colFore;
            ageLbl.SetBounds(20, 393, 40, 22);
            Controls.Add(ageLbl);

            cboDays = new ComboBox();
            cboDays.DropDownStyle = ComboBoxStyle.DropDownList;
            cboDays.SetBounds(62, 389, 120, 26);
            cboDays.BackColor = colListBack;
            cboDays.ForeColor = colListFore;
            cboDays.FlatStyle = FlatStyle.Flat;
            for (int i = 0; i < RetentionChoices.Length; i++)
                cboDays.Items.Add(RetentionChoices[i].ToString() + " days");
            cboDays.SelectedIndexChanged += delegate {
                InvalidatePreview();
                if (loading) return;
                settings.RetentionDays = DaysSelected();
                SafeSave();
                SafeSettingsChanged();
            };
            Controls.Add(cboDays);

            btnPreview = NewButton("Preview…", 196, 388, 110, false);
            btnPreview.Click += delegate { DoPreview(); };
            Controls.Add(btnPreview);

            btnDelete = NewButton("Delete permanently…", 316, 388, 200, false);
            btnDelete.BackColor = colWarn;
            btnDelete.Enabled = false;
            btnDelete.Click += delegate { DoDelete(); };
            Controls.Add(btnDelete);

            lblRetention = new Label();
            lblRetention.Text = "Preview shows how many files and entries would be removed before anything is deleted.";
            lblRetention.ForeColor = colAccent;
            lblRetention.SetBounds(20, 424, 600, 40);
            Controls.Add(lblRetention);

            // ---- (D) Lock ----
            Controls.Add(Header("Lock", 20, 476, 600));

            btnLockNow = NewButton("Lock now", 20, 502, 140, true);
            btnLockNow.Click += delegate { DoLockNow(); };
            Controls.Add(btnLockNow);

            Label idleLbl = new Label();
            idleLbl.Text = "Lock automatically after";
            idleLbl.ForeColor = colFore;
            idleLbl.SetBounds(176, 508, 150, 22);
            Controls.Add(idleLbl);

            numIdle = new NumericUpDown();
            numIdle.Minimum = 0;
            numIdle.Maximum = MaxIdleMinutes;
            numIdle.Increment = 5;
            numIdle.SetBounds(326, 504, 70, 26);
            numIdle.BackColor = colListBack;
            numIdle.ForeColor = colListFore;
            numIdle.BorderStyle = BorderStyle.FixedSingle;
            numIdle.ValueChanged += delegate {
                if (loading) return;
                settings.IdleLockMinutes = (int)numIdle.Value;
                SafeSave();
                SafeSettingsChanged();
            };
            Controls.Add(numIdle);

            Label idleLbl2 = new Label();
            idleLbl2.Text = "minutes idle (0 = never)";
            idleLbl2.ForeColor = colAccent;
            idleLbl2.SetBounds(402, 508, 220, 22);
            Controls.Add(idleLbl2);

            // ---- Close ----
            Button closeBtn = NewButton("Close", 510, 556, 110, false);
            closeBtn.DialogResult = DialogResult.OK;
            closeBtn.Click += delegate { Close(); };
            Controls.Add(closeBtn);
            CancelButton = closeBtn; // Esc closes the dialog
        }

        Label Header(string text, int x, int y, int w) {
            Label l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI Semibold", 10.5f);
            l.ForeColor = colFore;
            l.SetBounds(x, y, w, 22);
            return l;
        }

        Button NewButton(string text, int x, int y, int w, bool primary) {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, 30);
            b.FlatStyle = FlatStyle.Flat;
            b.ForeColor = Color.White;
            b.BackColor = primary ? colPrimary : colButton;
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        // -- Settings <-> controls --------------------------------------------

        // Fill every control from the current AppSettings. Runs with change
        // handlers suppressed so loading never writes back or triggers work.
        void ApplySettingsToControls() {
            if (settings == null) return;
            bool prev = loading;
            loading = true;
            try {
                if (chkEncrypt != null) chkEncrypt.Checked = settings.EncryptAtRest;
                if (chkRetention != null) chkRetention.Checked = settings.RetentionEnabled;
                if (cboDays != null) cboDays.SelectedIndex = IndexForDays(settings.RetentionDays);
                if (numIdle != null) numIdle.Value = ClampIdle(settings.IdleLockMinutes);
            } catch {
                // A single bad stored value must never stop the dialog from opening.
            } finally {
                loading = prev;
            }
        }

        void OnSettingsChanged() {
            if (IsDisposed) return;
            if (InvokeRequired) {
                try { BeginInvoke((MethodInvoker)delegate { ApplySettingsToControls(); }); }
                catch { /* handle gone / form closing */ }
                return;
            }
            ApplySettingsToControls();
        }

        static int IndexForDays(int days) {
            for (int i = 0; i < RetentionChoices.Length; i++)
                if (RetentionChoices[i] == days) return i;
            return 1; // default to 30 days
        }

        int DaysSelected() {
            int i = (cboDays == null) ? -1 : cboDays.SelectedIndex;
            if (i < 0 || i >= RetentionChoices.Length) return 30;
            return RetentionChoices[i];
        }

        static decimal ClampIdle(int minutes) {
            if (minutes < 0) return 0m;
            if (minutes > MaxIdleMinutes) return MaxIdleMinutes;
            return minutes;
        }

        // -- (A) Encryption at rest -------------------------------------------

        // The checkbox is the trigger. We confirm, run the conversion on a
        // background thread behind a modal progress dialog, and only then commit
        // the AppSettings flag. The actual .md <-> .md.enc conversion, the key
        // persistence and the MarkdownStore.Protection flip live in the siblings
        // (CaptureProtection / MarkdownStore); this method just orders them and
        // reacts to the result.
        void OnEncryptToggle(object sender, EventArgs e) {
            if (loading) return;
            if (lockedOut) { SetCheckedSuppressed(chkEncrypt, true); return; }

            bool want = chkEncrypt.Checked;
            string ask = want
                ? "Encrypt all saved captures on this PC now?\n\n" +
                  "Your daily files are converted to encrypted form and unlocked automatically " +
                  "on this Windows account."
                : "Turn off encryption and convert your saved captures back to readable files?";
            if (MessageBox.Show(this, ask, Program.AppName,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) {
                SetCheckedSuppressed(chkEncrypt, !want);   // revert the visual toggle
                return;
            }

            bool lo;
            Exception fail;
            int notConv;
            bool ok = RunEncryptConversion(want, out lo, out fail, out notConv);

            if (lo) {
                // Vault key is present but can't be unwrapped on this account: the data
                // stays encrypted and the toggle locks.
                lockedOut = true;
                ShowError("The encrypted data can't be unlocked on this Windows account, " +
                          "so it can't be changed here.");
            } else {
                // Drive the toggle and the saved setting from the real on-disk state, so a
                // partial, cancelled or failed conversion can never leave them out of sync
                // with what is actually encrypted (prevents a wedged toggle).
                lockedOut = false;
                bool enc = VaultIsEncrypted();
                settings.EncryptAtRest = enc;
                SafeSave();
                SetCheckedSuppressed(chkEncrypt, enc);
                SafeSettingsChanged();   // host: rebuild index, re-read protection state

                if (ok) {
                    ShowInfo(want
                        ? "Your captures are now encrypted on this PC."
                        : "Encryption is off. Your captures are readable again.");
                } else if (fail != null) {
                    ShowError((want ? "Could not encrypt: " : "Could not decrypt: ") + Msg(fail) +
                              (enc ? "\n\nYour captures are kept encrypted; nothing was lost."
                                   : "\n\nYour captures are unchanged and readable."));
                } else {
                    // Cancelled, or some files could not be converted; disk was left coherent.
                    ShowInfo(enc
                        ? "Stopped. Your captures are kept encrypted — run it again to turn encryption off."
                        : "Stopped. Your captures are readable — run it again to encrypt them.");
                }
            }

            ApplyLockedState();
        }

        // Runs the encrypt/decrypt conversion on a background thread behind a
        // determinate progress dialog with a cooperative Cancel. Returns true on
        // a clean completion; sets lockedOutResult when CaptureProtection reported
        // a locked-out vault, or failure for any other error.
        bool RunEncryptConversion(bool enable, out bool lockedOutResult, out Exception failure, out int notConverted) {
            lockedOutResult = false;
            failure = null;
            notConverted = 0;
            encCancel = false;

            Form dlg = new Form();
            dlg.Text = Program.AppName;
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
            dlg.ControlBox = false;
            dlg.MaximizeBox = false;
            dlg.MinimizeBox = false;
            dlg.ShowInTaskbar = false;
            dlg.ClientSize = new Size(400, 118);
            dlg.BackColor = colBack;
            dlg.ForeColor = colFore;
            dlg.Font = Font;

            Label status = new Label();
            status.Text = enable ? "Encrypting saved captures…" : "Decrypting saved captures…";
            status.ForeColor = colFore;
            status.SetBounds(16, 14, 368, 20);
            dlg.Controls.Add(status);

            ProgressBar bar = new ProgressBar();
            bar.Style = ProgressBarStyle.Marquee;
            bar.MarqueeAnimationSpeed = 30;
            bar.SetBounds(16, 42, 368, 20);
            dlg.Controls.Add(bar);

            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.SetBounds(300, 74, 84, 30);
            cancel.FlatStyle = FlatStyle.Flat;
            cancel.ForeColor = Color.White;
            cancel.BackColor = colButton;
            cancel.FlatAppearance.BorderSize = 0;
            cancel.Click += delegate {
                encCancel = true;
                cancel.Enabled = false;
                status.Text = "Finishing the current file…";
            };
            dlg.Controls.Add(cancel);

            // Progress callback (worker thread): report done/total and keep going
            // until the user cancels. Marshalled to the UI thread for the controls.
            Func<int, int, bool> onProgress = delegate(int done, int total) {
                try {
                    if (dlg.IsHandleCreated) {
                        dlg.BeginInvoke((MethodInvoker)delegate {
                            if (total > 0) {
                                if (bar.Style != ProgressBarStyle.Continuous)
                                    bar.Style = ProgressBarStyle.Continuous;
                                bar.Maximum = total;
                                int v = done < 0 ? 0 : (done > total ? total : done);
                                bar.Value = v;
                                status.Text = (enable ? "Encrypting " : "Decrypting ") +
                                              done + " / " + total + " day files…";
                            }
                        });
                    }
                } catch { /* dialog closing */ }
                return !encCancel;
            };

            bool lo = false;
            Exception fail = null;
            int notConv = 0;
            Thread t = new Thread(delegate() {
                try {
                    if (enable) {
                        // Reuse a key left by an earlier interrupted enable rather than
                        // throwing "already enabled"; otherwise create one.
                        if (!CaptureProtection.KeyExists()) CaptureProtection.Enable();
                        notConv = MarkdownStore.EncryptAllToEnc(onProgress); // flips Protection ON only when fully clean
                        if (notConv != 0) {
                            // Partial, cancelled or failed: roll back to a clean plaintext
                            // state so the toggle is never wedged half-encrypted. Only drop
                            // the key once no encrypted day remains.
                            try { MarkdownStore.DecryptAllToMd(null); } catch { }
                            if (!MarkdownStore.HasEncryptedDays()) {
                                try { CaptureProtection cpr = CaptureProtection.Unlock(); if (cpr != null) cpr.Disable(); } catch { }
                            }
                        }
                    } else {
                        CaptureProtection cp = CaptureProtection.Unlock(); // throws if locked-out
                        notConv = MarkdownStore.DecryptAllToMd(onProgress);
                        if (cp != null && notConv == 0 && !MarkdownStore.HasEncryptedDays()) {
                            cp.Disable();                        // clear Protection + delete key
                        } else if (cp != null && MarkdownStore.HasEncryptedDays()) {
                            // Some day(s) could not be decrypted: keep the key (so they stay
                            // recoverable) and keep the vault coherently encrypted.
                            MarkdownStore.Protection = cp;
                        }
                    }
                } catch (CaptureProtectionException e) {
                    lo = true; fail = e;
                } catch (Exception e) {
                    fail = e;
                }
                try {
                    if (dlg.IsHandleCreated)
                        dlg.BeginInvoke((MethodInvoker)delegate { try { dlg.Close(); } catch { } });
                } catch { }
            });
            t.IsBackground = true;
            t.Name = "PrivacyEncryptConversion";
            dlg.Shown += delegate { t.Start(); };

            using (dlg) { dlg.ShowDialog(this); }

            lockedOutResult = lo;
            failure = fail;
            notConverted = notConv;
            return fail == null && !lo && notConv == 0;
        }

        // True when new captures will be encrypted (a usable key is active). Used to
        // reconcile the toggle/setting with the real on-disk state after a conversion.
        bool VaultIsEncrypted() {
            try { return MarkdownStore.Protection != null; } catch { return false; }
        }

        // On open: if the vault key exists but can't be unwrapped on this account,
        // flag it so the banner shows and data operations are disabled.
        void ProbeProtection() {
            lockedOut = false;
            try {
                if (CaptureProtection.KeyExists())
                    CaptureProtection.Unlock();   // null when disabled; throws when locked-out
            } catch (CaptureProtectionException) {
                lockedOut = true;
            } catch {
                // Any other probe error: treat as not locked-out; real operations
                // will surface their own errors with clear messages.
            }
        }

        // Reflect the locked-out state: show the banner and disable every action
        // that needs the capture key (reading .md.enc). Lock-now and idle minutes
        // stay available because they never touch encrypted content.
        void ApplyLockedState() {
            bool en = !lockedOut;
            if (chkEncrypt != null) {
                if (lockedOut) SetCheckedSuppressed(chkEncrypt, true);
                chkEncrypt.Enabled = en;
            }
            if (btnExportReadable != null) btnExportReadable.Enabled = en;
            if (btnExportEncrypted != null) btnExportEncrypted.Enabled = en;
            if (btnImport != null) btnImport.Enabled = en;
            if (btnPreview != null) btnPreview.Enabled = en;
            if (btnDelete != null) btnDelete.Enabled = en && lastPreview != null && lastPreview.FileCount > 0;
            if (lblLocked != null) lblLocked.Visible = lockedOut;
        }

        void SetCheckedSuppressed(CheckBox c, bool value) {
            if (c == null) return;
            bool prev = loading;
            loading = true;
            try { c.Checked = value; } finally { loading = prev; }
        }

        // -- (B) Backup & restore ---------------------------------------------

        void DoExportReadable() {
            string path = AskSavePath("Backup archive (*.zip)|*.zip", DefaultBackupName(".zip"));
            if (path == null) return;
            Exception err = null;
            RunWithWait("Exporting…", delegate {
                try { BackupArchive.Export(path, null); }
                catch (Exception e) { err = e; }
            });
            if (err != null) ShowError("Export failed: " + Msg(err));
            else ShowInfo("Saved a readable backup to:\n\n" + path);
        }

        void DoExportEncrypted() {
            string pass;
            if (!PromptPassphrase(
                    "Choose a password for this encrypted backup (at least " + MinPassphrase +
                    " characters). You'll need it to restore. It is never stored.",
                    true, out pass))
                return;

            string path = AskSavePath("Encrypted backup (*.trbackup)|*.trbackup", DefaultBackupName(".trbackup"));
            if (path == null) return;

            Exception err = null;
            RunWithWait("Encrypting…", delegate {
                try { BackupArchive.Export(path, pass); }
                catch (Exception e) { err = e; }
            });
            if (err != null) ShowError("Encrypted export failed: " + Msg(err));
            else ShowInfo("Saved an encrypted backup to:\n\n" + path);
        }

        void DoImport() {
            string path = AskOpenPath();
            if (path == null) return;

            string pass = null;
            ImportResult preview = null;
            Exception err = null;

            RunWithWait("Reading backup…", delegate {
                try { preview = BackupArchive.Preview(path, null); }
                catch (Exception e) { err = e; preview = null; }
            });

            // An encrypted archive either threw above or reported Encrypted; in
            // both cases ask for the password and preview again with it.
            if (preview == null || preview.Encrypted) {
                if (!PromptPassphrase("This backup needs its password to restore.", false, out pass)
                        || string.IsNullOrEmpty(pass)) {
                    if (preview == null) ShowInfo("Import cancelled.");
                    return;
                }
                err = null;
                RunWithWait("Reading backup…", delegate {
                    try { preview = BackupArchive.Preview(path, pass); }
                    catch (Exception e) { err = e; preview = null; }
                });
            }

            if (preview == null) {
                ShowError("Could not read this backup. It may need a different password, " +
                          "or it isn't a TypingRecorder backup.\n\n" + Msg(err));
                return;
            }

            string ask = "This backup would add:\n\n" +
                         "   • " + preview.DaysMerged + " day(s)\n" +
                         "   • " + preview.EntriesAdded + " new entr" + (preview.EntriesAdded == 1 ? "y" : "ies") + "\n" +
                         "   • " + preview.EntriesSkipped + " already-present entr" + (preview.EntriesSkipped == 1 ? "y" : "ies") + " skipped\n" +
                         "   • " + preview.TombstonesApplied + " deletion(s) applied\n\n" +
                         "Import merges into your library and never overwrites existing captures. Continue?";
            if (MessageBox.Show(this, ask, Program.AppName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            ImportResult result = null;
            err = null;
            RunWithWait("Importing…", delegate {
                try { result = BackupArchive.Import(path, pass); }
                catch (Exception e) { err = e; result = null; }
            });

            if (result == null) {
                ShowError("Import failed: " + Msg(err));
                return;
            }

            SafeSettingsChanged();   // host: CaptureIndex.BeginBuild to show the merged entries
            ShowInfo("Imported " + result.EntriesAdded + " new entr" + (result.EntriesAdded == 1 ? "y" : "ies") +
                     " across " + result.DaysMerged + " day(s). " +
                     result.EntriesSkipped + " already present; " +
                     result.TombstonesApplied + " deletion(s) applied.");
        }

        // Modal password prompt (one field, or two to confirm). Returns false on
        // cancel. The entered value is handed back and never stored or logged.
        bool PromptPassphrase(string promptText, bool confirmTwice, out string result) {
            result = null;
            string[] holder = new string[1];

            Form dlg = new Form();
            dlg.Text = Program.AppName + " — backup password";
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
            dlg.MaximizeBox = false;
            dlg.MinimizeBox = false;
            dlg.ShowInTaskbar = false;
            dlg.ClientSize = new Size(440, confirmTwice ? 214 : 176);
            dlg.BackColor = colBack;
            dlg.ForeColor = colFore;
            dlg.Font = Font;

            Label info = new Label();
            info.Text = promptText;
            info.ForeColor = colFore;
            info.SetBounds(16, 14, 408, 48);
            dlg.Controls.Add(info);

            Label l1 = new Label();
            l1.Text = "Password";
            l1.ForeColor = colAccent;
            l1.SetBounds(16, 70, 120, 20);
            dlg.Controls.Add(l1);

            TextBox pw = NewPasswordBox(16, 92, 408);
            dlg.Controls.Add(pw);

            TextBox pw2 = null;
            int okY = 128;
            if (confirmTwice) {
                Label l2 = new Label();
                l2.Text = "Confirm password";
                l2.ForeColor = colAccent;
                l2.SetBounds(16, 124, 200, 20);
                dlg.Controls.Add(l2);

                pw2 = NewPasswordBox(16, 146, 408);
                dlg.Controls.Add(pw2);
                okY = 178;
            }

            Label error = new Label();
            error.ForeColor = colWarnFore;
            error.SetBounds(16, okY - 22, 408, 20);
            error.Visible = false;
            dlg.Controls.Add(error);

            Button ok = new Button();
            ok.Text = "OK";
            ok.SetBounds(256, okY, 80, 30);
            ok.FlatStyle = FlatStyle.Flat;
            ok.ForeColor = Color.White;
            ok.BackColor = colPrimary;
            ok.FlatAppearance.BorderSize = 0;
            ok.DialogResult = DialogResult.None;   // validate before closing
            TextBox confirmBox = pw2;
            ok.Click += delegate {
                string p = pw.Text == null ? "" : pw.Text;
                if (p.Length < MinPassphrase || p.Length > MaxPassphrase) {
                    error.Text = "Must be " + MinPassphrase + "–" + MaxPassphrase + " characters.";
                    error.Visible = true;
                    return;
                }
                if (confirmBox != null && p != (confirmBox.Text == null ? "" : confirmBox.Text)) {
                    error.Text = "The two entries don't match.";
                    error.Visible = true;
                    return;
                }
                holder[0] = p;
                dlg.DialogResult = DialogResult.OK;   // closes the dialog
            };
            dlg.Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.SetBounds(344, okY, 80, 30);
            cancel.FlatStyle = FlatStyle.Flat;
            cancel.ForeColor = Color.White;
            cancel.BackColor = colButton;
            cancel.FlatAppearance.BorderSize = 0;
            cancel.DialogResult = DialogResult.Cancel;
            dlg.Controls.Add(cancel);

            dlg.AcceptButton = ok;
            dlg.CancelButton = cancel;

            using (dlg) {
                if (dlg.ShowDialog(this) == DialogResult.OK) {
                    result = holder[0];
                    return true;
                }
            }
            return false;
        }

        TextBox NewPasswordBox(int x, int y, int w) {
            TextBox t = new TextBox();
            t.SetBounds(x, y, w, 26);
            t.BackColor = colListBack;
            t.ForeColor = colListFore;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.UseSystemPasswordChar = true;
            return t;
        }

        string AskSavePath(string filter, string defaultName) {
            try {
                using (SaveFileDialog d = new SaveFileDialog()) {
                    d.Title = "Save backup";
                    d.Filter = filter;
                    d.FileName = defaultName;
                    d.OverwritePrompt = true;
                    d.RestoreDirectory = true;
                    try { d.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); }
                    catch { }
                    IWin32Window owner = (IsHandleCreated && Visible) ? this : null;
                    if (d.ShowDialog(owner) == DialogResult.OK) return d.FileName;
                }
            } catch { }
            return null;
        }

        string AskOpenPath() {
            try {
                using (OpenFileDialog d = new OpenFileDialog()) {
                    d.Title = "Import backup";
                    d.Filter = "Backups (*.zip;*.trbackup)|*.zip;*.trbackup|All files (*.*)|*.*";
                    d.CheckFileExists = true;
                    d.Multiselect = false;
                    d.RestoreDirectory = true;
                    try { d.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); }
                    catch { }
                    IWin32Window owner = (IsHandleCreated && Visible) ? this : null;
                    if (d.ShowDialog(owner) == DialogResult.OK) return d.FileName;
                }
            } catch { }
            return null;
        }

        static string DefaultBackupName(string ext) {
            return "TypingRecorder-backup-" + DateTime.Now.ToString("yyyy-MM-dd") + ext;
        }

        // -- (C) Retention -----------------------------------------------------

        void DoPreview() {
            if (lockedOut) return;
            int days = DaysSelected();
            RetentionPreview pv = null;
            Exception err = null;
            RunWithWait("Scanning captures…", delegate {
                try { pv = RetentionPolicy.Preview(days); }
                catch (Exception e) { err = e; pv = null; }
            });

            if (pv == null) {
                InvalidatePreview();
                SetRetention("Could not scan captures: " + Msg(err));
                return;
            }

            lastPreview = pv;
            if (pv.FileCount <= 0) {
                if (btnDelete != null) btnDelete.Enabled = false;
                SetRetention("Nothing to delete — no captures are older than " + days + " days.");
            } else {
                if (btnDelete != null) btnDelete.Enabled = !lockedOut;
                string oldest = string.IsNullOrEmpty(pv.OldestDayKey) ? "?" : pv.OldestDayKey;
                string cutoff = string.IsNullOrEmpty(pv.CutoffDayKey) ? "?" : pv.CutoffDayKey;
                SetRetention("Will delete " + pv.FileCount + " day file(s) / " + pv.EntryCount +
                             " entr" + (pv.EntryCount == 1 ? "y" : "ies") + ", from " + oldest +
                             " (older than " + cutoff + "). This cannot be undone.");
            }
        }

        void DoDelete() {
            if (lockedOut) return;
            RetentionPreview pv = lastPreview;
            if (pv == null || pv.FileCount <= 0) { ShowInfo("Run Preview first."); return; }

            string ask = "Permanently delete " + pv.FileCount + " day file(s) (" + pv.EntryCount +
                         " entries) from disk?\n\nThis removes the captured text and cannot be undone.";
            if (MessageBox.Show(this, ask, Program.AppName, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            int deleted = 0;
            Exception err = null;
            RunWithWait("Deleting…", delegate {
                try { deleted = RetentionPolicy.Apply(pv); }
                catch (Exception e) { err = e; }
            });

            InvalidatePreview();
            if (err != null) {
                SetRetention("Delete failed: " + Msg(err));
                return;
            }
            if (deleted <= 0) {
                SetRetention("Nothing was deleted — the captures changed since preview. Please preview again.");
                return;
            }
            SetRetention("Deleted " + deleted + " day file(s).");
            SafeSettingsChanged();   // host: prune the overlay + rebuild the index
        }

        void InvalidatePreview() {
            lastPreview = null;
            if (btnDelete != null) btnDelete.Enabled = false;
        }

        void SetRetention(string text) {
            if (lblRetention != null) lblRetention.Text = Clip(text, 400);
        }

        // -- (D) Lock ----------------------------------------------------------

        void DoLockNow() {
            SafeLockNow();        // host stops recording, clears sensitive UI, hides to tray
            try { Close(); }      // dismiss this dialog; the vault is now locked
            catch { }
        }

        // -- Shared background-wait helper -------------------------------------

        // Runs 'work' on a background thread behind a small modal marquee dialog
        // and returns when it finishes. 'work' must set its own result/err locals
        // and touch NO controls (it runs off the UI thread).
        void RunWithWait(string message, ThreadStart work) {
            Form dlg = new Form();
            dlg.Text = Program.AppName;
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
            dlg.ControlBox = false;
            dlg.MaximizeBox = false;
            dlg.MinimizeBox = false;
            dlg.ShowInTaskbar = false;
            dlg.ClientSize = new Size(360, 92);
            dlg.BackColor = colBack;
            dlg.ForeColor = colFore;
            dlg.Font = Font;

            Label l = new Label();
            l.Text = message;
            l.ForeColor = colFore;
            l.SetBounds(16, 16, 328, 20);
            dlg.Controls.Add(l);

            ProgressBar pb = new ProgressBar();
            pb.Style = ProgressBarStyle.Marquee;
            pb.MarqueeAnimationSpeed = 30;
            pb.SetBounds(16, 44, 328, 20);
            dlg.Controls.Add(pb);

            Thread t = new Thread(delegate() {
                try { if (work != null) work(); } catch { }
                try {
                    if (dlg.IsHandleCreated)
                        dlg.BeginInvoke((MethodInvoker)delegate { try { dlg.Close(); } catch { } });
                } catch { }
            });
            t.IsBackground = true;
            t.Name = "PrivacyBackgroundWork";
            dlg.Shown += delegate { t.Start(); };

            using (dlg) { dlg.ShowDialog(this); }
        }

        // -- Small helpers -----------------------------------------------------

        void SafeSave() {
            try { settings.Save(); } catch { }
        }

        void SafeSettingsChanged() {
            Action h = settingsChanged;
            if (h != null) { try { h(); } catch { } }
        }

        void SafeLockNow() {
            Action h = lockNow;
            if (h != null) { try { h(); } catch { } }
        }

        void ShowInfo(string text) {
            try { MessageBox.Show(this, text, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information); }
            catch { }
        }

        void ShowError(string text) {
            try { MessageBox.Show(this, text, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            catch { }
        }

        static string Msg(Exception e) {
            if (e == null) return "";
            return Clip(e.Message, 300);
        }

        static string Clip(string s, int max) {
            if (s == null) return "";
            if (s.Length <= max) return s;
            return s.Substring(0, max) + "…";
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                try { if (settings != null) settings.Changed -= OnSettingsChanged; }
                catch { }
            }
            base.Dispose(disposing);
        }
    }
}
