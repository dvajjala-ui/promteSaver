// Per-request AI preview + explicit consent gate (Phase 6, v0.9).
//
// This dialog is the last thing between a prepared AI request and the network:
// before any text leaves this machine the user sees, in a modal dark window, the
// exact outgoing text (already redacted), the destination host, the model, how
// many secrets were masked, and the current offline writing-review digest - then
// must deliberately click "Send to provider". Fresh consent is required for
// EVERY request; nothing here is remembered, defaulted on, or pre-selected.
//
// This file is pure UI. It performs NO network, file, or crypto work: it only
// displays the AiPreparation it is handed (owned by AiClient.cs) and returns
// DialogResult.OK (Send) or DialogResult.Cancel. The caller performs the actual
// send only when ShowDialog returns OK.
//
// Safety properties enforced here:
//   * The form has NO AcceptButton, so a stray Enter can never send. Initial
//     focus is on Cancel and Esc cancels. DialogResult.OK is produced only by an
//     explicit Click on the Send button, never implicitly.
//   * Captured / outgoing text is untrusted data. It is shown in read-only
//     TextBoxes, which render it verbatim as plain text - never interpreted as a
//     mnemonic or markup. Every Label that embeds dynamic text sets
//     UseMnemonic = false so a literal '&' in a host, model, or digest is shown
//     rather than swallowed.
//
// .NET Framework 4.7.2 / C# 5 (csc.exe). Dark palette matches ExclusionsForm /
// LibraryPanel. All work runs on the UI thread (shown via ShowDialog(owner)).
using System;
using System.Drawing;
using System.Windows.Forms;

namespace TypingRecorder {

    internal sealed class AiPreviewDialog : Form {

        // -- Palette (matches ExclusionsForm / LibraryPanel) -------------------
        static readonly Color ColBack    = Color.FromArgb(24, 26, 31);
        static readonly Color ColFore    = Color.FromArgb(230, 234, 240);
        static readonly Color ColBoxBack = Color.FromArgb(18, 20, 24);
        static readonly Color ColBoxFore = Color.FromArgb(210, 220, 230);
        static readonly Color ColAccent  = Color.FromArgb(150, 170, 200);
        static readonly Color ColDim     = Color.FromArgb(150, 160, 175);
        static readonly Color ColPrimary = Color.FromArgb(46, 120, 210);
        static readonly Color ColButton  = Color.FromArgb(52, 56, 64);
        static readonly Color ColWarn    = Color.FromArgb(226, 190, 120);

        // -- Fonts (kept so they can be disposed) ------------------------------
        Font baseFont;
        Font titleFont;
        Font headingFont;
        Font captionFont;
        Font monoFont;

        // Kept so OnShown can place initial focus on the safe (Cancel) button.
        Button cancelButton;

        internal AiPreviewDialog(AiPreparation prep, string reviewDigest, string providerHost) {
            // Resolve every field defensively; the dialog must still render even
            // if a value is unexpectedly null or empty.
            string host = NonEmpty(providerHost, prep != null ? prep.EndpointHost : null, "the AI provider");
            string endpointHost = NonEmpty(prep != null ? prep.EndpointHost : null, providerHost, "the AI provider");
            string model = NonEmpty(prep != null ? prep.Model : null, null, "(unknown model)");
            int redactions = prep != null ? prep.Redactions : 0;

            string outgoing = prep != null ? prep.OutgoingText : null;
            if (outgoing == null) outgoing = "";
            // Normalise newlines so a multiline TextBox shows them, as the library
            // detail pane does.
            outgoing = outgoing.Replace("\r\n", "\n").Replace("\n", "\r\n");

            string digest = reviewDigest;
            if (digest == null || digest.Trim().Length == 0)
                digest = "No writing issues were flagged in the offline review.";
            else
                digest = digest.Replace("\r\n", "\n").Replace("\n", "\r\n");

            baseFont    = new Font("Segoe UI", 9.75f);
            titleFont   = new Font("Segoe UI Semibold", 15f);
            headingFont = new Font("Segoe UI Semibold", 11f);
            captionFont = new Font("Segoe UI Semibold", 10f);
            monoFont    = new Font("Consolas", 9.5f);

            Text = "TypingRecorder — review before sending";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(620, 596);
            BackColor = ColBack;
            ForeColor = ColFore;
            Font = baseFont;
            // AcceptButton is intentionally left unset: Enter must never send.

            BuildUi(host, endpointHost, model, redactions, outgoing, digest);
        }

