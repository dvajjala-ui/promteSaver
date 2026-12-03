// "Find related prompts" window. A search box over the live capture history via
// RecallService (scored by RecallEngine), a results list, a read-only detail
// pane, and Copy. Retrieval is explicit and local; nothing is auto-inserted.
// Captured text is untrusted: the detail pane renders it as plain text.
// Queries run on a background thread; stale results are dropped by generation.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace TypingRecorder {

    internal sealed class RecallForm : Form {

        static readonly Color ColBack = Color.FromArgb(24, 26, 31);
        static readonly Color ColList = Color.FromArgb(18, 20, 24);
        static readonly Color ColText = Color.FromArgb(220, 226, 234);
        static readonly Color ColDim  = Color.FromArgb(150, 160, 175);
        static readonly Color ColBtn  = Color.FromArgb(52, 56, 64);

        readonly CaptureIndex index;
        readonly string excludeId;   // seed entry id to exclude (null for free text)
        readonly string seedHost;    // seed host for the same-site boost (null otherwise)

        TextBox search;
        ListView list;
        TextBox detail;
        Button copyBtn;
        Label status;
        System.Windows.Forms.Timer timer;
        int queryGen;
        List<RecallMatch> matches = new List<RecallMatch>();

        internal RecallForm(CaptureIndex index, RecallRequest seed) {
            this.index = index;
            this.excludeId = seed != null ? seed.ExcludeId : null;
            this.seedHost = seed != null ? seed.SeedHost : null;

            Text = "Find related prompts";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(720, 520);
            MinimumSize = new Size(520, 360);
            BackColor = ColBack;
            Font = new Font("Segoe UI", 9.75f);
            ForeColor = ColText;

            BuildUi();

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 200;
            timer.Tick += delegate { timer.Stop(); RunQuery(); };

            if (seed != null && !string.IsNullOrEmpty(seed.Text)) {
                search.Text = seed.Text.Length > 400 ? seed.Text.Substring(0, 400) : seed.Text;
                RunQuery();
            }
        }

        void BuildUi() {
            var top = new Panel();
            top.Dock = DockStyle.Top; top.Height = 40; top.BackColor = ColBack;
            Controls.Add(top);

            search = new TextBox();
            search.Dock = DockStyle.Fill;
            search.BackColor = ColList; search.ForeColor = ColText; search.BorderStyle = BorderStyle.FixedSingle;
            search.Font = new Font("Segoe UI", 11f);
            search.TextChanged += delegate { timer.Stop(); timer.Start(); };
            var searchPad = new Panel(); searchPad.Dock = DockStyle.Fill; searchPad.Padding = new Padding(8, 6, 8, 6);
            searchPad.Controls.Add(search);
            top.Controls.Add(searchPad);

            var split = new SplitContainer();
            split.Dock = DockStyle.Fill; split.Orientation = Orientation.Horizontal;
            split.BackColor = ColBack;
            Controls.Add(split);
            split.BringToFront();

            list = new ListView();
            list.Dock = DockStyle.Fill; list.View = View.Details; list.FullRowSelect = true;
            list.HideSelection = false; list.MultiSelect = false;
            list.BackColor = ColList; list.ForeColor = ColText; list.BorderStyle = BorderStyle.None;
            list.Columns.Add("When", 90);
            list.Columns.Add("App / Site", 170);
            list.Columns.Add("Match", 420);
            list.SelectedIndexChanged += delegate { ShowDetail(); };
            list.DoubleClick += delegate { DoCopy(); };
            split.Panel1.Controls.Add(list);

            detail = new TextBox();
            detail.Dock = DockStyle.Fill; detail.Multiline = true; detail.ReadOnly = true;
            detail.ScrollBars = ScrollBars.Both; detail.WordWrap = false;
            detail.BackColor = ColList; detail.ForeColor = ColText; detail.BorderStyle = BorderStyle.None;
            detail.Font = new Font("Consolas", 9.5f);
            split.Panel2.Controls.Add(detail);

            var bottom = new Panel();
            bottom.Dock = DockStyle.Bottom; bottom.Height = 40; bottom.BackColor = ColBack;
            Controls.Add(bottom);
            bottom.BringToFront();

            copyBtn = new Button();
            copyBtn.Text = "Copy"; copyBtn.Size = new Size(96, 28); copyBtn.Location = new Point(8, 6);
            copyBtn.FlatStyle = FlatStyle.Flat; copyBtn.BackColor = ColBtn; copyBtn.ForeColor = ColText;
            copyBtn.Click += delegate { DoCopy(); };
            bottom.Controls.Add(copyBtn);

            status = new Label();
            status.AutoSize = false; status.Dock = DockStyle.Fill; status.TextAlign = ContentAlignment.MiddleRight;
            status.ForeColor = ColDim; status.Padding = new Padding(0, 0, 10, 0);
            bottom.Controls.Add(status);
            status.SendToBack();

            try { split.SplitterDistance = 300; } catch { }
        }

        void RunQuery() {
            string q = search.Text == null ? "" : search.Text.Trim();
            int gen = ++queryGen;
            if (q.Length == 0) {
                matches = new List<RecallMatch>();
                FillList();
                status.Text = "Type to find related prompts.";
                return;
            }
            status.Text = "Searching…";
            RecallRequest req = new RecallRequest();
            req.Text = q; req.ExcludeId = excludeId; req.SeedHost = seedHost; req.TopK = 0;
            CaptureIndex idx = index;
            ThreadPool.QueueUserWorkItem(delegate {
                RecallResult res = null;
                try { res = RecallService.Run(idx, req); } catch { res = null; }
                if (IsDisposed) return;
                try {
                    BeginInvoke((MethodInvoker)delegate {
                        if (gen != queryGen) return; // stale
                        matches = (res != null && res.Matches != null) ? res.Matches : new List<RecallMatch>();
                        FillList();
                        int scanned = res != null ? res.Scanned : 0;
                        status.Text = matches.Count + " match" + (matches.Count == 1 ? "" : "es") +
                            "  ·  " + scanned + " scanned" + (res != null && res.Truncated ? " (capped)" : "");
                    });
                } catch { }
            });
        }

        void FillList() {
            list.BeginUpdate();
            list.Items.Clear();
            for (int i = 0; i < matches.Count; i++) {
                RecallMatch m = matches[i];
                EntryMeta e = m != null ? m.Entry : null;
                string when = (e != null && e.DayKey != null) ? e.DayKey : "";
                string appSite = e != null ? (e.App == null ? "" : e.App) : "";
                if (e != null && !string.IsNullOrEmpty(e.Host)) appSite += "  ·  " + e.Host;
                var it = new ListViewItem(new string[] { when, appSite, m != null ? m.Snippet : "" });
                it.Tag = m;
                list.Items.Add(it);
            }
            list.EndUpdate();
            if (list.Items.Count > 0) list.Items[0].Selected = true;
            else detail.Text = "";
        }

        RecallMatch Selected() {
            if (list.SelectedItems.Count == 0) return null;
            return list.SelectedItems[0].Tag as RecallMatch;
        }

        void ShowDetail() {
            RecallMatch m = Selected();
            if (m == null || m.Entry == null) { detail.Text = ""; return; }
            string body = "";
            try { body = index.GetBody(m.Entry); } catch { body = ""; }
            detail.Text = (body == null ? "" : body).Replace("\n", "\r\n");
            detail.SelectionStart = 0; detail.ScrollToCaret();
        }

        void DoCopy() {
            RecallMatch m = Selected();
            if (m == null || m.Entry == null) return;
            string body = "";
            try { body = index.GetBody(m.Entry); } catch { body = ""; }
            if (string.IsNullOrEmpty(body)) return;
            try { Clipboard.SetText(body); } catch { }
            try { if (!string.IsNullOrEmpty(m.Entry.EntryId)) index.RecordOpen(m.Entry.EntryId); } catch { }
            status.Text = "Copied to clipboard.";
        }

        protected override void OnFormClosed(FormClosedEventArgs e) {
            try { if (timer != null) timer.Dispose(); } catch { }
            base.OnFormClosed(e);
        }
    }
}
