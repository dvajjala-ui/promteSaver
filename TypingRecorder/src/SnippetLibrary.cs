// In-RAM, thread-safe manager over SnippetStore: the role CaptureIndex plays for
// the capture overlay, but standalone and far simpler. It owns the saved-snippet
// list, applies defense-in-depth redaction + length caps on every write, persists
// the list, and raises a Changed event the snippet dialogs subscribe to (and
// marshal to the UI thread themselves, exactly as LibraryPanel does for
// CaptureIndex.IndexChanged).
//
// Threading model (mirrors CaptureIndex):
//   * One lock (gate) guards the shared state.
//   * The snippet list is published copy-on-write: every mutation builds a brand
//     new List<Snippet> (cloning the one element it edits) and swaps the field,
//     so a reader that captured the old reference is never torn and the elements
//     it holds are never mutated underneath it. List() snapshots the reference
//     under the lock and then copies/sorts lock-free.
//   * Saves are DEBOUNCED onto a System.Threading.Timer (SaveDebounceMs), as
//     CaptureIndex debounces its overlay save. This is deliberate: a snippet body
//     can be up to BodyMax chars and the library up to MaxSnippets entries, so a
//     full-file rewrite can reach several MB. RecordUse() fires on every Copy, so
//     a synchronous rewrite there would stutter the STA UI thread. Mutations only
//     *schedule* a save; the write runs on the timer's ThreadPool thread, never
//     on the UI thread. Dispose() cancels the timer and does one final flush.
//
// SnippetStore (sibling, P7) owns the Snippet type and the on-disk format; this
// class never touches files directly and only calls SnippetStore.Load/Save.
using System;
using System.Collections.Generic;
using System.Threading;

namespace TypingRecorder {

    internal sealed class SnippetLibrary : IDisposable {

        // ---- caps (spec) --------------------------------------------------
        const int TitleMax = 120;
        const int BodyMax = 20000;
        const int MaxSnippets = 500;
        const int SaveDebounceMs = 600;   // matches CaptureIndex.SaveDebounceMs

        // ---- shared state (guarded by gate) -------------------------------
        readonly object gate = new object();
        readonly string indexDir;
        readonly Timer saveTimer;

        List<Snippet> snippets;           // published copy-on-write; never mutated in place
        bool disposed;

        internal event EventHandler Changed;

        internal SnippetLibrary(string indexDir) {
            this.indexDir = indexDir;

            List<Snippet> loaded = null;
            try { loaded = SnippetStore.Load(indexDir); } catch { loaded = null; }
            snippets = Clean(loaded);

            saveTimer = new Timer(new TimerCallback(OnSaveTimer), null, Timeout.Infinite, Timeout.Infinite);
        }

        // Drop any null rows a malformed store might hand back, so the lock-free
        // copy/sort in List() can never dereference a null. Nulls are the only bad
        // shape possible here; this class never inserts one.
        static List<Snippet> Clean(List<Snippet> loaded) {
            List<Snippet> list = new List<Snippet>();
            if (loaded != null) {
                foreach (Snippet s in loaded)
                    if (s != null) list.Add(s);
            }
            return list;
        }

        // ---- reads --------------------------------------------------------

        // A fresh copy, newest CreatedAt first (Id as a deterministic tiebreak).
        // The caller owns the returned list and may sort/filter it freely.
        internal List<Snippet> List() {
            List<Snippet> snap;
            lock (gate) { snap = snippets; }
            List<Snippet> copy = new List<Snippet>(snap);
            copy.Sort(delegate(Snippet a, Snippet b) {
                int c = b.CreatedAt.CompareTo(a.CreatedAt);   // newer first
                if (c != 0) return c;
                return string.CompareOrdinal(a.Id, b.Id);
            });
            return copy;
        }

        // ---- mutations (copy-on-write; debounced save) --------------------

        // Redaction is defense-in-depth: bodies are already masked at capture, but
        // a user may paste brand-new text into the "save snippet" box, so mask (and
        // clamp) again here before it is persisted. Mask runs before Clamp so a
        // replacement can never leave a secret fragment past the length cut.
        internal Snippet Add(string title, string body, string sourceLabel) {
            Snippet s = new Snippet();
            s.Id = Guid.NewGuid().ToString("N");
            s.Title = Clamp(Redaction.Mask(title == null ? "" : title), TitleMax);
            s.Body = Clamp(Redaction.Mask(body == null ? "" : body), BodyMax);
            s.SourceLabel = sourceLabel == null ? "" : sourceLabel;
            s.CreatedAt = DateTime.Now;
            s.UseCount = 0;

            lock (gate) {
                if (disposed) return s;
                List<Snippet> next = new List<Snippet>(snippets.Count + 1);
                next.Add(s);                 // newest at the front
                next.AddRange(snippets);
                TrimLocked(next);            // enforce MaxSnippets by dropping the oldest
                snippets = next;
            }
            ScheduleSave();
            RaiseChanged();
            return s;
        }

