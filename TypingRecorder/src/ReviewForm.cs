// The end-of-day review window and the single integration seam for the optional
// cloud-AI path (Phase 6). It lists a day's captured prompts (or one entry),
// shows the RAW original read-only alongside offline proofreading suggestions,
// and offers an optional, per-request-consented, cancellable "improve with AI"
// step whose output is kept strictly separate from the raw evidence.
//
// Privacy / correctness guarantees enforced here:
//   * The raw body is loaded read-only via CaptureIndex.GetBody and is NEVER
//     modified. This form never calls a write path (no MarkdownStore.Append, no
//     overlay mutation), so the immutable captured evidence cannot be upgraded or
//     rewritten. The AI draft lives only in a read-only box and is copy-out only;
//     it is never written back to the .md and no other window is touched.
//   * The AI step is off unless AiSettingsStore.Load().Enabled, is bounded to
//     1..12,000 chars, always shows the AiPreviewDialog (preview + fresh consent)
//     before anything leaves the machine, and runs on a background thread so the
//     UI never blocks on the network. Any in-flight request is cancelled on
//     Cancel, on session lock/logoff, and on close/dispose.
//   * All captured and AI-returned text is rendered as plain text: TextBoxes do
//     not interpret mnemonics, and the two ListBoxes are owner-drawn with
//     TextFormatFlags.NoPrefix so an '&' in captured content is never a mnemonic.
//
// Threading: body hydration + offline proofreading run on a ThreadPool thread and
// are marshalled back with BeginInvoke using the stale-generation guard copied
// from LibraryPanel.LoadDetail; a newer selection or a newer AI request drops the
// older result. One AiClient is created per form; the client's rate window and
// single-in-flight gate are shared statically across entry points (see the P6
// correction), so this form only needs to hold one instance.
//
// C# 5 / .NET Framework 4.7.2 (csc.exe): classic get/set, string concatenation
// (no interpolation), no expression-bodied members, no auto-property initializers,
// no tuples, no pattern matching, no null-conditional. Ternary ?: and null-
// coalescing ?? are used where helpful. Dark palette matches the rest of the app.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TypingRecorder {

    internal sealed class ReviewForm : Form {

        // -- limits ------------------------------------------------------------
        const int PageLimit = 5000;     // matches the capture index result cap
        const int MaxAiChars = 12000;   // ai.ts bound: 1..12,000 characters

        // -- palette (matches LibraryPanel / AiSettingsForm / ConsentForm) -----
        readonly Color colBack   = Color.FromArgb(24, 26, 31);
        readonly Color colPanel  = Color.FromArgb(30, 33, 40);
        readonly Color colField  = Color.FromArgb(18, 20, 24);
        readonly Color colText   = Color.FromArgb(220, 226, 234);
        readonly Color colDim    = Color.FromArgb(150, 160, 175);
        readonly Color colHead   = Color.FromArgb(170, 182, 198);
        readonly Color colAccent = Color.FromArgb(46, 120, 210);
        readonly Color colSel    = Color.FromArgb(46, 74, 110);
        readonly Color colBtn    = Color.FromArgb(52, 56, 64);

        // -- collaborators -----------------------------------------------------
        readonly CaptureIndex index;
        AiClient aiClient;

        // -- controls ----------------------------------------------------------
        SplitContainer split;
        ListBox entryList;
        TextBox rawBox, workingBox, improvedBox;
        ListBox suggList;
        ComboBox actionCombo;
        Button improveBtn, cancelBtn, settingsBtn, copyWorkingBtn, copyImprovedBtn;
        Label statusLabel;
        FlowLayoutPanel footer;

        // -- owned resources (disposed on Dispose) -----------------------------
        Font labelFont, monoFont;

        // -- state -------------------------------------------------------------
        string currentBody;             // exact, unmodified raw body of the selection
        List<ProofIssue> issues;        // offline suggestions for the current body
        int loadGen;                    // bumped per selection; stale body loads dropped
        int aiGen;                      // bumped per AI request / abort; stale results dropped
        bool aiBusy;                    // an AI request is in flight

        // ===================================================================
        //  Construction
        // ===================================================================

        /// <summary>Day mode: review every captured prompt from one day.</summary>
        internal ReviewForm(CaptureIndex index, string dayKey) {
            this.index = index;
            InitCommon(string.IsNullOrEmpty(dayKey) ? "Review" : "Review (" + dayKey + ")");
            LoadDayEntries(dayKey);
        }

        /// <summary>Single mode: review one captured entry.</summary>
        internal ReviewForm(CaptureIndex index, EntryMeta single) {
            this.index = index;
            InitCommon("Review (one entry)");
            if (single != null) entryList.Items.Add(new EntryItem(single));
        }

        void InitCommon(string caption) {
            aiClient = new AiClient();

            Text = "TypingRecorder — " + caption;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1040, 760);
            MinimumSize = new Size(780, 560);
            BackColor = colBack;
            ForeColor = colText;
            Font = new Font("Segoe UI", 9.75f);

            labelFont = new Font("Segoe UI Semibold", 9.75f);
            monoFont = new Font("Consolas", 9.75f);

            BuildUi();

            // Cancel any in-flight AI request if the workstation locks or the user
            // logs off, so captured text in flight is abandoned, not left pending.
            try { SystemEvents.SessionSwitch += OnSessionSwitch; } catch { }
        }

        void LoadDayEntries(string dayKey) {
            if (index == null || string.IsNullOrEmpty(dayKey)) return;
            CaptureQuery q = new CaptureQuery();
            q.DayKey = dayKey;
            q.Sort = SortMode.Oldest;       // review oldest-first
            q.MaxResults = PageLimit;
            QueryResult res = null;
            try { res = index.Query(q); } catch { res = null; }
            if (res == null || res.Rows == null) return;
            for (int i = 0; i < res.Rows.Count; i++) {
                Row r = res.Rows[i];
                if (r == null || r.IsHeader || r.Entry == null) continue;
                entryList.Items.Add(new EntryItem(r.Entry));
            }
        }

        // ===================================================================
        //  UI construction
        // ===================================================================
        void BuildUi() {
            split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Orientation = Orientation.Vertical;
            split.BackColor = colPanel;
            split.Panel1.BackColor = colPanel;
            split.Panel2.BackColor = colBack;
            split.SplitterWidth = 6;
            // Min sizes throw if the container is not yet sized; apply best-effort now
            // and again in OnShown once the form has its real width.
            try { split.Panel1MinSize = 240; split.Panel2MinSize = 470; } catch { }

            // --- left: captured prompt list --------------------------------
            Label leftHead = MakeSectionLabel("Captured prompts");
            leftHead.Dock = DockStyle.Top;
            leftHead.AutoSize = false;
            leftHead.Height = 26;
            leftHead.Padding = new Padding(8, 5, 4, 0);

            entryList = new ListBox();
            entryList.Dock = DockStyle.Fill;
            entryList.BorderStyle = BorderStyle.None;
            entryList.BackColor = colField;
            entryList.ForeColor = colText;
            entryList.IntegralHeight = false;
            entryList.DrawMode = DrawMode.OwnerDrawFixed;
            entryList.ItemHeight = 24;
            entryList.DrawItem += OnDrawListItem;
            entryList.SelectedIndexChanged += OnEntrySelected;

            split.Panel1.Controls.Add(entryList);  // Fill first
            split.Panel1.Controls.Add(leftHead);   // then Top

            // --- right: detail grid ----------------------------------------
            split.Panel2.Controls.Add(BuildDetailGrid());

            // --- footer: privacy note + Close ------------------------------
            footer = new FlowLayoutPanel();
            footer.Dock = DockStyle.Bottom;
            footer.Height = 46;
            footer.FlowDirection = FlowDirection.RightToLeft;
            footer.WrapContents = false;
            footer.BackColor = colPanel;
            footer.Padding = new Padding(8, 8, 12, 8);

            Button closeBtn = MakeButton("Close", 110, colBtn);
            closeBtn.Click += OnCloseClick;
            footer.Controls.Add(closeBtn);   // rightmost in a right-to-left flow

            Label note = new Label();
            note.AutoSize = true;
            note.ForeColor = colDim;
            note.Margin = new Padding(12, 11, 6, 6);
            note.Text = "Your text stays on this PC. AI review is optional and only sends when you confirm it.";
            footer.Controls.Add(note);

            Controls.Add(split);    // Fill first
            Controls.Add(footer);   // then Bottom
        }

        TableLayoutPanel BuildDetailGrid() {
            TableLayoutPanel g = new TableLayoutPanel();
            g.Dock = DockStyle.Fill;
            g.BackColor = colBack;
            g.ColumnCount = 1;
            g.RowCount = 9;
            g.Padding = new Padding(12, 8, 12, 8);
            g.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            g.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));   // 0 raw label
            g.RowStyles.Add(new RowStyle(SizeType.Percent, 30f));    // 1 raw box
            g.RowStyles.Add(new RowStyle(SizeType.Absolute, 34f));   // 2 working header
            g.RowStyles.Add(new RowStyle(SizeType.Percent, 30f));    // 3 working box
            g.RowStyles.Add(new RowStyle(SizeType.Absolute, 24f));   // 4 suggestions label
            g.RowStyles.Add(new RowStyle(SizeType.Absolute, 104f));  // 5 suggestions list
            g.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));   // 6 ai row
            g.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f));   // 7 improved header
            g.RowStyles.Add(new RowStyle(SizeType.Percent, 40f));    // 8 improved box

            // 0 — raw label
            g.Controls.Add(MakeSectionLabel("Raw (original, unchanged)"), 0, 0);

            // 1 — raw body (read-only, never modified)
            rawBox = MakeTextArea(true);
            g.Controls.Add(rawBox, 0, 1);

            // 2 — working-copy header + copy button
            FlowLayoutPanel wh = MakeRowPanel();
            Label wl = MakeSectionLabel("Working copy (edit freely — never saved back)");
            wl.Margin = new Padding(0, 8, 10, 0);
            wh.Controls.Add(wl);
            copyWorkingBtn = MakeButton("Copy working copy", 150, colBtn);
            copyWorkingBtn.Click += OnCopyWorking;
            wh.Controls.Add(copyWorkingBtn);
            g.Controls.Add(wh, 0, 2);

            // 3 — working copy (editable; for manual fixes, copy-out only)
            workingBox = MakeTextArea(false);
            g.Controls.Add(workingBox, 0, 3);

            // 4 — suggestions label
            g.Controls.Add(MakeSectionLabel("Suggestions (offline)"), 0, 4);

            // 5 — offline proofreading suggestions
            suggList = new ListBox();
            suggList.Dock = DockStyle.Fill;
            suggList.BorderStyle = BorderStyle.FixedSingle;
            suggList.BackColor = colField;
            suggList.ForeColor = colText;
            suggList.IntegralHeight = false;
            suggList.DrawMode = DrawMode.OwnerDrawFixed;
            suggList.ItemHeight = 22;
            suggList.DrawItem += OnDrawListItem;
            suggList.Margin = new Padding(0, 2, 0, 6);
            g.Controls.Add(suggList, 0, 5);

            // 6 — AI action row
            FlowLayoutPanel ar = MakeRowPanel();

            actionCombo = new ComboBox();
            actionCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            actionCombo.FlatStyle = FlatStyle.Flat;
            actionCombo.Width = 190;
            actionCombo.Margin = new Padding(0, 6, 8, 6);
            actionCombo.BackColor = colPanel;
            actionCombo.ForeColor = colText;
            actionCombo.Items.Add(new ActionItem(AiAction.Improve, AiActions.Label(AiAction.Improve)));
            actionCombo.Items.Add(new ActionItem(AiAction.Rewrite, AiActions.Label(AiAction.Rewrite)));
            actionCombo.Items.Add(new ActionItem(AiAction.Summarize, AiActions.Label(AiAction.Summarize)));
            actionCombo.Items.Add(new ActionItem(AiAction.Structure, AiActions.Label(AiAction.Structure)));
            actionCombo.SelectedIndex = 0;
            ar.Controls.Add(actionCombo);

            improveBtn = MakeButton("Improve with AI…", 150, colAccent);
            improveBtn.Enabled = false;
            improveBtn.Click += OnImprove;
            ar.Controls.Add(improveBtn);

            cancelBtn = MakeButton("Cancel", 90, colBtn);
            cancelBtn.Visible = false;
            cancelBtn.Click += OnCancelAi;
            ar.Controls.Add(cancelBtn);

            settingsBtn = MakeButton("AI settings…", 110, colBtn);
            settingsBtn.Click += OnAiSettings;
            ar.Controls.Add(settingsBtn);

            statusLabel = new Label();
            statusLabel.AutoSize = true;
            statusLabel.ForeColor = colDim;
            statusLabel.Margin = new Padding(10, 11, 4, 6);
            statusLabel.Text = "";
            ar.Controls.Add(statusLabel);

            g.Controls.Add(ar, 0, 6);

            // 7 — improved header + copy button
            FlowLayoutPanel ih = MakeRowPanel();
            Label il = MakeSectionLabel("Improved (AI draft — review before use)");
            il.Margin = new Padding(0, 8, 10, 0);
            ih.Controls.Add(il);
            copyImprovedBtn = MakeButton("Copy improved", 130, colBtn);
            copyImprovedBtn.Enabled = false;
            copyImprovedBtn.Click += OnCopyImproved;
            ih.Controls.Add(copyImprovedBtn);
            g.Controls.Add(ih, 0, 7);

            // 8 — improved draft (read-only; copy-out only, never saved)
            improvedBox = MakeTextArea(true);
            g.Controls.Add(improvedBox, 0, 8);

            return g;
        }

        // -- small builders ----------------------------------------------------
        Label MakeSectionLabel(string text) {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Font = labelFont;
            l.ForeColor = colHead;
            l.Margin = new Padding(0, 4, 0, 2);
            return l;
        }

        TextBox MakeTextArea(bool readOnly) {
            TextBox t = new TextBox();
            t.Multiline = true;
            t.ReadOnly = readOnly;
            t.ScrollBars = ScrollBars.Both;
            t.WordWrap = false;
            t.Dock = DockStyle.Fill;
            t.BackColor = colField;
            t.ForeColor = readOnly ? Color.FromArgb(205, 214, 224) : colText;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Font = monoFont;
            t.Margin = new Padding(0, 2, 0, 8);
            t.Text = "";
            return t;
        }

        FlowLayoutPanel MakeRowPanel() {
            FlowLayoutPanel f = new FlowLayoutPanel();
            f.Dock = DockStyle.Fill;
            f.FlowDirection = FlowDirection.LeftToRight;
            f.WrapContents = false;
            f.BackColor = colBack;
            f.Margin = new Padding(0);
            f.Padding = new Padding(0);
            return f;
        }

        Button MakeButton(string text, int width, Color back) {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = false;
            b.Width = width;
            b.Height = 28;
            b.Margin = new Padding(0, 4, 8, 4);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.UseVisualStyleBackColor = false;
            return b;
        }

        // ===================================================================
        //  Initial selection (deferred until the handle exists so BeginInvoke
        //  in the background loader has a window to marshal back to).
        // ===================================================================
        protected override void OnLoad(EventArgs e) {
            base.OnLoad(e);
            // The form is sized now, so the split min sizes / position apply safely.
            try {
                if (split != null && split.Width > 240 + 470 + split.SplitterWidth) {
                    split.Panel1MinSize = 240;
                    split.Panel2MinSize = 470;
                    split.SplitterDistance = Math.Max(240, split.Width / 3);
                }
            } catch { }
            if (entryList.Items.Count > 0) {
                if (entryList.SelectedIndex < 0) entryList.SelectedIndex = 0; // fires OnEntrySelected
                else LoadSelected();
            } else {
                LoadSelected(); // empty state
            }
        }

        // ===================================================================
        //  Selection -> raw body + offline suggestions (background load)
        // ===================================================================
        void OnEntrySelected(object sender, EventArgs e) {
            LoadSelected();
        }

        EntryMeta SelectedEntry() {
            EntryItem it = entryList.SelectedItem as EntryItem;
            return it == null ? null : it.Entry;
        }

        void LoadSelected() {
            // A new selection invalidates any pending AI draft display.
            improvedBox.Text = "";
            copyImprovedBtn.Enabled = false;
            statusLabel.Text = "";

            EntryMeta entry = SelectedEntry();
            if (entry == null || index == null) {
                currentBody = null;
                issues = null;
                rawBox.Text = "";
                workingBox.Text = "";
                suggList.Items.Clear();
                improveBtn.Enabled = false;
                return;
            }

            int gen = ++loadGen;
            EntryMeta captured = entry;
            currentBody = null;
            improveBtn.Enabled = false;
            rawBox.Text = "Loading…";
            workingBox.Text = "";
            suggList.Items.Clear();

            ThreadPool.QueueUserWorkItem(delegate {
                string body = null;
                try { body = index.GetBody(captured); } catch { }
                if (body == null) body = "";

                bool truncated = false;
                List<ProofIssue> localIssues = null;
                try { localIssues = ProofReader.Check(body, out truncated); }
                catch { localIssues = new List<ProofIssue>(); }
                if (localIssues == null) localIssues = new List<ProofIssue>();

                if (IsDisposed) return;
                string fBody = body;
                List<ProofIssue> fIssues = localIssues;
                bool fTrunc = truncated;
                try {
                    BeginInvoke((MethodInvoker)delegate {
                        if (gen != loadGen || IsDisposed) return; // a newer selection won
                        currentBody = fBody;
                        issues = fIssues;
                        string disp = NormalizeNewlines(fBody);
                        rawBox.Text = disp;
                        rawBox.SelectionStart = 0; rawBox.SelectionLength = 0;
                        workingBox.Text = disp;
                        workingBox.SelectionStart = 0; workingBox.SelectionLength = 0;
                        PopulateSuggestions(fIssues, fTrunc);
                        UpdateAiEnabled();
                    });
                } catch { }
            });
        }

        void PopulateSuggestions(List<ProofIssue> list, bool truncated) {
            suggList.Items.Clear();
            if (truncated)
                suggList.Items.Add("(only the first 12,000 characters were checked)");
            if (list == null || list.Count == 0) {
                if (!truncated) suggList.Items.Add("No offline suggestions — this text looks clean.");
                return;
            }
            for (int i = 0; i < list.Count; i++) {
                ProofIssue p = list[i];
                if (p == null) continue;
                suggList.Items.Add(IssueLine(p));
            }
        }

        // ===================================================================
        //  AI improve path (opt-in, preview + consent, cancellable)
        // ===================================================================
        void OnImprove(object sender, EventArgs e) {
            if (aiBusy) return;
            string body = currentBody;
            if (string.IsNullOrEmpty(body)) return;
            if (body.Length > MaxAiChars) {
                ShowInfo("This text is longer than 12,000 characters, the limit for AI review.");
                return;
            }

            AiSettings settings = null;
            try { settings = AiSettingsStore.Load(); } catch { settings = null; }
            if (settings == null || !settings.Enabled) {
                ShowInfo("AI review is off. Open \"AI settings…\" to turn it on and add a key.");
                return;
            }

            AiRequest req = new AiRequest();
            req.Action = SelectedAction();
            req.SourceText = body;
            req.StyleText = null;   // the recorder holds no writing profile

            string error = null;
            AiPreparation prep = null;
            try { prep = aiClient.Prepare(req, settings, out error); }
            catch { prep = null; error = "The request could not be prepared."; }
            if (prep == null) {
                ShowInfo(string.IsNullOrEmpty(error) ? "The request could not be prepared." : error);
                return;
            }

            // Preview exactly what would leave the machine, with this session's
            // offline review digest, and require a fresh explicit consent.
            string digest;
            try { digest = ProofReader.Digest(issues == null ? new List<ProofIssue>() : issues); }
            catch { digest = ""; }
            string host = prep.EndpointHost;
            if (string.IsNullOrEmpty(host)) host = DeriveHost();

            DialogResult dr = DialogResult.Cancel;
            try {
                AiPreviewDialog dlg = new AiPreviewDialog(prep, digest, host);
                try { dr = dlg.ShowDialog(this); }
                finally { dlg.Dispose(); }
            } catch { dr = DialogResult.Cancel; }
            if (dr != DialogResult.OK) return;

            // Run off the UI thread; marshal the result back with the stale-gen guard.
            int gen = ++aiGen;
            AiPreparation runPrep = prep;
            AiSettings runSettings = settings;
            SetAiBusy(true);
            ThreadPool.QueueUserWorkItem(delegate {
                AiResult result = null;
                try { result = aiClient.Run(runPrep, runSettings); }
                catch { result = null; }
                if (IsDisposed) return;
                AiResult fResult = result;
                try {
                    BeginInvoke((MethodInvoker)delegate {
                        if (gen != aiGen || IsDisposed) return; // cancelled/locked/superseded
                        SetAiBusy(false);
                        ApplyAiResult(fResult);
                    });
                } catch { }
            });
        }

        void OnCancelAi(object sender, EventArgs e) {
            try { if (aiClient != null) aiClient.Cancel(); } catch { }
            statusLabel.Text = "Cancelling…";
            cancelBtn.Enabled = false;
        }

        void ApplyAiResult(AiResult result) {
            copyImprovedBtn.Enabled = false;
            if (result == null) {
                improvedBox.Text = "";
                statusLabel.Text = "AI review failed. Your original text is unchanged.";
                return;
            }
            if (result.Cancelled) {
                statusLabel.Text = "AI review cancelled. Nothing was saved.";
                return;
            }
            if (!result.Ok || string.IsNullOrEmpty(result.Text)) {
                improvedBox.Text = "";
                statusLabel.Text = string.IsNullOrEmpty(result.ErrorMessage)
                    ? "AI review failed. Your original text is unchanged."
                    : result.ErrorMessage;
                return;
            }

            string improved = NormalizeNewlines(result.Text);
            improvedBox.Text = improved;
            improvedBox.SelectionStart = 0; improvedBox.SelectionLength = 0;
            copyImprovedBtn.Enabled = improved.Length > 0;

            string status = "AI draft ready — review before use.";
            if (result.Truncated) status += " (truncated)";
            if (result.Redactions > 0)
                status += "  " + result.Redactions.ToString() + " item(s) masked before sending.";
            statusLabel.Text = status;
        }

        void SetAiBusy(bool busy) {
            aiBusy = busy;
            actionCombo.Enabled = !busy;
            settingsBtn.Enabled = !busy;
            entryList.Enabled = !busy;          // no selection change mid-send
            cancelBtn.Visible = busy;
            cancelBtn.Enabled = busy;
            if (busy) {
                improveBtn.Enabled = false;
                statusLabel.Text = "Sending… your text is being sent for review.";
            } else {
                UpdateAiEnabled();              // recompute button + idle status
            }
        }

        // Enable the AI button only when a key is configured + enabled and the body
        // is within 1..12,000 chars (the ai.ts bound). Leaves any result status in
        // place when everything is fine so a prior draft note is not wiped.
        void UpdateAiEnabled() {
            AiSettings s = null;
            try { s = AiSettingsStore.Load(); } catch { s = null; }
            bool enabled = s != null && s.Enabled;
            int len = currentBody == null ? -1 : currentBody.Length;
            bool lenOk = len >= 1 && len <= MaxAiChars;
            improveBtn.Enabled = enabled && lenOk && !aiBusy;
            if (aiBusy) return;
            if (currentBody == null) return;
            if (len > MaxAiChars) { statusLabel.Text = "Too long for AI review (over 12,000 characters)."; return; }
            if (len == 0) { statusLabel.Text = ""; return; }
            if (!enabled) { statusLabel.Text = "AI review is off — open \"AI settings…\" to enable it."; return; }
            // enabled + length ok: leave the current status text as-is
        }

        AiAction SelectedAction() {
            ActionItem it = actionCombo.SelectedItem as ActionItem;
            return it == null ? AiAction.Improve : it.Action;
        }

        // ===================================================================
        //  Copy-out + settings
        // ===================================================================
        void OnCopyWorking(object sender, EventArgs e) {
            CopyToClipboard(workingBox.Text);
        }

        void OnCopyImproved(object sender, EventArgs e) {
            CopyToClipboard(improvedBox.Text);
        }

        static void CopyToClipboard(string text) {
            if (string.IsNullOrEmpty(text)) return;
            try { Clipboard.SetText(text); } catch { } // STA UI thread
        }

        void OnAiSettings(object sender, EventArgs e) {
            try {
                AiSettingsForm f = new AiSettingsForm();
                try { f.ShowDialog(this); }
                finally { f.Dispose(); }
            } catch { }
            UpdateAiEnabled(); // the key/enable state may have changed
        }

        void OnCloseClick(object sender, EventArgs e) {
            try { Close(); } catch { }
        }

        // ===================================================================
        //  Session lock / logoff -> abandon any in-flight request
        // ===================================================================
        void OnSessionSwitch(object sender, SessionSwitchEventArgs e) {
            if (e == null) return;
            if (e.Reason == SessionSwitchReason.SessionLock ||
                e.Reason == SessionSwitchReason.SessionLogoff) {
                AbortAi();
            }
        }

        void AbortAi() {
            aiGen++;                                 // drop any pending completion callback
            try { if (aiClient != null) aiClient.Cancel(); } catch { }
            if (IsDisposed) return;
            try {
                BeginInvoke((MethodInvoker)delegate {
                    if (IsDisposed) return;
                    SetAiBusy(false);
                });
            } catch { }
        }

        // ===================================================================
        //  Owner-drawn list rows (plain text, NoPrefix)
        // ===================================================================
        void OnDrawListItem(object sender, DrawItemEventArgs e) {
            ListBox lb = sender as ListBox;
            if (lb == null || e.Index < 0 || e.Index >= lb.Items.Count) {
                e.DrawBackground();
                e.DrawFocusRectangle();
                return;
            }
            bool selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using (SolidBrush b = new SolidBrush(selected ? colSel : colField))
                e.Graphics.FillRectangle(b, e.Bounds);

            object item = lb.Items[e.Index];
            string text = item == null ? "" : item.ToString();
            Color fore = selected ? Color.White : colText;
            Rectangle r = e.Bounds;
            r.X += 5; r.Width -= 9;
            TextRenderer.DrawText(e.Graphics, text, lb.Font, r, fore,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            e.DrawFocusRectangle();
        }

        // ===================================================================
        //  Lifetime
        // ===================================================================
        protected override void OnFormClosed(FormClosedEventArgs e) {
            aiGen++; // invalidate any pending AI callback
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { if (aiClient != null) aiClient.Cancel(); } catch { }
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
                try { if (aiClient != null) aiClient.Cancel(); } catch { }
                DisposeResource(labelFont);
                DisposeResource(monoFont);
            }
            base.Dispose(disposing);
        }

        static void DisposeResource(IDisposable d) {
            if (d != null) { try { d.Dispose(); } catch { } }
        }

        void ShowInfo(string msg) {
            try {
                MessageBox.Show(this, msg, "AI review",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            } catch { }
        }

        // ===================================================================
        //  Formatting helpers
        // ===================================================================

        // Normalise mixed newlines to CRLF for the multiline TextBoxes without
        // altering the content fed to the proofreader / AI (which see the raw body).
        static string NormalizeNewlines(string s) {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        }

        static string IssueLine(ProofIssue p) {
            StringBuilder sb = new StringBuilder();
            sb.Append(KindLabel(p.Kind));
            if (!string.IsNullOrEmpty(p.Message)) {
                sb.Append("  ·  ");
                sb.Append(OneLine(p.Message));
            }
            string snip = OneLineClip(p.Before, 48);
            if (!string.IsNullOrEmpty(snip)) {
                sb.Append("  ·  \"");
                sb.Append(snip);
                sb.Append("\"");
            }
            return sb.ToString();
        }

        static string KindLabel(ProofKind k) {
            switch (k) {
                case ProofKind.Spacing: return "Spacing";
                case ProofKind.Repetition: return "Repeated word";
                case ProofKind.Punctuation: return "Punctuation";
                case ProofKind.Length: return "Long sentence";
                case ProofKind.TrailingSpace: return "Trailing space";
                default: return "Note";
            }
        }

        static string OneLine(string s) {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        }

        static string OneLineClip(string s, int max) {
            string one = OneLine(s);
            if (one.Length <= max) return one;
            return one.Substring(0, max) + "…";
        }

        static string DeriveHost() {
            string host = "api.groq.com";
            try {
                Uri u = new Uri(AiSettingsStore.Endpoint);
                if (!string.IsNullOrEmpty(u.Host)) host = u.Host;
            } catch {
                // keep the literal fallback
            }
            return host;
        }

        // ===================================================================
        //  List item carriers (ToString is what the owner-draw handler renders)
        // ===================================================================

        // One captured entry in the left list, shown as time · app · site · preview.
        sealed class EntryItem {
            internal EntryMeta Entry;
            internal EntryItem(EntryMeta entry) { Entry = entry; }
            public override string ToString() {
                EntryMeta e = Entry;
                if (e == null) return "";
                StringBuilder sb = new StringBuilder();
                sb.Append(e.When.ToString("HH:mm:ss"));
                sb.Append("  ·  ");
                sb.Append(string.IsNullOrEmpty(e.App) ? "unknown" : e.App);
                if (!string.IsNullOrEmpty(e.Host)) {
                    sb.Append("  ·  ");
                    sb.Append(e.Host);
                }
                if (!string.IsNullOrEmpty(e.Preview)) {
                    sb.Append("  ·  ");
                    sb.Append(OneLineClip(e.Preview, 80));
                }
                return sb.ToString();
            }
        }

        // One AI action option, mapping the display label back to the enum value.
        sealed class ActionItem {
            internal AiAction Action;
            internal string Text;
            internal ActionItem(AiAction action, string text) { Action = action; Text = text; }
            public override string ToString() { return Text; }
        }
    }
}
