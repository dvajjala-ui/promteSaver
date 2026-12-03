// Snippets manager: the reusable prompt blocks the user saved from captures.
// Lists SnippetLibrary, shows a read-only body, and allows Copy (records a use),
// Rename, Delete, and New-from-clipboard. Copy/insert is always explicit.
// Captured/snippet text is untrusted: the detail pane is plain text.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace TypingRecorder {

    internal sealed class SnippetsForm : Form {

        static readonly Color ColBack = Color.FromArgb(24, 26, 31);
        static readonly Color ColList = Color.FromArgb(18, 20, 24);
        static readonly Color ColText = Color.FromArgb(220, 226, 234);
        static readonly Color ColDim  = Color.FromArgb(150, 160, 175);
        static readonly Color ColBtn  = Color.FromArgb(52, 56, 64);

        readonly SnippetLibrary lib;
        ListView list;
        TextBox detail;
        Label status;

        internal SnippetsForm(SnippetLibrary lib) {
            this.lib = lib;
            Text = "Snippets";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(700, 500);
            MinimumSize = new Size(520, 360);
            BackColor = ColBack;
            Font = new Font("Segoe UI", 9.75f);
            ForeColor = ColText;

            BuildUi();
            if (lib != null) { try { lib.Changed += OnChanged; } catch { } }
            Reload();
        }

        void BuildUi() {
            var split = new SplitContainer();
            split.Dock = DockStyle.Fill; split.Orientation = Orientation.Horizontal; split.BackColor = ColBack;
            Controls.Add(split);

            list = new ListView();
            list.Dock = DockStyle.Fill; list.View = View.Details; list.FullRowSelect = true;
            list.HideSelection = false; list.MultiSelect = false;
            list.BackColor = ColList; list.ForeColor = ColText; list.BorderStyle = BorderStyle.None;
            list.Columns.Add("Title", 300);
            list.Columns.Add("Uses", 60);
            list.Columns.Add("Source", 280);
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

            int x = 8;
            x = AddButton(bottom, "Copy", x, delegate { DoCopy(); });
            x = AddButton(bottom, "New from clipboard", x, delegate { DoNewFromClipboard(); });
            x = AddButton(bottom, "Rename", x, delegate { DoRename(); });
            x = AddButton(bottom, "Delete", x, delegate { DoDelete(); });

            status = new Label();
            status.Dock = DockStyle.Fill; status.TextAlign = ContentAlignment.MiddleRight;
            status.ForeColor = ColDim; status.Padding = new Padding(0, 0, 10, 0);
            bottom.Controls.Add(status);
            status.SendToBack();

            try { split.SplitterDistance = 300; } catch { }
        }

        int AddButton(Control parent, string text, int x, EventHandler onClick) {
            var b = new Button();
            b.Text = text; b.AutoSize = false;
            b.Size = new Size(Math.Max(96, TextRenderer.MeasureText(text, Font).Width + 24), 28);
            b.Location = new Point(x, 6);
            b.FlatStyle = FlatStyle.Flat; b.BackColor = ColBtn; b.ForeColor = ColText;
            b.Click += onClick;
            parent.Controls.Add(b);
            return x + b.Width + 6;
        }

        void OnChanged(object sender, EventArgs e) {
            if (IsDisposed) return;
            try { BeginInvoke((MethodInvoker)Reload); } catch { }
        }

        void Reload() {
            if (lib == null) return;
            List<Snippet> items;
            try { items = lib.List(); } catch { items = new List<Snippet>(); }
            string keepId = SelectedId();
            list.BeginUpdate();
            list.Items.Clear();
            for (int i = 0; i < items.Count; i++) {
                Snippet s = items[i];
                if (s == null) continue;
                var it = new ListViewItem(new string[] {
                    s.Title == null ? "" : s.Title,
                    s.UseCount.ToString(),
                    s.SourceLabel == null ? "" : s.SourceLabel
                });
                it.Tag = s;
                list.Items.Add(it);
            }
            list.EndUpdate();
            if (keepId != null) SelectById(keepId);
            if (list.SelectedItems.Count == 0 && list.Items.Count > 0) list.Items[0].Selected = true;
            status.Text = list.Items.Count + " snippet" + (list.Items.Count == 1 ? "" : "s");
            ShowDetail();
        }

        Snippet Selected() {
            if (list.SelectedItems.Count == 0) return null;
            return list.SelectedItems[0].Tag as Snippet;
        }
        string SelectedId() { Snippet s = Selected(); return s != null ? s.Id : null; }
        void SelectById(string id) {
            foreach (ListViewItem it in list.Items) {
                Snippet s = it.Tag as Snippet;
                if (s != null && string.Equals(s.Id, id, StringComparison.Ordinal)) { it.Selected = true; return; }
            }
        }

        void ShowDetail() {
            Snippet s = Selected();
            detail.Text = (s == null || s.Body == null) ? "" : s.Body.Replace("\n", "\r\n");
            detail.SelectionStart = 0; detail.ScrollToCaret();
        }

        void DoCopy() {
            Snippet s = Selected();
            if (s == null || string.IsNullOrEmpty(s.Body)) return;
            try { Clipboard.SetText(s.Body); } catch { }
            try { lib.RecordUse(s.Id); } catch { }
            status.Text = "Copied to clipboard.";
        }

        void DoNewFromClipboard() {
            string body = null;
            try { if (Clipboard.ContainsText()) body = Clipboard.GetText(); } catch { }
            if (string.IsNullOrEmpty(body)) { status.Text = "Clipboard has no text."; return; }
            string title = PromptText("New snippet", "Title:", FirstLine(body));
            if (title == null) return;
            try { lib.Add(title, body, "clipboard"); } catch { }
            Reload();
        }

        void DoRename() {
            Snippet s = Selected();
            if (s == null) return;
            string title = PromptText("Rename snippet", "Title:", s.Title == null ? "" : s.Title);
            if (title == null) return;
            try { lib.Rename(s.Id, title); } catch { }
            Reload();
        }

        void DoDelete() {
            Snippet s = Selected();
            if (s == null) return;
            if (MessageBox.Show(this, "Delete this snippet?\n\n" + (s.Title == null ? "" : s.Title),
                "Snippets", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try { lib.Remove(s.Id); } catch { }
            Reload();
        }

        static string FirstLine(string body) {
            if (string.IsNullOrEmpty(body)) return "Snippet";
            string first = body.Replace("\r", " ").Replace("\n", " ").Trim();
            if (first.Length == 0) return "Snippet";
            return first.Length <= 60 ? first : first.Substring(0, 60);
        }

        // Tiny hand-rolled modal text prompt (never Microsoft.VisualBasic.InputBox).
        string PromptText(string caption, string label, string initial) {
            using (var f = new Form()) {
                f.Text = caption; f.StartPosition = FormStartPosition.CenterParent;
                f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MaximizeBox = false; f.MinimizeBox = false;
                f.ClientSize = new Size(380, 110); f.BackColor = ColBack; f.ForeColor = ColText; f.Font = Font;
                var lab = new Label(); lab.Text = label; lab.SetBounds(12, 12, 356, 18); f.Controls.Add(lab);
                var tb = new TextBox(); tb.Text = initial == null ? "" : initial; tb.SetBounds(12, 34, 356, 24);
                tb.BackColor = ColList; tb.ForeColor = ColText; tb.BorderStyle = BorderStyle.FixedSingle;
                f.Controls.Add(tb);
                var ok = new Button(); ok.Text = "OK"; ok.DialogResult = DialogResult.OK; ok.SetBounds(200, 70, 80, 28);
                ok.FlatStyle = FlatStyle.Flat; ok.BackColor = ColBtn; ok.ForeColor = ColText; f.Controls.Add(ok);
                var cancel = new Button(); cancel.Text = "Cancel"; cancel.DialogResult = DialogResult.Cancel; cancel.SetBounds(288, 70, 80, 28);
                cancel.FlatStyle = FlatStyle.Flat; cancel.BackColor = ColBtn; cancel.ForeColor = ColText; f.Controls.Add(cancel);
                f.AcceptButton = ok; f.CancelButton = cancel;
                tb.SelectAll();
                if (f.ShowDialog(this) != DialogResult.OK) return null;
                string v = tb.Text == null ? "" : tb.Text.Trim();
                return v.Length == 0 ? null : v;
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e) {
            if (lib != null) { try { lib.Changed -= OnChanged; } catch { } }
            base.OnFormClosed(e);
        }
    }
}
