using System;
using System.Windows.Forms;

namespace TypingRecorder {
    static class FormTest {
        static int fails = 0;

        [STAThread]
        static int Main() {
            Application.EnableVisualStyles();
            try { MarkdownStore.EnsureDirs(); } catch { }
            string indexDir = System.IO.Path.Combine(MarkdownStore.DataRoot, "index");
            try { System.IO.Directory.CreateDirectory(indexDir); } catch { }
            CaptureIndex idx = new CaptureIndex(MarkdownStore.CaptureDir, indexDir);
            SnippetLibrary snip = new SnippetLibrary(indexDir);
            AppSettings settings = AppSettings.Load();
            string today = DateTime.Now.ToString("yyyy-MM-dd");

            Try("ReviewForm",     delegate { return new ReviewForm(idx, today); });
            Try("RecallForm",     delegate { return new RecallForm(idx, null); });
            Try("SnippetsForm",   delegate { return new SnippetsForm(snip); });
            Try("AiSettingsForm", delegate { return new AiSettingsForm(); });
            Try("PrivacyForm",    delegate { return new PrivacyForm(settings, delegate { }, delegate { }); });
            Try("ExclusionsForm", delegate { return new ExclusionsForm(new ExclusionStore(), "chrome.exe", "github.com"); });

            // LibraryPanel is a UserControl; host it in a throwaway form, wire the new
            // per-entry events, and exercise ClearSensitive().
            TryPanel("LibraryPanel", delegate {
                LibraryPanel lp = new LibraryPanel(idx);
                lp.FindRelatedRequested += delegate { };
                lp.ReviewEntryRequested += delegate { };
                lp.SaveSnippetRequested += delegate { };
                return lp;
            }, delegate(Control c) { ((LibraryPanel)c).ClearSensitive(); });

            try { idx.Dispose(); } catch { }
            try { snip.Dispose(); } catch { }

            Console.WriteLine();
            Console.WriteLine(fails == 0 ? "ALL PASS" : ("FAILURES: " + fails));
            return fails == 0 ? 0 : 1;
        }

        static void Try(string name, Func<Form> make) {
            try {
                Form f = make();
                f.ShowInTaskbar = false;
                f.StartPosition = FormStartPosition.Manual;
                f.Location = new System.Drawing.Point(-2000, -2000); // offscreen
                f.Show();
                for (int i = 0; i < 6; i++) Application.DoEvents();
                f.Close();
                f.Dispose();
                Console.WriteLine("OK   " + name);
            } catch (Exception e) {
                Console.WriteLine("FAIL " + name + ": " + e.GetType().Name + ": " + e.Message);
                fails++;
            }
        }

        static void TryPanel(string name, Func<Control> make, Action<Control> exercise) {
            try {
                Control c = make();
                Form host = new Form();
                host.ShowInTaskbar = false;
                host.StartPosition = FormStartPosition.Manual;
                host.Location = new System.Drawing.Point(-2000, -2000);
                c.Dock = DockStyle.Fill;
                host.Controls.Add(c);
                host.Show();
                for (int i = 0; i < 6; i++) Application.DoEvents();
                if (exercise != null) exercise(c);
                for (int i = 0; i < 3; i++) Application.DoEvents();
                host.Close();
                host.Dispose();
                Console.WriteLine("OK   " + name);
            } catch (Exception e) {
                Console.WriteLine("FAIL " + name + ": " + e.GetType().Name + ": " + e.Message);
                fails++;
            }
        }
    }
}
