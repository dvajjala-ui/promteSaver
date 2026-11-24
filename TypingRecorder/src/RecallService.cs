// Thread-safe orchestrator behind the "find related prompts" (Recall) feature.
//
// RecallService turns a RecallRequest into a RecallResult over the LIVE capture
// history, using only the EXISTING public CaptureIndex / MarkdownStore /
// CaptureParser APIs so none of those files has to change. It owns the I/O (the
// per-day body reads) and delegates every scoring decision to RecallEngine:
//
//   Run(index, req)
//     -> RecallEngine.Tokenize(req.Text)            : what to search for
//     -> index.Query(metadata-only snapshot)        : which live entries exist
//     -> read + parse each day's file ONCE          : this class' only I/O
//     -> RecallEngine.Rank(terms, candidates, ...)  : scoring / top-K
//     -> RecallEngine.Snippet(body, matchedTerms)   : preview text per match
//
// Run is a pure function of (index snapshot, req): it holds no state, takes no
// lock of its own (CaptureIndex.Query does its own locking, MarkdownStore.Read
// honours the shared Gate) and is safe to call from a background ThreadPool
// thread. Like the library's text search it is an O(n) scan with per-day body
// reads -- acceptable at text scale and bounded by the index's 100000-entry hard
// cap, a hit on which is surfaced as RecallResult.Truncated.
//
// Directory coupling (adversarial review note): the per-day body reads below
// resolve files under MarkdownStore.CaptureDir. That is the SAME directory the
// index reads today only because Program.cs constructs CaptureIndex with
// MarkdownStore.CaptureDir; CaptureIndex otherwise keeps its own private
// captureDir and exposes no getter. If the index is ever built with a different
// capture directory, this must read through a new CaptureIndex.CaptureDir
// accessor instead of the store path. Documented rather than fixed here because
// RecallService must not edit CaptureIndex.
using System;
using System.Collections.Generic;
using System.IO;

namespace TypingRecorder {

    internal static class RecallService {

        // Mirrors CaptureIndex.HardMaxResults. A snapshot that retains this many
        // entries is reported back to the caller as Truncated.
        const int SnapshotCap = 100000;

        // Turn one recall request into a ranked RecallResult over the live,
        // trash-excluded capture history. Never throws on a bad day file: that
        // day simply contributes empty bodies.
        internal static RecallResult Run(CaptureIndex index, RecallRequest req) {
            if (index == null || req == null) return Empty();

            // (1) What to look for. No usable terms -> nothing to recall.
            List<string> terms = RecallEngine.Tokenize(req.Text);
            if (terms == null || terms.Count == 0) return Empty();

            // (2) Snapshot the live, trash-excluded entry set through the EXISTING
            // metadata-only query path:
            //   Text  == null  -> Query runs its fast path with no body I/O;
            //   Trash == false -> Passes() drops both soft-deleted and purged;
            //   Group == None  -> every row carries Entry + resolved State
            //                     (pin/trash resolved, fingerprint fail-safe applied).
            CaptureQuery snapshot = new CaptureQuery();
            snapshot.Text = null;
            snapshot.Trash = false;
            snapshot.Sort = SortMode.Newest;
            snapshot.Group = GroupMode.None;
            snapshot.MaxResults = SnapshotCap;

            QueryResult rows = index.Query(snapshot);
            if (rows == null || rows.Rows == null) return Empty();

            // (3) + (4) Build the candidate set. Each day's file is read and parsed
            // exactly once into an Ordinal -> Body map (identical to
            // CaptureIndex.ReadBodies, but via the shared MarkdownStore /
            // CaptureParser layer, so CaptureIndex is untouched). Every candidate
            // is hydrated with its body because RecallEngine.Rank scores against it.
            Dictionary<string, Dictionary<int, string>> bodiesByDay =
                new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);
            List<RecallCandidate> candidates = new List<RecallCandidate>(rows.Rows.Count);

