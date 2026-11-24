// Local-only AI configuration dialog (Phase 6). Lets the user paste a Groq API
// key, pick a model and turn the optional AI review on or off. The feature is
// OFF by default and this window NEVER sends anything: there is no test-call and
// no network code here at all. The only things it touches are the sibling
// AiSettingsStore (Load / Validate / Save), which keeps the key DPAPI-encrypted
// on this PC under DataRoot.
//
// Opened with ShowDialog(owner) from ReviewForm, so no tray/Program wiring is
// needed. Compatible with .NET Framework 4.7.2 / C# 5 (csc.exe): classic get/set,
// string concatenation (no interpolation), no expression-bodied members, tuples
// or pattern matching. Dark palette matches ConsentForm / MainForm / ExclusionsForm.
//
// The key value is never logged or echoed: it is shown masked, it is only read
// back out of the TextBox to hand to AiSettingsStore.Validate / Save, and no
// message built here ever contains it (Validate returns its own fixed, key-free
// message on failure).
using System;
using System.Drawing;
using System.Windows.Forms;

namespace TypingRecorder {

    internal sealed class AiSettingsForm : Form {

        // -- Palette (matches ConsentForm / MainForm / ExclusionsForm) ---------
        readonly Color colBack     = Color.FromArgb(24, 26, 31);
        readonly Color colFore     = Color.FromArgb(230, 234, 240);
        readonly Color colFieldBack = Color.FromArgb(18, 20, 24);
        readonly Color colFieldFore = Color.FromArgb(210, 220, 230);
        readonly Color colAccent   = Color.FromArgb(150, 170, 200);
        readonly Color colPrimary  = Color.FromArgb(46, 120, 210);
        readonly Color colButton    = Color.FromArgb(52, 56, 64);

        // -- Controls ----------------------------------------------------------
        TextBox keyBox;
        TextBox modelBox;
        CheckBox enableCheck;

        // -- Owned resources ---------------------------------------------------
        Font titleFont;

        internal AiSettingsForm() {
            Text = "TypingRecorder — AI review";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(500, 366);
            BackColor = colBack;
            ForeColor = colFore;
            Font = new Font("Segoe UI", 9.75f);

            titleFont = new Font("Segoe UI Semibold", 15f);

            BuildUi();
            LoadIntoControls();
        }

        // -- Layout ------------------------------------------------------------
        void BuildUi() {
            Label title = new Label();
            title.Text = "AI review (optional)";
            title.Font = titleFont;
            title.ForeColor = Color.White;
            title.SetBounds(20, 18, 460, 30);
            Controls.Add(title);

            // Required explanatory copy, verbatim.
            Label copy = new Label();
            copy.Text = "Off by default. Your key stays encrypted on this PC. " +
                        "This is the only feature that uses the network.";
            copy.ForeColor = colAccent;
            copy.SetBounds(20, 52, 460, 52);
            Controls.Add(copy);

            Controls.Add(FieldLabel("Groq API key", 20, 112));

            keyBox = NewText(20, 134, 460);
            keyBox.UseSystemPasswordChar = true;   // masked; the key is never shown in the clear
            keyBox.TabIndex = 0;
            Controls.Add(keyBox);

            Controls.Add(FieldLabel("Model", 20, 170));

            modelBox = NewText(20, 192, 460);
            modelBox.TabIndex = 1;
            Controls.Add(modelBox);

            enableCheck = new CheckBox();
            enableCheck.Text = "Enable AI review";
            enableCheck.AutoSize = true;
            enableCheck.ForeColor = colFore;
            enableCheck.BackColor = colBack;
            enableCheck.FlatStyle = FlatStyle.Standard;
            enableCheck.SetBounds(20, 230, 460, 24);
            enableCheck.TabIndex = 2;
            Controls.Add(enableCheck);

            // Transparency line: name where requests go and reaffirm nothing is
            // sent from this window. The provider host is derived defensively from
            // the agreed endpoint constant.
            Label info = new Label();
            info.Text = "Nothing is sent from this window. When enabled, each AI review is " +
                        "previewed before anything is sent to " + ProviderHost() + ".";
            info.ForeColor = colAccent;
            info.SetBounds(20, 260, 460, 44);
            Controls.Add(info);

            Button saveBtn = NewButton("Save", 250, 318, 110, true);
            saveBtn.TabIndex = 3;
            saveBtn.Click += new EventHandler(OnSave);
            Controls.Add(saveBtn);
            AcceptButton = saveBtn;   // DialogResult left as None; OnSave closes only on success

            Button cancelBtn = NewButton("Cancel", 370, 318, 110, false);
            cancelBtn.TabIndex = 4;
            cancelBtn.DialogResult = DialogResult.Cancel;
            Controls.Add(cancelBtn);
            CancelButton = cancelBtn;  // Esc cancels without saving
        }

