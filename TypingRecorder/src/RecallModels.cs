// Request/result contracts for the recall engine (Phase 7 "find related captures").
//
// These are plain data carriers with no behaviour, mirroring the CaptureQuery.cs
// convention of keeping the request/result shapes out of the engine:
//
//   RecallRequest   - one "what is related to this?" query. Either a typed phrase
//                     or a seed entry's body (capped by the service) plus the seed
//                     identity, so recall can exclude the seed itself and optionally
//                     boost same-site hits.
//   RecallCandidate - one scannable entry fed to the ranker: its metadata, its
//                     resolved overlay state and its (possibly empty) body text.
//   RecallMatch     - one ranked hit with its score, the query terms it matched and
//                     a keyword-in-context snippet.
//   RecallResult    - a ranked page of matches plus how many entries were scanned
//                     and whether the scan hit its cap.
//
// Entry/State fields point at the shared evidence+overlay carriers defined in
// CaptureEntry.cs; nothing here parses, ranks, reads files or allocates work.
// RecallEngine.Rank consumes RecallCandidate and produces RecallMatch;
// RecallService.Run builds the RecallResult.
using System.Collections.Generic;

namespace TypingRecorder {

    /// <summary>
    /// A single recall query. <see cref="Text"/> is the query itself - a typed
    /// phrase, or a seed entry's body capped to 6000 chars by the service.
    /// <see cref="ExcludeId"/> is the seed entry's EntryId so a seed-driven recall
    /// never returns the seed itself; <see cref="SeedHost"/> enables an optional
    /// same-site boost; <see cref="TopK"/> of 0 lets the engine resolve its default
    /// (5).
    /// </summary>
    sealed class RecallRequest {
        public string Text;        // the query: a typed phrase, or a seed body (capped by the service)
        public string ExcludeId;   // seed entry's EntryId to exclude, or null for a free-text query
        public string SeedHost;    // seed entry's Host for an optional same-site boost, or null
        public int TopK;           // how many matches to return; 0 means "engine default"
    }

    /// <summary>
    /// One scannable entry offered to the ranker: the shared metadata and overlay
    /// state carriers plus the resolved body. <see cref="Body"/> may be empty when
    /// the entry has no readable text.
    /// </summary>
    sealed class RecallCandidate {
        public EntryMeta Entry;    // shared metadata carrier (CaptureEntry.cs)
        public EntryState State;   // pinned/deleted/open-count overlay (CaptureEntry.cs)
        public string Body;        // resolved body text, possibly empty
    }

    /// <summary>
    /// One ranked hit: the entry and its overlay state, the relevance
    /// <see cref="Score"/>, the query terms that matched and a keyword-in-context
    /// <see cref="Snippet"/> for display.
    /// </summary>
    sealed class RecallMatch {
        public EntryMeta Entry;              // shared metadata carrier (CaptureEntry.cs)
        public EntryState State;             // pinned/deleted/open-count overlay (CaptureEntry.cs)
        public double Score;                 // relevance score; higher is a better match
        public List<string> MatchedTerms;    // query terms found in the body
        public string Snippet;               // keyword-in-context excerpt of the body
    }

    /// <summary>
    /// A ranked page of recall matches plus the scan accounting:
    /// <see cref="Scanned"/> is how many candidate entries were examined and
    /// <see cref="Truncated"/> is true when the candidate set was bounded before
    /// ranking.
    /// </summary>
    sealed class RecallResult {
        public List<RecallMatch> Matches;   // ranked hits, best first
        public int Scanned;                 // number of candidate entries examined
        public bool Truncated;              // true when the candidate set was capped
    }
}
