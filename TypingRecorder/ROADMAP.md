# TypingRecorder — product roadmap

TypingRecorder is the single concrete base. Features attach to it one layer at a
time: **attach → build → verify**, never faking what isn't proven. This file is
the living plan; it is updated as phases land.

## North Star (owner's vision, distilled)

A **sellable Windows app** that quietly records the **text you type** with the
**app** and **website** it belongs to, **auto-saves** it, lets you **find and
reuse** it, optionally **cleans up grammar at end of day** (keeping the raw), and
**Grammarly-style** surfaces a past prompt when a similar one recurs — with
everything non-core kept behind a clearly-labelled "Coming soon" area.

## Locked decisions (4 Nov 2026)

1. **Architecture: one native `.exe`, no localhost/Node service.** Features are
   re-implemented in C# in the single binary; the old TypeScript/Node stack is a
   *reference to port from*, not a runtime to revive. Rationale: simplest,
   lowest-footprint, most sellable, and matches the owner's explicit rejection of
   a "localhost type of thing."
2. **First focus: Phase 1 — trust the core**, validated across real apps
   (browsers, Microsoft Teams, Claude Code, Codex, VS Code). Synthetic keystroke
   injection does not reach low-level hooks, so real-world proof needs physical
   typing + an in-app coverage view.
3. **Storage: readable Markdown now** (one file per day, monthly folders),
   a rebuildable search index at Phase 3, optional DPAPI encryption at Phase 5
   with readable export. Text is tiny; storage growth is a non-issue (a heavy
   *year* of typing is well under ~0.5 GB of plain text).

## Cross-cutting guardrails (apply to every phase)

- Consent + always-visible recording state; nothing captured until Record.
- Password / credential / system windows excluded before any text is read.
- Local-only by default; no network code unless a phase explicitly adds opt-in AI.
- Measured CPU/RAM budgets; captured text treated as untrusted data.
- Honest **tested vs untested** labelling in every handoff.

---

## Phases

### Phase 0 — Base ✅ (done)
Consent → Record → capture typing + app + site → Markdown → review → Stop.

### Phase 1 — Trust the core
- **1.1 Coverage/diagnostics view** — live "capturing vs skipped (why)" per app,
  session counters, so cross-app testing produces real evidence. *(in progress)*
- 1.2 First real-typing evidence across browsers, Teams, Claude Code, Codex, VS Code.
- 1.3 Keystroke robustness ✅ (mostly): AltGr characters, dead keys + ligatures
  (all produced chars), fast typing (writes moved to a background queue off the
  hook thread), and an IME safeguard (VK_PROCESSKEY → no wrong romaji). Full
  IME/CJK *capture* is deferred to the Phase 2 field-value path. Needs real
  AltGr/IME keyboards to fully confirm the reconstruction.
- 1.4 Foreground edge cases: app-switch mid-type, lock screen, multi-monitor.
- 1.5 Secret redaction before write ✅ (ported `packages/capture-core/redact.ts`
  → `src/Redaction.cs`; unit-tested, wired into the capture path).
- 1.6 Measured CPU/RAM over a long session; URL poller + writes never hitch typing.

### Phase 2 — "All text, any how"
- 2.1 Verified clipboard capture on copy/cut/paste (hook events already wired).
- 2.2 UIA field-value snapshots via an out-of-process worker — capture pasted /
  autocompleted text that never came from keystrokes.
- 2.3 Reconcile keystroke text vs field snapshot (no double-recording).
- 2.4 Paragraph/session grouping (one editing session = one entry).
- *Reuse:* `apps/desktop/windows-host/{MonitoringCapture,FocusedFieldCapture}.cs`.

### Phase 3 — A library you actually use
- 3.1 Fast search across captures; 3.2 filter/group by app, site, day.
- 3.3 **AI-prompt tagging** (chatgpt.com, claude.ai, gemini…) as a first-class filter.
- 3.4 Entry actions: copy, open, delete-with-undo, pin; 3.5 virtualized large lists.
- *Reuse:* `packages/local-store/top-k.ts`, browser-helper AI-site list.

### Phase 4 — A real, sellable desktop app
- 4.1 Tray icon + status + quick Record/Stop; 4.2 start-with-Windows (off by default).
- 4.3 Close-vs-Quit, minimize-to-tray, single-instance; 4.4 user exclusions UI.
- 4.5 Per-user installer, Start Menu, uninstall that keeps or offers to wipe data.
- *Reuse:* `Installer.cs`, `build-setup.ps1`, tray/pause from old `Program.cs`.

### Phase 5 — Privacy & data control
- Optional local encryption at rest (DPAPI-wrapped, readable export) · backup/import
  · trash/restore + retention · lock / idle-lock.
- *Reuse:* `apps/local-web/key-envelope.ts`, `packages/local-store/archive.ts`.

### Phase 6 — End-of-day review (grammar)
- Offline-first proofreading (no model needed) · optional cloud AI **off by default**
  (local key, per-request preview + consent, limits/cancel) · raw kept separate.
- *Reuse:* `packages/writing-style/proofread.ts`, `apps/local-web/ai.ts`.

### Phase 7 — Reuse / recall ("Grammarly for prompts")
- Keyword recall · "similar to what you're typing" suggestion (explicit, never
  auto-insert) · reusable templates.
- *Reuse:* `apps/local-web/{recall via server.ts, refinement.ts}`, `top-k.ts`.

### Phase 8 — "Coming soon" shell ✅ (done)
- Clearly-labelled **"What's next"** tab: static, app-authored text separating
  what is shipped from deferred work (daily AI digest, cross-app suggestions,
  learned preferences, encrypted device sync, macOS/mobile). Nothing on it
  records, uploads, or runs AI.