            for (int i = 0; i < rows.Rows.Count; i++) {
                Row row = rows.Rows[i];
                if (row == null || row.IsHeader || row.Entry == null) continue;

                string day = row.Entry.DayKey == null ? "" : row.Entry.DayKey;
                Dictionary<int, string> bodies;
                if (!bodiesByDay.TryGetValue(day, out bodies)) {
                    bodies = ReadDayBodies(day);
                    bodiesByDay[day] = bodies;
                }

                string body;
                if (!bodies.TryGetValue(row.Entry.Ordinal, out body) || body == null) body = "";

                RecallCandidate c = new RecallCandidate();
                c.Entry = row.Entry;
                c.State = row.State;
                c.Body = body;
                candidates.Add(c);
            }

            // (5) Score + rank (RecallEngine owns all scoring), then attach a body
            // snippet to each surviving match.
            List<RecallMatch> matches =
                RecallEngine.Rank(terms, candidates, req.TopK, req.SeedHost, req.ExcludeId);
            if (matches == null) matches = new List<RecallMatch>();

            AttachSnippets(matches, candidates);

            // (6) Report the ranked matches, how many live entries were scanned,
            // and whether the snapshot itself hit the index's hard cap.
            RecallResult result = new RecallResult();
            result.Matches = matches;
            result.Scanned = candidates.Count;
            result.Truncated = rows.Truncated;
            return result;
        }

        // Compute each match's preview from the body of its own candidate. Matches
        // and candidates are linked by the stable EntryId; the match set is small
        // (<= TopK), so only the bodies actually needed are gathered rather than a
        // full-width dictionary over every scanned candidate.
        static void AttachSnippets(List<RecallMatch> matches, List<RecallCandidate> candidates) {
            if (matches.Count == 0) return;

            HashSet<string> needed = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < matches.Count; i++) {
                RecallMatch m = matches[i];
                if (m != null && m.Entry != null && !string.IsNullOrEmpty(m.Entry.EntryId))
                    needed.Add(m.Entry.EntryId);
            }

            Dictionary<string, string> bodyById = new Dictionary<string, string>(StringComparer.Ordinal);
            if (needed.Count > 0) {
                for (int i = 0; i < candidates.Count; i++) {
                    RecallCandidate c = candidates[i];
                    if (c == null || c.Entry == null || string.IsNullOrEmpty(c.Entry.EntryId)) continue;
                    string id = c.Entry.EntryId;
                    if (needed.Contains(id) && !bodyById.ContainsKey(id))
                        bodyById[id] = c.Body == null ? "" : c.Body;
                }
            }

            for (int i = 0; i < matches.Count; i++) {
                RecallMatch m = matches[i];
                if (m == null) continue;
                string body = "";
                if (m.Entry != null && !string.IsNullOrEmpty(m.Entry.EntryId))
                    bodyById.TryGetValue(m.Entry.EntryId, out body);
                if (body == null) body = "";
                m.Snippet = RecallEngine.Snippet(body, m.MatchedTerms);
            }
        }

        // Read and parse one day's capture file into an Ordinal -> Body map. A
        // missing, locked or corrupt file yields an empty map and never throws, so
        // one bad day cannot fail the whole recall (metadata still matches).
        static Dictionary<int, string> ReadDayBodies(string dayKey) {
            Dictionary<int, string> map = new Dictionary<int, string>();
            if (string.IsNullOrEmpty(dayKey)) return map;
            try {
                string path = Path.Combine(MarkdownStore.CaptureDir, dayKey + ".md");
                string text = MarkdownStore.Read(path);
                List<ParsedEntry> parsed = CaptureParser.Parse(dayKey, text);
                if (parsed != null) {
                    for (int i = 0; i < parsed.Count; i++) {
                        ParsedEntry p = parsed[i];
                        if (p != null) map[p.Ordinal] = p.Body;
                    }
                }
            } catch {
                // Deliberately swallowed: contribute no bodies for this day.
            }
            return map;
        }

        static RecallResult Empty() {
            RecallResult result = new RecallResult();
            result.Matches = new List<RecallMatch>();
            result.Scanned = 0;
            result.Truncated = false;
            return result;
        }
    }
}