        internal void Remove(string id) {
            if (string.IsNullOrEmpty(id)) return;
            bool changed = false;
            lock (gate) {
                if (disposed) return;
                int idx = IndexOfLocked(id);
                if (idx >= 0) {
                    List<Snippet> next = new List<Snippet>(snippets);
                    next.RemoveAt(idx);
                    snippets = next;
                    changed = true;
                }
            }
            if (changed) { ScheduleSave(); RaiseChanged(); }
        }

        internal void Rename(string id, string title) {
            if (string.IsNullOrEmpty(id)) return;
            string masked = Clamp(Redaction.Mask(title == null ? "" : title), TitleMax);
            bool changed = false;
            lock (gate) {
                if (disposed) return;
                int idx = IndexOfLocked(id);
                if (idx >= 0) {
                    List<Snippet> next = new List<Snippet>(snippets);
                    Snippet c = Clone(next[idx]);   // clone: don't touch the object a reader holds
                    c.Title = masked;
                    next[idx] = c;
                    snippets = next;
                    changed = true;
                }
            }
            if (changed) { ScheduleSave(); RaiseChanged(); }
        }

        internal void RecordUse(string id) {
            if (string.IsNullOrEmpty(id)) return;
            bool changed = false;
            lock (gate) {
                if (disposed) return;
                int idx = IndexOfLocked(id);
                if (idx >= 0) {
                    List<Snippet> next = new List<Snippet>(snippets);
                    Snippet c = Clone(next[idx]);
                    c.UseCount = c.UseCount + 1;
                    next[idx] = c;
                    snippets = next;
                    changed = true;
                }
            }
            if (changed) { ScheduleSave(); RaiseChanged(); }
        }

        // Caller holds gate. Linear scan over <=500 rows.
        int IndexOfLocked(string id) {
            for (int i = 0; i < snippets.Count; i++) {
                Snippet s = snippets[i];
                if (s != null && string.Equals(s.Id, id, StringComparison.Ordinal)) return i;
            }
            return -1;
        }

        // Caller holds gate. Drops the oldest (min CreatedAt) until within the cap;
        // find-min rather than "remove last" so the invariant holds even if the
        // store loaded more than MaxSnippets rows in an arbitrary order.
        static void TrimLocked(List<Snippet> list) {
            while (list.Count > MaxSnippets) {
                int oldest = 0;
                for (int i = 1; i < list.Count; i++)
                    if (list[i].CreatedAt < list[oldest].CreatedAt) oldest = i;
                list.RemoveAt(oldest);
            }
        }

        // ---- persistence (debounced; runs off the UI thread) -------------

        void ScheduleSave() {
            try { saveTimer.Change(SaveDebounceMs, Timeout.Infinite); } catch { }
        }

        void OnSaveTimer(object state) {
            SaveNow();
        }

        // Snapshots the published (immutable) list under the lock, then writes it
        // outside the lock. Safe against a concurrent mutation: mutations build a
        // new list and never alter the snapshot we hand to SnippetStore.Save.
        void SaveNow() {
            List<Snippet> snap;
            lock (gate) { snap = snippets; }
            if (snap == null) return;
            try { SnippetStore.Save(indexDir, snap); } catch { }
        }

        // ---- helpers ------------------------------------------------------

        static string Clamp(string s, int max) {
            if (s == null) return "";
            if (s.Length > max) return s.Substring(0, max);
            return s;
        }

        static Snippet Clone(Snippet s) {
            Snippet c = new Snippet();
            if (s != null) {
                c.Id = s.Id;
                c.Title = s.Title;
                c.Body = s.Body;
                c.CreatedAt = s.CreatedAt;
                c.UseCount = s.UseCount;
                c.SourceLabel = s.SourceLabel;
            }
            return c;
        }

        void RaiseChanged() {
            EventHandler h = Changed;
            if (h != null) {
                try { h(this, EventArgs.Empty); } catch { }
            }
        }

        public void Dispose() {
            lock (gate) {
                if (disposed) return;
                disposed = true;
            }
            try { saveTimer.Dispose(); } catch { }
            SaveNow();   // final synchronous flush of any pending (debounced) change
        }
    }
}