        Label FieldLabel(string text, int x, int y) {
            Label l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI Semibold", 10.5f);
            l.ForeColor = colFore;
            l.SetBounds(x, y, 460, 20);
            return l;
        }

        TextBox NewText(int x, int y, int w) {
            TextBox t = new TextBox();
            t.SetBounds(x, y, w, 26);
            t.BackColor = colFieldBack;
            t.ForeColor = colFieldFore;
            t.BorderStyle = BorderStyle.FixedSingle;
            return t;
        }

        Button NewButton(string text, int x, int y, int w, bool primary) {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, 32);
            b.FlatStyle = FlatStyle.Flat;
            b.ForeColor = Color.White;
            b.BackColor = primary ? colPrimary : colButton;
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        // Derive the provider host from the agreed endpoint constant, falling back
        // to a literal if the Uri cannot be parsed. Never throws.
        static string ProviderHost() {
            string host = "api.groq.com";
            try {
                Uri u = new Uri(AiSettingsStore.Endpoint);
                if (!string.IsNullOrEmpty(u.Host)) host = u.Host;
            } catch {
                // keep the literal fallback
            }
            return host;
        }

        // -- Load existing settings into the controls --------------------------
        // DPAPI unprotect in AiSettingsStore.Load is a fast, local operation, so
        // calling it synchronously on the UI thread is fine (it is not the slow
        // passphrase/HTTP path the responsiveness rules guard). Defensive against
        // a null or corrupt result: fall back to disabled + default model.
        void LoadIntoControls() {
            AiSettings s = null;
            try { s = AiSettingsStore.Load(); } catch { s = null; }
            if (s == null) s = new AiSettings();

            keyBox.Text = s.ApiKey == null ? "" : s.ApiKey;
            modelBox.Text = string.IsNullOrEmpty(s.Model) ? AiSettingsStore.DefaultModel : s.Model;
            enableCheck.Checked = s.Enabled;
        }

        // -- Save: validate first; on failure keep the dialog open -------------
        void OnSave(object sender, EventArgs e) {
            AiSettings s = new AiSettings();
            s.ApiKey = keyBox.Text == null ? "" : keyBox.Text.Trim();
            s.Model = modelBox.Text == null ? "" : modelBox.Text.Trim();
            s.Enabled = enableCheck.Checked;

            // Validate returns its own fixed, key-free message (or null/empty on
            // success). Treat any throw as a validation failure with a generic,
            // leak-free message rather than echoing an exception.
            string error;
            try { error = AiSettingsStore.Validate(s); }
            catch { error = "The settings could not be validated. Check the key and model ID."; }

            if (!string.IsNullOrEmpty(error)) {
                MessageBox.Show(this, error, "AI review",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                try { keyBox.Focus(); } catch { }
                return;   // dialog stays open; DialogResult is still None
            }

            try {
                AiSettingsStore.Save(s);
            } catch (Exception ex) {
                MessageBox.Show(this, "Could not save the settings: " + ex.Message, "AI review",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;   // keep the dialog open so the user does not lose input
            }

            DialogResult = DialogResult.OK;   // closes the modal
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                try { if (titleFont != null) titleFont.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
