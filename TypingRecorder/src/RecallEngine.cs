// Scoring engine behind Recall ("find related prompts"). Pure, stateless, no I/O:
// RecallService feeds it tokens + hydrated candidates and it returns ranked
// matches. The tokenizer, stopword set and weights mirror CaptureIndex's library
// search verbatim so Recall and search agree on what "relevant" means. C# 5.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TypingRecorder {

    internal static class RecallEngine {

        // Matches CaptureIndex: a letter followed by >=2 letter/mark/number chars.
        static readonly Regex TermRx =
            new Regex("\\p{L}[\\p{L}\\p{M}\\p{N}]{2,}", RegexOptions.CultureInvariant);

        // The 31-word stopword set, copied verbatim from CaptureIndex.Stop.
        static readonly HashSet<string> Stop = new HashSet<string>(StringComparer.Ordinal) {
            "about","after","again","also","another","before","could","from","have",
            "into","need","only","please","prompt","project","should","some","that",
            "them","there","these","this","using","want","what","when","where","which",
            "with","would","your"
        };

        const double WTitle = 8.0, WHost = 6.0, WApp = 5.0, WVia = 3.0, WBody = 1.0;
        const double SameHostBoost = 4.0;     // small nudge for the seed entry's own site
        const int DefaultTopK = 8;
        const int MaxTopK = 50;
        const int MaxTerms = 12;
        const int SnippetRadius = 70;

        /// <summary>The most matches a single scoring stage should keep. RecallService
        /// ranks day-by-day (to bound memory) and keeps this many per day before the
        /// final global SortAndTrim, so no globally-top match is lost.</summary>
        internal static int MaxStageMatches { get { return MaxTopK; } }

        static string Norm(string s) {
            if (string.IsNullOrEmpty(s)) return "";
            try { return s.Normalize(NormalizationForm.FormKC).ToLowerInvariant(); }
            catch { return s.ToLowerInvariant(); }
        }

        /// <summary>Query/seed text -> up to 12 distinct, non-stopword search terms.</summary>
        internal static List<string> Tokenize(string text) {
            List<string> result = new List<string>();
            if (string.IsNullOrEmpty(text)) return result;
            string n = Norm(text);
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in TermRx.Matches(n)) {
                string term = m.Value;
                if (Stop.Contains(term)) continue;
                if (seen.Add(term)) {
                    result.Add(term);
                    if (result.Count >= MaxTerms) break;
                }
            }
            return result;
        }

        /// <summary>Score + rank candidates (AND over terms), apply the same-host boost,
        /// drop the seed entry, and return the top-K matches (Snippet is filled later).</summary>
        internal static List<RecallMatch> Rank(List<string> terms, List<RecallCandidate> candidates,
                                               int topK, string seedHost, string excludeId) {
            List<RecallMatch> hits = new List<RecallMatch>();
            if (terms == null || terms.Count == 0 || candidates == null) return hits;
            string nSeedHost = Norm(seedHost);

            for (int i = 0; i < candidates.Count; i++) {
                RecallCandidate c = candidates[i];
                if (c == null || c.Entry == null) continue;
                if (!string.IsNullOrEmpty(excludeId) &&
                    string.Equals(c.Entry.EntryId, excludeId, StringComparison.Ordinal)) continue;

                double score;
                List<string> matched;
                if (!Score(terms, c.Entry, c.Body, out score, out matched)) continue; // every term must hit

                if (nSeedHost.Length > 0) {
                    string nHost = Norm(c.Entry.Host);
                    if (nHost.Length > 0 && nHost == nSeedHost) score += SameHostBoost;
                }

                RecallMatch m = new RecallMatch();
                m.Entry = c.Entry;
                m.State = c.State;
                m.Score = score;
                m.MatchedTerms = matched;
                hits.Add(m);
            }

            return SortAndTrim(hits, topK);
        }

        /// <summary>The total order (score desc, then newer day, then higher ordinal) and
        /// top-K cap, shared by Rank and by RecallService's cross-day merge so both agree.</summary>
        internal static List<RecallMatch> SortAndTrim(List<RecallMatch> hits, int topK) {
            if (hits == null) return new List<RecallMatch>();
            hits.Sort(CompareMatches);
            int cap = topK <= 0 ? DefaultTopK : (topK > MaxTopK ? MaxTopK : topK);
            if (hits.Count > cap) hits = hits.GetRange(0, cap);
            return hits;
        }

        static int CompareMatches(RecallMatch a, RecallMatch b) {
            int s = b.Score.CompareTo(a.Score);              // higher score first
            if (s != 0) return s;
            string da = (a.Entry != null && a.Entry.DayKey != null) ? a.Entry.DayKey : "";
            string db = (b.Entry != null && b.Entry.DayKey != null) ? b.Entry.DayKey : "";
            int d = string.Compare(db, da, StringComparison.Ordinal);  // newer day first
            if (d != 0) return d;
            int oa = a.Entry != null ? a.Entry.Ordinal : 0;
            int ob = b.Entry != null ? b.Entry.Ordinal : 0;
            return ob.CompareTo(oa);
        }

        static bool Score(List<string> terms, EntryMeta e, string body, out double score, out List<string> matched) {
            score = 0.0;
            matched = new List<string>();
            string nTitle = Norm(e.Title), nHost = Norm(e.Host), nApp = Norm(e.App), nVia = Norm(e.Via), nBody = Norm(body);
            double s = 0.0;
            for (int i = 0; i < terms.Count; i++) {
                string term = terms[i];
                double w = 0.0;
                if (nTitle.IndexOf(term, StringComparison.Ordinal) >= 0) w += WTitle;
                if (nHost.IndexOf(term, StringComparison.Ordinal) >= 0) w += WHost;
                if (nApp.IndexOf(term, StringComparison.Ordinal) >= 0) w += WApp;
                if (nVia.IndexOf(term, StringComparison.Ordinal) >= 0) w += WVia;
                if (nBody.IndexOf(term, StringComparison.Ordinal) >= 0) { w += WBody; matched.Add(term); }
                if (w == 0.0) return false; // AND semantics: a term that hits nothing drops the candidate
                s += w;
            }
            score = s;
            return true;
        }

        /// <summary>A keyword-in-context excerpt around the first matched term.</summary>
        internal static string Snippet(string body, List<string> matchedTerms) {
            if (string.IsNullOrEmpty(body)) return "";
            string flat = body.Replace("\r", " ").Replace("\n", " ");
            string lower = flat.ToLowerInvariant();
            int at = -1;
            if (matchedTerms != null) {
                for (int i = 0; i < matchedTerms.Count && at < 0; i++) {
                    if (string.IsNullOrEmpty(matchedTerms[i])) continue;
                    at = lower.IndexOf(matchedTerms[i], StringComparison.Ordinal);
                }
            }
            if (at < 0) {
                if (flat.Length <= 2 * SnippetRadius) return flat.Trim();
                return flat.Substring(0, 2 * SnippetRadius).Trim() + "…";
            }
            int start = at - SnippetRadius; if (start < 0) start = 0;
            int end = at + SnippetRadius; if (end > flat.Length) end = flat.Length;
            string excerpt = flat.Substring(start, end - start).Trim();
            if (start > 0) excerpt = "…" + excerpt;
            if (end < flat.Length) excerpt = excerpt + "…";
            return excerpt;
        }
    }
}
