// Deterministic, OFFLINE English writing checks. A direct port of
// packages/writing-style/proofread.ts.
//
// This is NOT a grammar checker, an AI rewrite engine, or anything that touches
// the network, disk, keyboard or clipboard. It is a pure function over a string
// the user has explicitly asked to check: it returns a list of suggestions for
// the user to review and never edits, stores, or transmits anything.
//
// Five independent regex passes, each guarded by the same 250 ms match timeout
// used in Redaction.cs so pathological input can never hang the caller, and each
// wrapped so a single misbehaving pass can never throw into the UI:
//   1. spacing        - two or more spaces wedged between words
//   2. repetition     - an immediately repeated word ("the the")
//   3. punctuation    - "!!!" / "???" runs
//   4. trailing-space - whitespace at the end of a line (the only Multiline pass)
//   5. length         - sentences longer than 40 words (advisory, no replacement)
//
// Differences from the TypeScript source, all deliberate:
//   * ProofIssue exposes Length (end - start) instead of the TS "end"; the
//     overlap filter reconstructs end as Start + Length.
//   * Over-long input is truncated to the first 12,000 characters and a flag is
//     raised, instead of throwing a RangeError as the TS does.
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace TypingRecorder {

    internal enum ProofKind { Spacing, Repetition, Punctuation, Length, TrailingSpace }

    /// <summary>
    /// One advisory writing suggestion over a span of the checked text. Replacement
    /// is null when the pass offers no substitution (long-sentence notes), and an
    /// empty-but-non-null string when the suggestion is to delete the span
    /// (trailing whitespace). That distinction drives the overlap filter.
    /// </summary>
    internal sealed class ProofIssue {
        public ProofKind Kind;
        public int Start;         // UTF-16 offset of the span within the checked text
        public int Length;        // span length in UTF-16 code units (end = Start + Length)
        public string Before;     // the matched text (sentence notes carry the first 180 chars)
        public string Replacement; // suggested replacement, or null when there is none
        public string Message;    // human-readable explanation for review
    }

    /// <summary>
    /// Stateless offline proofreader. No model, no network, no storage.
    /// </summary>
    internal static class ProofReader {

        const int MaxText = 12000;            // characters actually inspected
        const int MaxIssues = 50;             // hard cap collected before de-conflicting
        const int LongSentenceWords = 40;     // "> 40 words" is flagged as long
        const int LengthPreviewChars = 180;   // how much of a long sentence Before keeps

        static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

        // Two-plus spaces between non-space characters.
        static readonly Regex SpacingRegex =
            new Regex(@"(?<=\S) {2,}(?=\S)", RegexOptions.None, MatchTimeout);

        // A lowercase word immediately repeated; IgnoreCase mirrors the TS /i flag,
        // and the backreference captures the first occurrence as the replacement.
        static readonly Regex RepetitionRegex =
            new Regex(@"\b([a-z][a-z'\-]*)[ \t]+\1\b", RegexOptions.IgnoreCase, MatchTimeout);

        // Three or more "!" or "?" in a row.
        static readonly Regex PunctuationRegex =
            new Regex(@"(?:!{3,}|\?{3,})", RegexOptions.None, MatchTimeout);

        // Trailing blanks before a line break or end of text. This is the ONLY
        // Multiline pass, so $ matches at each line end (mirrors the TS /gm flag).
        static readonly Regex TrailingSpaceRegex =
            new Regex(@"[ \t]+(?=\r?\n|$)", RegexOptions.Multiline, MatchTimeout);

        // Sentence splitter: a run of non-terminator, non-newline characters closed
        // by sentence-ending punctuation or the end of input. Deliberately NOT
        // Multiline so $ means end-of-input, exactly as the non-/m TS regex does.
        static readonly Regex SentenceRegex =
            new Regex(@"[^.!?\n]+(?:[.!?]+|$)", RegexOptions.None, MatchTimeout);

        // Word counter for the length pass: a letter/number run with an optional
        // apostrophe (straight or curly U+2019) continuation. Written as a
        // non-verbatim literal so ’ is the curly apostrophe regardless of how
        // this source file is encoded on disk.
        static readonly Regex WordRegex =
            new Regex("[\\p{L}\\p{N}]+(?:['’][\\p{L}]+)?", RegexOptions.None, MatchTimeout);

        /// <summary>Checks text and discards the truncation flag.</summary>
        internal static List<ProofIssue> Check(string text) {
            bool truncated;
            return Check(text, out truncated);
        }

        /// <summary>
        /// Returns writing suggestions for the given text. Never throws. Over-long
        /// input is clipped to the first 12,000 characters and truncatedToLimit is
        /// set; whitespace-only input yields no issues.
        /// </summary>
        internal static List<ProofIssue> Check(string text, out bool truncatedToLimit) {
            truncatedToLimit = false;
            List<ProofIssue> results = new List<ProofIssue>();
            if (text == null) return results;

            string work = text;
            if (work.Length > MaxText) {
                work = work.Substring(0, MaxText);
                truncatedToLimit = true;
            }
            if (string.IsNullOrWhiteSpace(work)) return results;

            // ---- Pass 1: extra spaces between words -----------------------------
            if (results.Count < MaxIssues) {
                try {
                    foreach (Match m in SpacingRegex.Matches(work)) {
                        if (results.Count >= MaxIssues) break;
                        ProofIssue issue = new ProofIssue();
                        issue.Kind = ProofKind.Spacing;
                        issue.Start = m.Index;
                        issue.Length = m.Length;
                        issue.Before = m.Value;
                        issue.Replacement = " ";
                        issue.Message = "Extra spaces between words. Review before replacing.";
                        results.Add(issue);
                    }
                } catch (RegexMatchTimeoutException) {
                } catch (Exception) {
                }
            }

            // ---- Pass 2: immediately repeated word ------------------------------
            if (results.Count < MaxIssues) {
                try {
                    foreach (Match m in RepetitionRegex.Matches(work)) {
                        if (results.Count >= MaxIssues) break;
                        string word = m.Groups[1].Value;
                        ProofIssue issue = new ProofIssue();
                        issue.Kind = ProofKind.Repetition;
                        issue.Start = m.Index;
                        issue.Length = m.Length;
                        issue.Before = m.Value;
                        issue.Replacement = word;
                        issue.Message = "Possible repeated word “" + word + "”. This may be intentional.";
                        results.Add(issue);
                    }
                } catch (RegexMatchTimeoutException) {
                } catch (Exception) {
                }
            }

            // ---- Pass 3: repeated punctuation -----------------------------------
            if (results.Count < MaxIssues) {
                try {
                    foreach (Match m in PunctuationRegex.Matches(work)) {
                        if (results.Count >= MaxIssues) break;
                        ProofIssue issue = new ProofIssue();
                        issue.Kind = ProofKind.Punctuation;
                        issue.Start = m.Index;
                        issue.Length = m.Length;
                        issue.Before = m.Value;
                        issue.Replacement = m.Value.Substring(0, 1);
                        issue.Message = "Repeated punctuation can feel emphatic. Consider using one mark.";
                        results.Add(issue);
                    }
                } catch (RegexMatchTimeoutException) {
                } catch (Exception) {
                }
            }

            // ---- Pass 4: trailing whitespace (Multiline) ------------------------
            if (results.Count < MaxIssues) {
                try {
                    foreach (Match m in TrailingSpaceRegex.Matches(work)) {
                        if (results.Count >= MaxIssues) break;
                        ProofIssue issue = new ProofIssue();
                        issue.Kind = ProofKind.TrailingSpace;
                        issue.Start = m.Index;
                        issue.Length = m.Length;
                        issue.Before = m.Value;
                        issue.Replacement = "";
                        issue.Message = "Trailing whitespace at the end of a line.";
                        results.Add(issue);
                    }
                } catch (RegexMatchTimeoutException) {
                } catch (Exception) {
                }
            }

            // ---- Pass 5: long sentence (advisory, no replacement) ---------------
            if (results.Count < MaxIssues) {
                try {
                    foreach (Match m in SentenceRegex.Matches(work)) {
                        if (results.Count >= MaxIssues) break;
                        string sentence = m.Value;
                        int wordCount = WordRegex.Matches(sentence).Count;
                        if (wordCount > LongSentenceWords) {
                            ProofIssue issue = new ProofIssue();
                            issue.Kind = ProofKind.Length;
                            issue.Start = m.Index;
                            issue.Length = m.Length;
                            int take = sentence.Length < LengthPreviewChars ? sentence.Length : LengthPreviewChars;
                            issue.Before = sentence.Substring(0, take);
                            issue.Replacement = null;
                            issue.Message = "Long sentence (" + wordCount + " words). Consider splitting it for readability.";
                            results.Add(issue);
                        }
                    }
                } catch (RegexMatchTimeoutException) {
                } catch (Exception) {
                }
            }

            return DeConflict(results);
        }

        /// <summary>
        /// Sorts by (Start, End) and drops a suggestion whose span overlaps the
        /// previous one when both offer a replacement, so two replacements never
        /// target the same characters. Ports the TS .sort().filter() tail exactly:
        /// each issue is compared to its predecessor in the sorted array (not to the
        /// last kept issue), and "offers a replacement" means Replacement != null
        /// so an empty trailing-space replacement still participates while a null
        /// long-sentence note never suppresses anything.
        /// </summary>
        static List<ProofIssue> DeConflict(List<ProofIssue> results) {
            // Stable sort via an index list: the original insertion order is the
            // final tie-breaker so equal (Start, End) keys keep pass order, matching
            // the stable Array.prototype.sort the TS relies on.
            List<int> order = new List<int>(results.Count);
            for (int i = 0; i < results.Count; i++) order.Add(i);
            order.Sort(delegate(int x, int y) {
                ProofIssue a = results[x];
                ProofIssue b = results[y];
                if (a.Start != b.Start) return a.Start < b.Start ? -1 : 1;
                int ae = a.Start + a.Length;
                int be = b.Start + b.Length;
                if (ae != be) return ae < be ? -1 : 1;
                return x < y ? -1 : (x > y ? 1 : 0);
            });

            List<ProofIssue> sorted = new List<ProofIssue>(results.Count);
            for (int i = 0; i < order.Count; i++) sorted.Add(results[order[i]]);

            List<ProofIssue> kept = new List<ProofIssue>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++) {
                ProofIssue item = sorted[i];
                bool drop = false;
                if (i > 0) {
                    ProofIssue prev = sorted[i - 1];
                    int prevEnd = prev.Start + prev.Length;
                    if (item.Start < prevEnd && item.Replacement != null && prev.Replacement != null) {
                        drop = true;
                    }
                }
                if (!drop) kept.Add(item);
            }
            return kept;
        }

        /// <summary>
        /// Rolls a set of issues into a single human-readable line for a consent or
        /// summary dialog, e.g. "4 writing suggestions: 2 extra spaces, 1 repeated
        /// word, 1 long sentence." Reports no contents, only counts by kind.
        /// </summary>
        internal static string Digest(List<ProofIssue> issues) {
            if (issues == null || issues.Count == 0) return "No writing suggestions found.";

            int spacing = 0, repetition = 0, punctuation = 0, length = 0, trailing = 0;
            for (int i = 0; i < issues.Count; i++) {
                switch (issues[i].Kind) {
                    case ProofKind.Spacing: spacing++; break;
                    case ProofKind.Repetition: repetition++; break;
                    case ProofKind.Punctuation: punctuation++; break;
                    case ProofKind.Length: length++; break;
                    case ProofKind.TrailingSpace: trailing++; break;
                }
            }

            List<string> parts = new List<string>();
            if (spacing > 0) parts.Add(Describe(spacing, "extra space", "extra spaces"));
            if (repetition > 0) parts.Add(Describe(repetition, "repeated word", "repeated words"));
            if (punctuation > 0) parts.Add(Describe(punctuation, "repeated-punctuation mark", "repeated-punctuation marks"));
            if (length > 0) parts.Add(Describe(length, "long sentence", "long sentences"));
            if (trailing > 0) parts.Add(Describe(trailing, "trailing space", "trailing spaces"));

            string header = Describe(issues.Count, "writing suggestion", "writing suggestions");
            return header + ": " + string.Join(", ", parts.ToArray()) + ".";
        }

        static string Describe(int n, string one, string many) {
            return n.ToString() + " " + (n == 1 ? one : many);
        }
    }
}