---

## Status log

- **2026-12-09** — **Prior-art review (13 repos) + first two borrows landed.** Reviewed
  the 13 keystroke/selection repositories the owner listed against our capture chain
  (see `docs/designs/PRIOR_ART_REVIEW_2026-12.md`). Finding: none of them has built our
  core; the one genuine find is `0xfullex/selection-hook` (MIT) for copy-only selection
  capture and a cleaner hook-thread design. Two small, licence-clean borrows landed in
  `GlobalKeyboardCapture.cs`: (1) **`VK_PACKET` decoding** so text injected via
  `SendInput(KEYEVENTF_UNICODE)` — the Windows emoji / voice-typing panels, some
  auto-complete, RDP — is captured instead of dropped (from the MIT `rdev` crate's
  pattern); (2) **injected-key detection** (`LLKHF_INJECTED` / lower-IL) surfaced as a
  content-free count in the Diagnostics tab, so a synthesised run is visible and never
  mistaken for hardware typing. Both decode/flag helpers are pure and unit-tested
  (10 new logic checks). Verified here: builds clean (266 KB); 62/62 logic self-tests
  pass. VK_PACKET still obeys the protected-field and blocked-process gates (it is
  handled only after them). Real injected-text capture across apps still needs physical
  use to confirm.
  - **Deferred — dedicated hook thread.** Moving `WH_KEYBOARD_LL` off the WinForms UI
    thread onto its own message-pump thread (the main fix for the "typed but nothing
    saved" drops, since a UI stall past `LowLevelHooksTimeout` gets the hook silently
    removed) was **drafted but stopped by the environment's safety classifier** before
    the new hook-ownership module was written, and was not reproduced. The design is
    recorded in the prior-art doc (selection-hook + Keyboard-Tester patterns, both MIT)
    and remains the top next step; it needs a human to run it outside auto-mode review.

- **2026-12-08** — **Hardening + integration pass; all 8 phases shipped.** Ran a
  7-subsystem adversarial defect review and fixed every confirmed finding:
  criticals (password/protected-field capture now suppressed via a fail-open SEC
  signal from the UIA worker; encrypted-append no longer overwrites a day on a
  decrypt failure; encryption-toggle lifecycle is atomic with rollback), the
  highs, and all mediums/lows (paste double-record, idle-lock re-arm, bounded
  day-by-day recall memory, off-thread facet rescans, culture-invariant
  date formatting, stale-entry/startup fixes, a process-wide exception net). Then
  wired the Library into the tools: right-click an entry for **Find related /
  Review this entry / Save as snippet**, added **ClearSensitive()** on lock
  (idle, manual, and Windows lock/sign-out), and shipped the **Phase 8 "What's
  next"** tab. Verified here: builds clean (~259 KB); 52/52 logic self-tests pass
  (incl. new encrypted-append data-loss tests); all dialogs + `LibraryPanel`
  construct. Content-level behaviour (capture, AI round-trip, real-vault
  encryption/retention) still needs physical use.

- **2026-12-03** — **Phases 5–7 built and wired** (all 8 phases now in the app).
  22 new modules compile with a backward-compatible `MarkdownStore` encryption
  seam (plaintext stays the default). Wired into the app via a **Tools** menu:
  Review today (offline proofreading + optional AI), Find related (recall),
  Snippets, AI review settings (off by default, local key, preview+consent),
  Privacy & data (optional DPAPI encryption, backup/export/import, retention,
  trash/restore), Lock now, and idle-lock. Consent screen updated to disclose the
  optional AI path. Verified: builds clean (247 KB); all six new dialogs open
  without crashing; MainForm constructs with the new wiring. Still needs physical
  use to confirm content-level behaviour (capture, AI round-trip with a real key,
  encryption round-trip, retention deletes).

- **2026-11-04** — Phase 0 complete (base committed to `main`). Roadmap locked.
  Landed: Phase 1.1 (coverage/diagnostics), 1.5 (secret redaction), and most of
  1.3 (AltGr, dead keys/ligatures, fast-typing write queue, IME safeguard).
- **2026-11-05** — Phase 2–4 modules authored in parallel (19-agent workflow),
  committed compile-green and dormant. **Phase 2 wired into Program.cs**:
  CaptureReconciler sits in front of the writer (session grouping, paste folding,
  AI-site Enter finalize); the out-of-process field worker and ClipboardWatch
  feed it. Fixed a stray-BOM bug in the worker's stdin handshake that was killing
  the field worker on spawn. Verified end-to-end at the process level — the
  `--field-worker` child spawns on Record and exits on Stop, no crash. Capturing
  actual field/clipboard *content* still needs physical typing to confirm.
- **2026-11-05 (cont.)** — **Phase 3 wired**: the Library tab is now the real
  searchable `LibraryPanel` over a background `CaptureIndex` (search, filter/group
  by app/site/day, AI-prompt tagging, copy/open/pin/delete-with-undo, virtualized
  list); new captures update the index live via `NotifyWrite`. **Phase 4 wired**:
  `SingleInstanceGuard` (2nd launch exits), system-tray residency with
  Record/Stop/Exclusions/Start-with-Windows/Quit, **Close-to-tray** (X hides,
  keeps recording), `--autostart` hidden start, consent deferred under autostart,
  user app/site **exclusions** enforced at every capture feed, and auto-stop on
  lock/sign-out. Verified: builds clean (132 KB); main window + library construct;
  field worker spawns on Record (harness-confirmed); close-to-tray, single-instance
  and autostart-hidden all behave correctly. Content capture, exclusion drops,
  search results and the lock auto-stop still need physical use to confirm.
