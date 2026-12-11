# RESUME HERE — session + task handoff

> **Purpose.** This is the one file to open first when you re-clone this repo or
> start a fresh Claude Code task. It records where the work stands, what is still
> pending, and proves nothing was lost. Written 2026-12-11.
>
> It does **not** replace the detailed docs — it points at them. Authoritative
> state lives in [`AGENTS.md`](AGENTS.md), [`TypingRecorder/README.md`](TypingRecorder/README.md),
> [`TypingRecorder/ROADMAP.md`](TypingRecorder/ROADMAP.md) and [`docs/HANDOFF.md`](docs/HANDOFF.md).

---

## 1. Is everything safe? — YES

Checked 2026-12-11 before the local project was deleted:

- **`main` is fully pushed** to `origin/main` (`https://github.com/dvajjala-ui/promteSaver.git`).
  Working tree was **clean** — no uncommitted changes, no stashes.
- **Every local branch is already merged into `main`** (0 commits unique to it),
  so nothing local was lost on deletion:
  `codex/contextual-recall`, `codex/docs-core-objective`, `codex/core-recorder-v1`,
  `codex/release-pilot`, `recorder/prior-art-vk-packet`.
- All work is recoverable with a plain re-clone:
  ```powershell
  git clone https://github.com/dvajjala-ui/promteSaver.git
  ```

**Branches on GitHub (safe, survive any local deletion):** `main`,
`codex/capture-reliability`, `codex/core-recorder-v1`, `codex/release-pilot`,
`codex/m0-foundation`.

> Note: `origin/codex/m0-foundation` holds 4 very old planning commits on an
> **unrelated history** (no shared ancestor with `main`). It is the pre-restart
> planning repo, kept for reference only — **not** part of current `main` and not
> meant to be merged in. Ignore unless you specifically want that old history.

**Bottom line:** `main` is the single source of truth and it is fully on GitHub.
Deleting the local folder and the chat loses no code.

---

## 2. What this project is (one paragraph)

A **sellable Windows app that records the text you type**, tagged with the app and
website it came from, auto-saves it to local Markdown, and lets you find/reuse it
(optional, off-by-default local AI cleanup; Grammarly-style recall of past
prompts). Active development is the **single native `.exe`** at
[`TypingRecorder/`](TypingRecorder/) (C# WinForms, no Node/localhost service).
The large `docs/` v0.9 tree describes the **earlier Node-service architecture that
TypingRecorder is a clean restart of** — treat it as a reference to port from, not
the current runtime. Full product rules and privacy gates are in
[`AGENTS.md`](AGENTS.md).

---

## 3. Where the real code is

| Path | What |
| --- | --- |
| [`TypingRecorder/src/`](TypingRecorder/src/) | The whole live app (C# WinForms, one exe). |
| `TypingRecorder/build.cmd` / `build.ps1` | Build to a single `TypingRecorder.exe` (~260 KB, in-box compiler, no SDK needed). |
| `TypingRecorder/tests/run-tests.ps1` | Logic + form self-tests. |
| [`TypingRecorder/ROADMAP.md`](TypingRecorder/ROADMAP.md) | Living phase plan (attach → build → verify). |
| [`docs/designs/PRIOR_ART_REVIEW_2026-12.md`](docs/designs/PRIOR_ART_REVIEW_2026-12.md) | Review of 13 keystroke/selection repos + a "suggested next steps" list. |

Key capture files: `GlobalKeyboardCapture.cs` (low-level `WH_KEYBOARD_LL` hook,
`ToUnicodeEx`, now decodes `VK_PACKET` injected Unicode), `FocusedFieldReader.cs` /
`FieldWorkerHost.cs` (out-of-process UIA field reader for non-keystroke text),
`ClipboardWatch.cs`, `CaptureReconciler.cs`, `Redaction.cs`, `MarkdownStore.cs`,
`Trace.cs` (the `--trace` diagnostic chain).

---

## 4. Current task state (where we stopped)

**Roadmap position:** Phase 0 (base) done. **Phase 1 "trust the core" in progress.**
1.3 keystroke robustness and 1.5 secret redaction are done; 1.1 diagnostics view is
built. Phases 2–8 scaffolding exists and is wired per `docs/HANDOFF.md`, but the
core is **not yet validated by real typing**.

**The real blocker / why recent work exists:** automation in this environment
**cannot deliver synthetic keystrokes to a low-level hook** (confirmed: neither
`SendInput` nor `SendKeys` reaches `WH_KEYBOARD_LL`). So live keystroke → Markdown
capture can only be proven by the **owner physically typing**. The last several
commits are all tooling to make that owner test productive:

- `--no-field` — run the keystroke path in isolation (no field worker), to prove
  the hook alone.
- `--trace` — content-free chain trace that pinpoints *where* capture breaks.
- VK_PACKET capture + injected-key flagging (emoji / voice-typing panels).
- A **KEYSTROKE PATH** block in the Diagnostics tab: keys seen by the hook vs
  typed/field entries saved, pause state, stale-pause auto-clear — so if you type
  and nothing saves, the tab shows exactly which stage dropped it.

**→ Next action (for the owner, not more blind coding):** build the exe, press
**Record**, and physically type across the real target apps (browsers, Microsoft
Teams, Claude Code, Codex, VS Code). Watch the **Diagnostics tab** (or run with
`--trace` / `--no-field`) to see whether the hook receives keys and whether they
reach Markdown. Report what the KEYSTROKE PATH counters show. That evidence drives
the next fix.

**Not-yet-started engineering ideas** (from the prior-art review, if real typing
shows the hook is dropping/hitching): move the hook to a dedicated message-loop
thread with a bounded queue; port selection-hook's UIA/MSAA selection read into
`--field-worker` behind the protected-field gate; extend the IME virtual-key set.

---

## 5. How to resume

```powershell
# from the repo root, on Windows 10/11
cd TypingRecorder
powershell -ExecutionPolicy Bypass -File build.ps1     # -> TypingRecorder.exe
powershell -ExecutionPolicy Bypass -File tests\run-tests.ps1   # logic + form self-tests
```

Then run `TypingRecorder.exe` (optionally `TypingRecorder.exe --trace` or
`--no-field`), consent, press **Record**, type, and read the **Diagnostics** tab.

---

## 6. How the owner wants this driven

Recorded preference (verbatim, 5 Nov 2026): *"move to next phase, need to complete
all of them so don't ask for approval. Once all phases are completed and wired I
want you to test and iterate."* → Wire phases back-to-back, build-gate after each,
**commit + push to `main` each increment**. Don't stop to ask whether to continue;
only surface a decision when something genuinely blocks — a real product choice, or
work only the owner's physical typing can validate (which is exactly where we are
now). Honest **tested-here vs needs-physical-use** labelling in every handoff.