        // ===================================================================
        //  Layout (absolute bounds on a fixed-size dialog, like ExclusionsForm)
        // ===================================================================
        void BuildUi(string host, string endpointHost, string model, int redactions, string outgoing, string digest) {
            int left = 20;
            int width = ClientSize.Width - left * 2; // 580

            Controls.Add(MakeLabel("Review before sending to the AI provider",
                titleFont, Color.White, left, 16, width, 28));

            Controls.Add(MakeLabel("This exact text will be sent to " + host,
                headingFont, ColFore, left, 50, width, 24));

            Controls.Add(MakeLabel("Model: " + model,
                baseFont, ColAccent, left, 82, width, 20));

            Controls.Add(MakeLabel("Endpoint host: " + endpointHost,
                baseFont, ColAccent, left, 104, width, 20));

            Controls.Add(MakeLabel("Exact outgoing text (already redacted):",
                captionFont, ColFore, left, 134, width, 20));

            TextBox outBox = MakeReadonlyBox(left, 156, width, 204);
            outBox.Text = outgoing;
            try { outBox.SelectionStart = 0; outBox.SelectionLength = 0; } catch { }
            Controls.Add(outBox);

            string redLine;
            if (redactions <= 0) redLine = "No secrets were detected or masked in this text.";
            else if (redactions == 1) redLine = "1 secret was masked before sending.";
            else redLine = redactions.ToString() + " secrets were masked before sending.";
            Controls.Add(MakeLabel(redLine, baseFont,
                redactions > 0 ? ColWarn : ColDim, left, 368, width, 22));

            Controls.Add(MakeLabel("Offline writing review (this check runs locally; no text is sent for it):",
                captionFont, ColFore, left, 396, width, 20));

            TextBox digestBox = MakeReadonlyBox(left, 418, width, 88);
            digestBox.Text = digest;
            try { digestBox.SelectionStart = 0; digestBox.SelectionLength = 0; } catch { }
            Controls.Add(digestBox);

            // A standing reminder that consent is per-request, never remembered.
            Controls.Add(MakeLabel("Per request only — this choice is not remembered.",
                baseFont, ColDim, left, 514, 290, 22));

            // Buttons: neutral Cancel on the left, primary Send in the corner.
            Button sendButton = MakeButton("Send to provider", 440, 540, 160, true);
            sendButton.Click += new EventHandler(OnSendClicked);
            Controls.Add(sendButton);

            cancelButton = MakeButton("Cancel", 318, 540, 110, false);
            cancelButton.Click += new EventHandler(OnCancelClicked);
            Controls.Add(cancelButton);

            CancelButton = cancelButton; // Esc and the window-close box both cancel.
        }

        // ===================================================================
        //  Deliberate outcomes only
        // ===================================================================
        void OnSendClicked(object sender, EventArgs e) {
            // The one and only path to OK: a real click on Send. Setting
            // DialogResult on a modally shown form closes it and returns OK.
            DialogResult = DialogResult.OK;
        }

        void OnCancelClicked(object sender, EventArgs e) {
            DialogResult = DialogResult.Cancel;
        }

        protected override void OnShown(EventArgs e) {
            base.OnShown(e);
            // Put initial focus on Cancel so a reflexive Enter / Space cancels
            // rather than sends.
            try { if (cancelButton != null) cancelButton.Focus(); } catch { }
        }

        // ===================================================================
        //  Control factories
        // ===================================================================
        Label MakeLabel(string text, Font font, Color color, int x, int y, int w, int h) {
            Label l = new Label();
            l.AutoSize = false;
            l.UseMnemonic = false;   // a literal '&' in dynamic text must be shown
            l.AutoEllipsis = true;   // never overflow the fixed-size dialog
            l.Text = text == null ? "" : text;
            l.Font = font;
            l.ForeColor = color;
            l.BackColor = Color.Transparent;
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.SetBounds(x, y, w, h);
            return l;
        }

        TextBox MakeReadonlyBox(int x, int y, int w, int h) {
            TextBox t = new TextBox();
            t.Multiline = true;
            t.ReadOnly = true;       // display only; the user may still select/copy
            t.WordWrap = true;
            t.ScrollBars = ScrollBars.Vertical;
            t.BackColor = ColBoxBack;
            t.ForeColor = ColBoxFore;
            t.BorderStyle = BorderStyle.FixedSingle;
            t.Font = monoFont;
            t.SetBounds(x, y, w, h);
            return t;
        }

        Button MakeButton(string text, int x, int y, int w, bool primary) {
            Button b = new Button();
            b.Text = text;
            b.UseMnemonic = false;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.ForeColor = Color.White;
            b.BackColor = primary ? ColPrimary : ColButton;
            b.UseVisualStyleBackColor = false;
            b.SetBounds(x, y, w, 34);
            return b;
        }

        // ===================================================================
        //  Disposal
        // ===================================================================
        protected override void Dispose(bool disposing) {
            if (disposing) {
                DisposeResource(titleFont);
                DisposeResource(headingFont);
                DisposeResource(captionFont);
                DisposeResource(monoFont);
                DisposeResource(baseFont);
            }
            base.Dispose(disposing);
        }

        static void DisposeResource(IDisposable d) {
            if (d != null) { try { d.Dispose(); } catch { } }
        }

        // -- helpers ------------------------------------------------------------

        // First non-blank of a, then b, else the fallback (trimmed).
        static string NonEmpty(string a, string b, string fallback) {
            if (a != null && a.Trim().Length > 0) return a.Trim();
            if (b != null && b.Trim().Length > 0) return b.Trim();
            return fallback;
        }
    }
}
