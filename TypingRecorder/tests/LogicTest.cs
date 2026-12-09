using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TypingRecorder {
    // Logic-level self-test for the Phase 5-7 modules. Uses throwaway 1997-dated
    // day files only, and skips bulk conversion/retention if real captures exist.
    static class LogicTest {
        static int fails = 0;

        static void Check(string name, bool ok, string detail) {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (string.IsNullOrEmpty(detail) ? "" : "   [" + detail + "]"));
            if (!ok) fails++;
        }

        static RecallCandidate Cand(string id, string day, string app, string host, string title, string body) {
            EntryMeta e = new EntryMeta();
            e.EntryId = id; e.DayKey = day; e.App = app; e.Host = host; e.Title = title; e.Via = "typed"; e.Ordinal = 1;
            RecallCandidate c = new RecallCandidate();
            c.Entry = e; c.State = null; c.Body = body;
            return c;
        }

        static int IndexOf(byte[] hay, byte[] needle) {
            if (hay == null || needle == null || needle.Length == 0) return -1;
            for (int i = 0; i + needle.Length <= hay.Length; i++) {
                int j = 0;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        static string Join(List<string> l) { return l == null ? "<null>" : string.Join(",", l.ToArray()); }

        // -- end-to-end per-app capture helpers (reconciler -> real writer -> file -> parser) --
        static void FeedTyped(Action<CaptureRecord> commit, DateTime when, string app,
                              string title, string host, string path, string text) {
            CaptureReconciler rc = new CaptureReconciler(commit);
            rc.FeedKeystroke(when, app, title, host, path, text, false); // keystroke path, no field
            rc.FlushAll();                                               // commit the open session now
        }
        static void FeedField(Action<CaptureRecord> commit, DateTime when, string app,
                              string title, string host, string path, string text) {
            CaptureReconciler rc = new CaptureReconciler(commit);
            ContextSnapshot ctx = new ContextSnapshot(app, title, host, path);
            rc.FeedKeystroke(when, app, title, host, path, "typ", false);          // a few raw keys...
            rc.FeedFieldSnapshot(when.AddMilliseconds(100), app, text, "fid-" + host, ctx); // ...then the field value
            rc.FlushAll();
        }
        static ParsedEntry FindEntry(List<ParsedEntry> es, string app, string host) {
            if (es == null) return null;
            foreach (ParsedEntry p in es) {
                if (p == null || !string.Equals(p.App, app, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(host)) { if (string.IsNullOrEmpty(p.Host)) return p; }
                else if (string.Equals(p.Host, host, StringComparison.OrdinalIgnoreCase)) return p;
            }
            return null;
        }
        static void CheckApp(List<ParsedEntry> es, string app, string host, string viaStarts, string bodyContains) {
            ParsedEntry p = FindEntry(es, app, host);
            bool ok = p != null
                && p.Via != null && p.Via.StartsWith(viaStarts, StringComparison.Ordinal)
                && p.Body != null && p.Body.IndexOf(bodyContains, StringComparison.Ordinal) >= 0;
            Check("e2e " + app + (host == null ? "" : " @ " + host) + " -> " + viaStarts, ok,
                  p == null ? "NO ENTRY SAVED" : ("via=" + p.Via + " host=" + (p.Host == null ? "-" : p.Host)));
        }

        [STAThread]
        static int Main() {
            string cap = MarkdownStore.CaptureDir;
            try { MarkdownStore.EnsureDirs(); } catch { }
            bool realCaptures = Directory.GetFiles(cap).Length > 0;
            bool startedWithKey = false;
            try { startedWithKey = CaptureProtection.KeyExists(); } catch { }
            Console.WriteLine("precondition: realCaptures=" + realCaptures + " startedWithKey=" + startedWithKey);

            // ---------------- RecallEngine ----------------
            try {
                List<string> t = RecallEngine.Tokenize("Please write the quarterly report about the project budget");
                Check("recall.tokenize keeps content words", t.Contains("quarterly") && t.Contains("report") && t.Contains("budget"), Join(t));
                Check("recall.tokenize drops stopwords", !t.Contains("please") && !t.Contains("about") && !t.Contains("project"), Join(t));

                List<RecallCandidate> cs = new List<RecallCandidate>();
                cs.Add(Cand("a", "2026-11-01", "chrome.exe", "github.com", "pull request", "review the quarterly budget report today"));
                cs.Add(Cand("b", "2026-11-02", "code.exe", null, "main.cs", "function add returns the sum"));
                cs.Add(Cand("c", "2026-11-03", "chrome.exe", "chatgpt.com", "chat", "quarterly report draft about budget numbers"));
                List<string> q = RecallEngine.Tokenize("quarterly budget report");

                List<RecallMatch> h = RecallEngine.Rank(q, cs, 5, null, null);
                Check("recall.rank returns only relevant", h.Count == 2, "count=" + h.Count);
                Check("recall.rank tie -> newer day first", h.Count == 2 && h[0].Entry.EntryId == "c", h.Count > 0 ? h[0].Entry.EntryId : "none");

                List<RecallMatch> h2 = RecallEngine.Rank(q, cs, 5, null, "c");
                Check("recall.rank excludes the seed entry", h2.Count == 1 && h2[0].Entry.EntryId == "a", "count=" + h2.Count);

                List<RecallMatch> h3 = RecallEngine.Rank(q, cs, 5, "github.com", null);
                Check("recall.rank same-host boost reorders", h3.Count == 2 && h3[0].Entry.EntryId == "a", h3.Count > 0 ? h3[0].Entry.EntryId : "none");

                List<RecallMatch> h4 = RecallEngine.Rank(RecallEngine.Tokenize("quarterly zebra"), cs, 5, null, null);
                Check("recall.rank AND semantics", h4.Count == 0, "count=" + h4.Count);

                cs.Add(Cand("d", "2026-10-01", "word.exe", null, "quarterly budget report", "unrelated body text"));
                List<RecallMatch> h5 = RecallEngine.Rank(q, cs, 5, null, null);
                Check("recall.rank title outweighs body", h5.Count == 3 && h5[0].Entry.EntryId == "d", h5.Count > 0 ? h5[0].Entry.EntryId : "none");

                List<RecallMatch> h6 = RecallEngine.Rank(q, cs, 1, null, null);
                Check("recall.rank honours topK", h6.Count == 1, "count=" + h6.Count);

                string longBody = new string('x', 300) + " the quarterly numbers " + new string('y', 300);
                List<string> mt = new List<string>(); mt.Add("quarterly");
                string sn = RecallEngine.Snippet(longBody, mt);
                Check("recall.snippet is windowed around the term", sn.Contains("quarterly") && sn.Length < 200 && sn.StartsWith("…"), "len=" + sn.Length);
            } catch (Exception e) { Check("recall (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- ProofReader ----------------
            try {
                List<ProofIssue> issues = ProofReader.Check("This  is a a test .It has  double spaces and and repeats.");
                bool rep = false, spc = false;
                StringBuilder kinds = new StringBuilder();
                foreach (ProofIssue pi in issues) {
                    if (pi.Kind == ProofKind.Repetition) rep = true;
                    if (pi.Kind == ProofKind.Spacing) spc = true;
                    kinds.Append(pi.Kind.ToString()).Append(':').Append(pi.Before).Append("->").Append(pi.Replacement == null ? "<none>" : pi.Replacement).Append(" | ");
                }
                Check("proof finds issues", issues.Count > 0, "count=" + issues.Count);
                Check("proof flags repeated word", rep, kinds.ToString());
                Check("proof flags spacing", spc, null);
                List<ProofIssue> clean = ProofReader.Check("This is a clean sentence.");
                Check("proof leaves clean text alone", clean.Count == 0, "count=" + clean.Count);
                bool spansOk = true;
                string src = "This  is a a test .It has  double spaces and and repeats.";
                foreach (ProofIssue pi in issues) {
                    if (pi.Start < 0 || pi.Length < 0 || pi.Start + pi.Length > src.Length) spansOk = false;
                }
                Check("proof spans stay inside the text", spansOk, null);
                Check("proof handles empty", ProofReader.Check("").Count == 0, null);
            } catch (Exception e) { Check("proof (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- Redaction ----------------
            try {
                Check("redact openai key", Redaction.Mask("key is sk-proj-ABCDEFGH0123456789ij done").Contains("[REDACTED]"), null);
                Check("redact github pat", Redaction.Mask("tok ghp_ABCDEFGHIJKLMNOPQRSTUV12345 x").Contains("[REDACTED]"), null);
                Check("redact aws akia", Redaction.Mask("id AKIA" + new string('A', 16) + " here").Contains("[REDACTED]"), null);
                Check("redact google key", Redaction.Mask("g AIza" + new string('a', 35) + " X").Contains("[REDACTED]"), null);
                Check("redact slack token", Redaction.Mask("t xoxb-123456789012-abcdef here").Contains("[REDACTED]"), null);
                Check("redact stripe key", Redaction.Mask("k sk_live_ABCDEFGHIJKLMNOP1234 end").Contains("[REDACTED]"), null);
                Check("redact jwt", Redaction.Mask("auth eyJhbGciOiJIUzI1.eyJzdWIiOiIxMjM0.SflKxwRJSMeKKF2 z").Contains("[REDACTED]"), null);
                Check("redact pem", Redaction.Mask("-----BEGIN RSA PRIVATE KEY-----\nabcd\n-----END RSA PRIVATE KEY-----").Contains("[REDACTED]"), null);
                Check("redact password assign", Redaction.Mask("password = hunter2secret").Contains("[REDACTED]"), null);
                Check("redact url creds", Redaction.Mask("go https://user:p4ss@example.com/x now").Contains("[REDACTED]"), null);
                Check("redact bearer header", Redaction.Mask("Authorization: Bearer abcdef0123456789XYZ").Contains("[REDACTED]"), null);

                string secret = "sk-proj-ABCDEFGH0123456789ij";
                string masked = Redaction.Mask("key is " + secret + " done");
                Check("redact removes the secret", !masked.Contains(secret), masked);

                int rn;
                Redaction.Mask("ghp_ABCDEFGHIJKLMNOPQRSTUV12345 and AKIA" + new string('A', 16), out rn);
                Check("redact count counts matches", rn == 2, "n=" + rn);

                string plain = "The quick brown fox types a normal sentence about budgets.";
                Check("redact leaves prose alone", Redaction.Mask(plain) == plain, null);
                Check("redact empty safe", Redaction.Mask("") == "", null);
                Check("redact null safe", Redaction.Mask((string)null) == null, null);
            } catch (Exception e) { Check("redact (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- MiniJson ----------------
            try {
                string json = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"Hi \\u00e9 \\\"q\\\"\\nline \\ud83d\\ude00\"}}],\"usage\":{\"total_tokens\":12}}";
                object root = MiniJson.Parse(json);
                string content = MiniJson.Str(MiniJson.Get(MiniJson.Get(MiniJson.At(MiniJson.Get(root, "choices"), 0), "message"), "content"));
                Check("json parses nested + escapes", content == "Hi é \"q\"\nline 😀", content == null ? "<null>" : content.Replace("\n", "\\n"));
                string rt = MiniJson.Write(root);
                object root2 = MiniJson.Parse(rt);
                string content2 = MiniJson.Str(MiniJson.Get(MiniJson.Get(MiniJson.At(MiniJson.Get(root2, "choices"), 0), "message"), "content"));
                Check("json write/parse round-trips", content2 == content, null);
                Check("json missing key is null-safe", MiniJson.Str(MiniJson.Get(root, "nope")) == null, null);
                bool badOk;
                try { object bad = MiniJson.Parse("{\"a\": [1, 2"); badOk = (bad == null); } catch { badOk = true; }
                Check("json rejects truncated input", badOk, null);
            } catch (Exception e) { Check("json (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- Crypto + storage seam ----------------
            CaptureProtection cp = null;
            try {
                cp = startedWithKey ? CaptureProtection.Unlock() : CaptureProtection.Enable();
                Check("crypto key available", cp != null, null);

                string secret = "secret text é 日本語\nline2 alpha-marker-XYZ";
                byte[] blob = cp.EncryptString(secret);
                Check("crypto round-trips", cp.DecryptString(blob) == secret, null);
                Check("crypto output looks encrypted", CaptureProtection.LooksEncrypted(blob), null);
                Check("crypto hides plaintext", IndexOf(blob, Encoding.UTF8.GetBytes("alpha-marker-XYZ")) < 0, null);
                byte[] blob2 = cp.EncryptString(secret);
                Check("crypto uses a fresh IV", Convert.ToBase64String(blob) != Convert.ToBase64String(blob2), null);

                byte[] tampered = (byte[])blob.Clone();
                tampered[tampered.Length - 1] ^= 0x01;
                bool tamperCaught = false;
                try { cp.DecryptString(tampered); } catch (CaptureProtectionException) { tamperCaught = true; } catch { }
                Check("crypto detects tampering", tamperCaught, null);

                byte[] shortBlob = new byte[20];
                Array.Copy(blob, shortBlob, 20);
                bool truncCaught = false;
                try { cp.DecryptString(shortBlob); } catch (CaptureProtectionException) { truncCaught = true; } catch { }
                Check("crypto rejects truncated blob", truncCaught, null);

                // plaintext path (default)
                MarkdownStore.Protection = null;
                MarkdownStore.Append(new DateTime(1997, 3, 3, 10, 0, 0), "test.exe", "t", null, null, "typed", "seam plaintext check");
                string p3 = Path.Combine(cap, "1997-03-03.md");
                Check("seam plaintext writes .md", File.Exists(p3) && !File.Exists(p3 + ".enc"), null);
                Check("seam plaintext ReadDay", MarkdownStore.ReadDay("1997-03-03").Contains("seam plaintext check"), null);

                // encrypted path
                MarkdownStore.Protection = cp;
                MarkdownStore.Append(new DateTime(1997, 3, 4, 10, 0, 0), "test.exe", "t", "example.com", "/p", "typed", "seam encrypted alpha-marker-XYZ");
                MarkdownStore.Append(new DateTime(1997, 3, 4, 10, 5, 0), "test.exe", "t", null, null, "paste", "seam encrypted beta-marker-QRS");
                string p4 = Path.Combine(cap, "1997-03-04.md");
                Check("seam encrypted writes only .md.enc", File.Exists(p4 + ".enc") && !File.Exists(p4), null);
                byte[] raw = File.ReadAllBytes(p4 + ".enc");
                Check("seam encrypted file hides plaintext", IndexOf(raw, Encoding.UTF8.GetBytes("alpha-marker-XYZ")) < 0 && CaptureProtection.LooksEncrypted(raw), null);
                string day4 = MarkdownStore.ReadDay("1997-03-04");
                Check("seam encrypted append keeps both entries", day4.Contains("alpha-marker-XYZ") && day4.Contains("beta-marker-QRS"), null);
                Check("seam Read(.md path) falls through to .enc", MarkdownStore.Read(p4).Contains("beta-marker-QRS"), null);

                // CRITICAL (data-loss): if the existing .enc cannot be decrypted, Append must
                // NOT overwrite it with just the new entry — it must throw and preserve the file.
                byte[] goodEnc = File.ReadAllBytes(p4 + ".enc");
                byte[] corrupt = (byte[])goodEnc.Clone();
                corrupt[corrupt.Length - 1] ^= 0x01;              // tamper -> HMAC fails on decrypt
                File.WriteAllBytes(p4 + ".enc", corrupt);
                bool appendRefused = false;
                try {
                    MarkdownStore.Append(new DateTime(1997, 3, 4, 10, 9, 0), "test.exe", "t", null, null, "typed", "should-not-land-gamma");
                } catch { appendRefused = true; }
                byte[] afterCorrupt = File.ReadAllBytes(p4 + ".enc");
                Check("data-loss: corrupt .enc append is refused", appendRefused, null);
                Check("data-loss: corrupt .enc is preserved, not overwritten",
                    afterCorrupt.Length == corrupt.Length && IndexOf(afterCorrupt, Encoding.UTF8.GetBytes("should-not-land")) < 0, "len=" + afterCorrupt.Length);
                File.WriteAllBytes(p4 + ".enc", goodEnc);         // restore the good ciphertext
                string day4b = MarkdownStore.ReadDay("1997-03-04");
                Check("data-loss: original entries intact after the refused append",
                    day4b.Contains("alpha-marker-XYZ") && day4b.Contains("beta-marker-QRS") && !day4b.Contains("gamma"), null);

                bool listed = false, listedPathEnc = false;
                foreach (CaptureFile cf in MarkdownStore.ListFiles()) {
                    if (cf.Name == "1997-03-04.md") { listed = true; listedPathEnc = cf.Path.EndsWith(".md.enc", StringComparison.OrdinalIgnoreCase); }
                }
                Check("seam ListFiles normalises the .enc day name", listed && listedPathEnc, null);
                List<ParsedEntry> parsed = CaptureParser.Parse("1997-03-04", day4);
                Check("library parser reads an encrypted day", parsed != null && parsed.Count == 2, "entries=" + (parsed == null ? -1 : parsed.Count));
                Check("no temp files left behind", Directory.GetFiles(cap, "*.tmp").Length == 0, null);

                // retention drift guard (never deletes: nothing is older than year 1)
                Check("retention refuses a stale digest", MarkdownStore.RetentionApply("0001-01-01", "bogus", 0) == -1, null);
                Check("retention accepts a matching empty set", MarkdownStore.RetentionApply("0001-01-01", RetentionPolicy.BuildDigest(new List<string>()), 0) == 0, null);

                if (!realCaptures) {
                    // bulk convert: only the throwaway 1997 files are present
                    MarkdownStore.Protection = null;
                    MarkdownStore.Append(new DateTime(1997, 3, 5, 9, 0, 0), "test.exe", "t", null, null, "typed", "bulk gamma-marker-TUV");
                    MarkdownStore.EncryptAllToEnc(null);
                    Check("bulk encrypt removes every plaintext day", Directory.GetFiles(cap, "*.md").Length == 0 && Directory.GetFiles(cap, "*.md.enc").Length == 3, "md=" + Directory.GetFiles(cap, "*.md").Length + " enc=" + Directory.GetFiles(cap, "*.md.enc").Length);
                    Check("bulk encrypt turns protection on", MarkdownStore.Protection != null, null);
                    Check("bulk encrypt keeps content readable", MarkdownStore.ReadDay("1997-03-05").Contains("gamma-marker-TUV") && MarkdownStore.ReadDay("1997-03-03").Contains("seam plaintext check"), null);
                    MarkdownStore.Append(new DateTime(1997, 3, 5, 9, 5, 0), "test.exe", "t", null, null, "typed", "after-encrypt delta-marker");
                    Check("capture after enabling stays encrypted", !File.Exists(Path.Combine(cap, "1997-03-05.md")) && MarkdownStore.ReadDay("1997-03-05").Contains("delta-marker"), null);

                    MarkdownStore.DecryptAllToMd(null);
                    Check("bulk decrypt restores plaintext", Directory.GetFiles(cap, "*.md.enc").Length == 0 && Directory.GetFiles(cap, "*.md").Length == 3, "md=" + Directory.GetFiles(cap, "*.md").Length + " enc=" + Directory.GetFiles(cap, "*.md.enc").Length);
                    Check("bulk decrypt turns protection off", MarkdownStore.Protection == null, null);
                    string d5 = File.ReadAllText(Path.Combine(cap, "1997-03-05.md"), Encoding.UTF8);
                    Check("bulk decrypt content intact", d5.Contains("gamma-marker-TUV") && d5.Contains("delta-marker"), null);

                    // full retention round-trip over the throwaway files only
                    RetentionPreview pv = RetentionPolicy.Preview(7);
                    Check("retention preview counts old days", pv != null && pv.FileCount == 3 && pv.EntryCount == 5, pv == null ? "null" : ("files=" + pv.FileCount + " entries=" + pv.EntryCount));
                    MarkdownStore.Append(new DateTime(1997, 3, 6, 9, 0, 0), "test.exe", "t", null, null, "typed", "arrived after the preview");
                    bool refused = false;
                    try { RetentionPolicy.Apply(pv); } catch (InvalidOperationException) { refused = true; }
                    Check("retention refuses when files changed after preview", refused && Directory.GetFiles(cap, "*.md").Length == 4, "md=" + Directory.GetFiles(cap, "*.md").Length);
                    RetentionPreview pv2 = RetentionPolicy.Preview(7);
                    int del = RetentionPolicy.Apply(pv2);
                    Check("retention deletes exactly the previewed days", del == 4 && Directory.GetFiles(cap).Length == 0, "deleted=" + del + " left=" + Directory.GetFiles(cap).Length);
                } else {
                    Console.WriteLine("SKIP bulk-convert + retention round-trip (real captures present)");
                }
            } catch (Exception e) {
                Check("crypto/seam (no exception)", false, e.GetType().Name + ": " + e.Message);
            } finally {
                MarkdownStore.Protection = null;
                try {
                    foreach (string f in Directory.GetFiles(cap, "1997-03-0*")) { try { File.Delete(f); } catch { } }
                } catch { }
                try {
                    if (!startedWithKey && CaptureProtection.KeyExists()) {
                        CaptureProtection mine = cp != null ? cp : CaptureProtection.Unlock();
                        if (mine != null) mine.Disable();
                    }
                } catch (Exception e) { Console.WriteLine("CLEANUP WARNING: " + e.Message); }
                try {
                    string vault = Path.Combine(MarkdownStore.DataRoot, "vault");
                    if (Directory.Exists(vault) && Directory.GetFileSystemEntries(vault).Length == 0) Directory.Delete(vault);
                } catch { }
            }
            // ---------------- Backup import: masking + idempotency ----------------
            try {
                string iday = "1998-02-02";
                string rawSecret = "ghp_ABCDEFGHIJKLMNOPQRSTUV12345";
                string bodyText = "deploy with token " + rawSecret + " now";
                string bkp = Path.Combine(MarkdownStore.DataRoot, "tr_import_test.bak");
                foreach (string f in Directory.GetFiles(cap, iday + ".md*")) { try { File.Delete(f); } catch { } }
                try { if (File.Exists(bkp)) File.Delete(bkp); } catch { }

                // Simulate a foreign / older backup: write the day with an UNMASKED secret.
                // MarkdownStore.Append is the raw writer; WriteQueue is what normally masks.
                MarkdownStore.Append(DateTime.Parse(iday + " 10:00:00", System.Globalization.CultureInfo.InvariantCulture),
                                     "notepad", "note", null, null, "typed", bodyText);
                Check("import precheck: raw secret on disk", MarkdownStore.ReadDay(iday).Contains(rawSecret), null);

                // Export (unencrypted), then remove the local day so import writes it fresh.
                BackupArchive.Export(bkp, null);
                foreach (string f in Directory.GetFiles(cap, iday + ".md*")) { try { File.Delete(f); } catch { } }
                Check("import: day removed before import", MarkdownStore.ReadDay(iday).Length == 0, null);

                ImportResult ir1 = BackupArchive.Import(bkp, null);
                string imported = MarkdownStore.ReadDay(iday);
                Check("import masks the secret", imported.Contains("[REDACTED]") && !imported.Contains(rawSecret), null);
                Check("import added the day", ir1 != null && ir1.EntriesAdded >= 1, ir1 == null ? "null" : ("added=" + ir1.EntriesAdded));

                // Masked body on disk fingerprints to the same value the (now-masked)
                // import computes, so a re-import adds nothing.
                ImportResult ir2 = BackupArchive.Import(bkp, null);
                Check("re-import is idempotent", ir2 != null && ir2.EntriesAdded == 0, ir2 == null ? "null" : ("added=" + ir2.EntriesAdded));

                foreach (string f in Directory.GetFiles(cap, iday + ".md*")) { try { File.Delete(f); } catch { } }
                try { File.Delete(bkp); } catch { }
            } catch (Exception e) { Check("import (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- Capture round-trip fidelity (Append -> Parse) ----------------
            // Captured text is arbitrary/untrusted; the library, recall and import dedup
            // all depend on body text surviving MarkdownStore.Append -> CaptureParser.Parse
            // byte-for-byte, including bodies that look like structure or contain fences.
            try {
                string rtDay = "1999-03-03";
                foreach (string f in Directory.GetFiles(cap, rtDay + ".md*")) { try { File.Delete(f); } catch { } }
                string[] bodies = new string[] {
                    "simple one-line body",
                    "line one\nline two\nline three",
                    "has ```backticks``` inside the body",
                    "```text",                                   // collides with the fence info line
                    "``````",                                    // six backticks alone (fence must grow)
                    "### 00:00:00 " + "\u00B7" + " fake header\nstill body",  // header-like body line
                    "- window: fake meta\n- via: fake meta",     // metadata-like body lines
                    "ends with a newline\n",
                    "unicode \u65E5\u672C\u8A9E emoji \uD83D\uDE00 end",
                    "  leading and trailing spaces  ",
                    "blank\n\nline in the middle",
                    "mid-dot " + "\u00B7" + " and a | pipe"
                };
                DateTime baseWhen = DateTime.Parse(rtDay + " 00:00:00", System.Globalization.CultureInfo.InvariantCulture);
                for (int k = 0; k < bodies.Length; k++)
                    MarkdownStore.Append(baseWhen.AddSeconds(k), "notepad", null, null, null, "typed", bodies[k]);

                List<ParsedEntry> rt = CaptureParser.Parse(rtDay, MarkdownStore.ReadDay(rtDay));
                bool countOk = rt != null && rt.Count == bodies.Length;
                Check("roundtrip: entry count", countOk, rt == null ? "null" : ("got " + rt.Count + " want " + bodies.Length));
                if (countOk) {
                    int mism = -1;
                    for (int k = 0; k < bodies.Length; k++) {
                        if (!string.Equals(rt[k].Body, bodies[k], StringComparison.Ordinal)) { mism = k; break; }
                    }
                    Check("roundtrip: all bodies identical", mism < 0,
                          mism < 0 ? null : ("case " + mism + " got <" + rt[mism].Body + ">"));
                }
                foreach (string f in Directory.GetFiles(cap, rtDay + ".md*")) { try { File.Delete(f); } catch { } }
            } catch (Exception e) { Check("roundtrip (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- CaptureReconciler (what becomes one saved entry) ----------------
            // Fully deterministic: every feed + Tick takes an explicit timestamp and commit
            // is an injected callback, so we assert on the exact emitted CaptureRecords.
            try {
                DateTime T = new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Local);

                // typed-only session finalizes once on idle, tagged "typed".
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    rc.FeedKeystroke(T, "notepad", "t", null, null, "hello", false);
                    rc.Tick(T.AddMilliseconds(5000));
                    Check("recon typed commits once", rec.Count == 1 && rec[0].Text == "hello" && rec[0].Via == "typed",
                          "count=" + rec.Count + (rec.Count > 0 ? " via=" + rec[0].Via : ""));
                    Check("recon typed stats", rc.Stats.KeystrokeOnly == 1 && rc.Stats.SessionsCommitted == 1, null);
                }

                // AI-site Enter finalizes immediately (one entry per message).
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    rc.FeedKeystroke(T, "chrome", "t", "chatgpt.com", "/", "ask", true);
                    Check("recon AI-enter commits immediately", rec.Count == 1 && rec[0].Text == "ask\n" && rec[0].Via == "typed (enter)",
                          "count=" + rec.Count + (rec.Count > 0 ? " via=" + rec[0].Via : ""));
                }

                // Non-AI Enter is a soft break: no commit until idle; the '\n' is kept.
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    rc.FeedKeystroke(T, "notepad", "t", null, null, "line", true);
                    Check("recon non-AI enter waits", rec.Count == 0, "count=" + rec.Count);
                    rc.Tick(T.AddMilliseconds(5000));
                    Check("recon non-AI enter commits on idle", rec.Count == 1 && rec[0].Text == "line\n", "count=" + rec.Count);
                }

                // A UIA field snapshot supersedes the reconstructed typing.
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    ContextSnapshot ctx = new ContextSnapshot("chrome", "t", "github.com", "/x");
                    rc.FeedKeystroke(T, "chrome", "t", "github.com", "/x", "helo", false);
                    rc.FeedFieldSnapshot(T.AddMilliseconds(100), "chrome", "hello world", "fid1", ctx);
                    rc.Tick(T.AddMilliseconds(6000));
                    Check("recon field supersedes typing", rec.Count == 1 && rec[0].Text == "hello world" && rec[0].Via.StartsWith("field"),
                          "count=" + rec.Count + (rec.Count > 0 ? " via=" + rec[0].Via : ""));
                    Check("recon field stats", rc.Stats.FieldSuperseded == 1 && rc.Stats.KeystrokeOnly == 0, null);
                }

                // A pending paste is folded into a same-episode field snapshot (ONE record).
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    ContextSnapshot ctx = new ContextSnapshot("chrome", "t", "github.com", "/x");
                    rc.FeedClipboard(T, "PASTE", "PASTED", ctx);
                    rc.FeedFieldSnapshot(T.AddMilliseconds(100), "chrome", "before PASTED after", "fid2", ctx);
                    rc.Tick(T.AddMilliseconds(6000));
                    Check("recon paste folded into field", rec.Count == 1 && rec[0].Text == "before PASTED after", "count=" + rec.Count);
                    Check("recon paste folded via", rec.Count == 1 && rec[0].Via.IndexOf("incl. paste", StringComparison.Ordinal) >= 0,
                          rec.Count > 0 ? rec[0].Via : "-");
                    Check("recon paste folded stats", rc.Stats.PastesFolded == 1 && rc.Stats.StandalonePaste == 0, null);
                }

                // A paste with no field snapshot is written on its own on idle.
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    rc.FeedClipboard(T, "PASTE", "PASTED", new ContextSnapshot("notepad", "t", null, null));
                    rc.Tick(T.AddMilliseconds(6000));
                    Check("recon standalone paste", rec.Count == 1 && rec[0].Text == "PASTED" && rec[0].Via == "paste",
                          "count=" + rec.Count + (rec.Count > 0 ? " via=" + rec[0].Via : ""));
                    Check("recon standalone paste stat", rc.Stats.StandalonePaste == 1, null);
                }

                // Copy / cut commit immediately and independently of the typing session.
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    rc.FeedClipboard(T, "COPY", "COPIED", new ContextSnapshot("notepad", "t", null, null));
                    rc.FeedClipboard(T.AddMilliseconds(10), "CUT", "CUTTX", new ContextSnapshot("notepad", "t", null, null));
                    Check("recon copy immediate", rec.Count == 2 && rec[0].Via == "copy" && rec[0].Text == "COPIED", "count=" + rec.Count);
                    Check("recon cut immediate", rec.Count == 2 && rec[1].Via == "cut" && rec[1].Text == "CUTTX", null);
                }

                // A late field snapshot for a just-finalized episode is dropped (double-record guard).
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    ContextSnapshot ctx = new ContextSnapshot("chrome", "t", "github.com", "/k");
                    rc.FeedKeystroke(T, "chrome", "t", "github.com", "/k", "typed text", false);
                    rc.Tick(T.AddMilliseconds(5000));                               // keystroke-only finalize (commit #1)
                    rc.FeedFieldSnapshot(T.AddMilliseconds(5500), "chrome", "late field text", "fidK", ctx); // late
                    rc.Tick(T.AddMilliseconds(6000));
                    Check("recon late snapshot dropped", rec.Count == 1 && rc.Stats.LateSnapshotsDropped == 1,
                          "count=" + rec.Count + " dropped=" + rc.Stats.LateSnapshotsDropped);
                }

                // Switching episodes finalizes the previous session.
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    rc.FeedKeystroke(T, "appA", "t", null, null, "aaa", false);
                    rc.FeedKeystroke(T.AddMilliseconds(100), "appB", "t", null, null, "bbb", false);
                    Check("recon episode switch finalizes prev", rec.Count == 1 && rec[0].Text == "aaa", "count=" + rec.Count);
                    rc.Tick(T.AddMilliseconds(5200));
                    Check("recon episode switch commits both", rec.Count == 2 && rec[1].Text == "bbb", "count=" + rec.Count);
                }

                // Whitespace-only typing produces no entry.
                {
                    List<CaptureRecord> rec = new List<CaptureRecord>();
                    CaptureReconciler rc = new CaptureReconciler(delegate(CaptureRecord r) { rec.Add(r); });
                    rc.FeedKeystroke(T, "notepad", "t", null, null, "   ", false);
                    rc.Tick(T.AddMilliseconds(5000));
                    Check("recon whitespace not committed", rec.Count == 0, "count=" + rec.Count);
                }
            } catch (Exception e) { Check("recon (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ------- CAPTURE CHAIN PER APP (end to end: reconciler -> real writer -> Markdown file -> parser) -------
            // "Any place you can type should record." For each app the owner named, drive the exact
            // signals the live capture chain feeds, through the REAL reconciler and the REAL
            // MarkdownStore writer, then read the day back through the REAL parser and assert one
            // correctly-labelled entry landed on disk. This proves every layer the app controls,
            // end to end. It cannot drive the OS keyboard hook itself (only physical typing does;
            // the Diagnostics "keys seen" counter tracks that at runtime).
            try {
                string d = "1997-07-07";
                foreach (string f in Directory.GetFiles(cap, d + ".md*")) { try { File.Delete(f); } catch { } }
                DateTime B = new DateTime(1997, 7, 7, 9, 0, 0, DateTimeKind.Local);
                Action<CaptureRecord> toDisk = delegate(CaptureRecord r) {
                    // Mirror the live CaptureWriter: redact, then append to the day file on disk.
                    MarkdownStore.Append(r.When, r.App, r.Title, r.Host, r.Path, r.Via, Redaction.Mask(r.Text));
                };

                // Keystroke-only apps (no UIA field snapshot) -> saved via "typed".
                FeedTyped(toDisk, B.AddSeconds(1), "notepad.exe",  "Untitled - Notepad",     null, null, "meeting notes draft");
                FeedTyped(toDisk, B.AddSeconds(2), "explorer.exe", "Search Results",         null, null, "quarterly budget file");
                FeedTyped(toDisk, B.AddSeconds(3), "ms-teams.exe", "Chat | Microsoft Teams", null, null, "status update for standup");
                FeedTyped(toDisk, B.AddSeconds(4), "outlook.exe",  "Inbox - Outlook",        null, null, "reply to the vendor");
                FeedTyped(toDisk, B.AddSeconds(5), "code.exe",     "Program.cs - VS Code",   null, null, "add a null check here");

                // Browser on DIFFERENT sites: the field snapshot supersedes -> saved via "field",
                // each site its own entry with its own host.
                FeedField(toDisk, B.AddSeconds(6), "chrome.exe", "Issue - GitHub",  "github.com",  "/acme/app/issues/1", "repro crash on save");
                FeedField(toDisk, B.AddSeconds(7), "chrome.exe", "Google Search",   "google.com",  "/search",            "windows keyboard hook");
                FeedField(toDisk, B.AddSeconds(8), "chrome.exe", "New chat",        "chatgpt.com", "/",                  "summarise these notes");

                List<ParsedEntry> es = CaptureParser.Parse(d, MarkdownStore.ReadDay(d));
                Check("e2e all apps saved one entry each", es != null && es.Count == 8,
                      "count=" + (es == null ? "null" : es.Count.ToString()));

                CheckApp(es, "notepad.exe",  null,          "typed", "meeting notes draft");
                CheckApp(es, "explorer.exe", null,          "typed", "quarterly budget file");
                CheckApp(es, "ms-teams.exe", null,          "typed", "status update for standup");
                CheckApp(es, "outlook.exe",  null,          "typed", "reply to the vendor");
                CheckApp(es, "code.exe",     null,          "typed", "add a null check here");
                CheckApp(es, "chrome.exe",   "github.com",  "field", "repro crash on save");
                CheckApp(es, "chrome.exe",   "google.com",  "field", "windows keyboard hook");
                CheckApp(es, "chrome.exe",   "chatgpt.com", "field", "summarise these notes");

                // None of the named apps is on the always-excluded keystroke block list.
                string[] named = { "notepad", "explorer", "ms-teams", "teams", "outlook", "code", "chrome", "msedge", "firefox", "slack" };
                bool anyBlocked = false; string blocked = "";
                foreach (string a in named) if (GlobalKeyboardCapture.IsBlockedProcess(a)) { anyBlocked = true; blocked += a + " "; }
                Check("e2e named apps are not keystroke-blocked", !anyBlocked, blocked);

                foreach (string f in Directory.GetFiles(cap, d + ".md*")) { try { File.Delete(f); } catch { } }
            } catch (Exception e) { Check("e2e per-app (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- injected-key + VK_PACKET decoding (hook helpers) ----------------
            try {
                // IsInjected: only the injected flags (0x10 / 0x02) count; ordinary flags do not.
                Check("inject flag 0x10 is injected", GlobalKeyboardCapture.IsInjected(0x10), null);
                Check("inject flag 0x02 (lower IL) is injected", GlobalKeyboardCapture.IsInjected(0x02), null);
                Check("inject flag extended-only not injected", !GlobalKeyboardCapture.IsInjected(0x01), null);
                Check("inject flag up+extended not injected", !GlobalKeyboardCapture.IsInjected(0x81), null);
                Check("inject flag zero not injected", !GlobalKeyboardCapture.IsInjected(0x00), null);
                Check("inject flag injected+extended still injected", GlobalKeyboardCapture.IsInjected(0x11), null);

                // DecodePacketChar: scanCode low word is a UTF-16 unit; NUL -> null; high word ignored.
                Check("packet decodes ASCII", GlobalKeyboardCapture.DecodePacketChar((uint)'A') == "A", null);
                Check("packet decodes BMP unicode", GlobalKeyboardCapture.DecodePacketChar(0x00E9) == "é", null); // é
                Check("packet NUL is null", GlobalKeyboardCapture.DecodePacketChar(0) == null, null);
                Check("packet ignores high word", GlobalKeyboardCapture.DecodePacketChar(0xAB0000 | (uint)'z') == "z", null);
            } catch (Exception e) { Check("inject/packet (no exception)", false, e.GetType().Name + ": " + e.Message); }

            // ---------------- process-name resolution (hook hot path) ----------------
            try {
                Check("procname strips dir + .exe", ProcessNames.Strip("C:\\Windows\\System32\\notepad.exe") == "notepad", null);
                Check("procname bare exe", ProcessNames.Strip("chrome.exe") == "chrome", null);
                Check("procname no extension", ProcessNames.Strip("C:\\x\\App") == "App", null);
                Check("procname empty is null", ProcessNames.Strip("") == null, null);
                Check("procname case-insensitive ext", ProcessNames.Strip("Thing.EXE") == "Thing", null);

                uint myPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                string fast = ProcessNames.Fast(myPid);
                string mgd;
                using (var p = System.Diagnostics.Process.GetProcessById((int)myPid)) mgd = p.ProcessName;
                Check("procname fast resolves self", !string.IsNullOrEmpty(fast), "fast=" + (fast == null ? "<null>" : fast));
                Check("procname fast == managed", string.Equals(fast, mgd, StringComparison.OrdinalIgnoreCase), "fast=" + fast + " mgd=" + mgd);
                Check("procname resolve == managed", string.Equals(ProcessNames.Resolve(myPid), mgd, StringComparison.OrdinalIgnoreCase), null);
                Check("procname fast bad pid is null", ProcessNames.Fast(0xFFFFFFFC) == null, null);
                Check("procname resolve pid 0 is null", ProcessNames.Resolve(0) == null, null);
            } catch (Exception e) { Check("procname (no exception)", false, e.GetType().Name + ": " + e.Message); }

            Console.WriteLine("postcondition: keyExists=" + CaptureProtection.KeyExists() + " captureFiles=" + Directory.GetFiles(cap).Length);

            Console.WriteLine();
            Console.WriteLine(fails == 0 ? "ALL PASS" : ("FAILURES: " + fails));
            return fails == 0 ? 0 : 1;
        }
    }
}
