# TypingRecorder

A visible, consent-first Windows text recorder in a **single `.exe`**.

You press **Record**. From then until you press **Stop**, it reconstructs the
text you type across your applications and writes it to **Markdown files** on
your own PC (optionally encrypted at rest). For every block of text it also
saves:

- the **application** you typed in (e.g. `chrome.exe`, `Code.exe`),
- the **window title**, and
- the **active website** (host + path) when that application is a browser.

Copy / cut / paste text is recorded too, and text that arrives without
keystrokes (paste, autocomplete) is picked up by an out-of-process field reader.
You review, search and reuse everything in the app's **Library** tab, which
reads your captures directly.

Nothing is uploaded. The only network path is an **optional, off-by-default**
AI review you configure locally and approve per request.

## Build (one exe)

Requires Windows 10/11 (the .NET Framework it uses is built into Windows — no
SDK or install needed).

```bat
build.cmd
```

or

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This produces `TypingRecorder.exe` (~260 KB) next to the script. Copy that one
file anywhere and run it.

## Test

```powershell
powershell -ExecutionPolicy Bypass -File tests\run-tests.ps1
```

This compiles the whole of `src\` together with each test harness (same in-box
compiler and references as `build.ps1`) and runs them:

- **LogicTest** — headless logic self-tests: AES+HMAC crypto (round-trip, tamper,
  wrong key), the Markdown storage seam (plaintext + encrypted) and
  encrypted-append data-loss protection, recall ranking, offline proofreading,
  secret redaction, backup import (masking + idempotency), the
  `Append` → `Parse` round-trip on adversarial bodies, and process-name
  resolution.
- **FormTest** — constructs every dialog and the Library panel offscreen (needs
  an interactive desktop; pass `-NoForms` to skip on a headless box).

The tests write only throwaway dated day files under `Documents\TypingRecorder`
and delete them again. `build.ps1` only compiles `src\*.cs`, so the test files
are never part of the shipped exe.

## Use

1. Run `TypingRecorder.exe`.
2. Read the monitoring agreement and click **Agree and continue**.
3. Click **Record**. The dot turns red and the header shows the app/site you are
   currently typing in.
4. Type in any app. Captured blocks stream into the **Live** tab and are saved.
5. Open the **Library** tab to search your captures; right-click an entry for
   **Copy**, **Open day file**, **Find related…**, **Review this entry…**, and
   **Save as snippet**.
6. Click **Stop** to end recording. **Open data folder** shows the files.

The window closes to the system tray and keeps running; use the tray menu (or
**Tools → Lock now**) to stop and hide. Captures are saved under:

```
Documents\TypingRecorder\captures\YYYY-MM-DD.md        (plaintext, default)
Documents\TypingRecorder\captures\YYYY-MM-DD.md.enc    (if encryption is on)
```

## Tabs

| Tab | What it shows |
| --- | --- |
| **Live** | Captured blocks as they stream in during a recording session. |
| **Library** | Searchable history (filter/group by app, site, day; pin, delete-with-undo, restore, purge) with per-entry tool shortcuts. |
| **What's next** | An honest, static list of what is shipped vs. planned. Nothing here records, uploads, or runs AI. |
| **Diagnostics** | Live "capturing vs skipped (why)" per app, session counters, and a **KEYSTROKE PATH** block: pause state (active / paused), **keys seen by the hook**, **typed entries saved**, **field entries saved**, keys held back while paused, stale pauses auto-cleared, and field-worker status. If you ever type and nothing is saved, this tells you whether the hook is even receiving keys — so the failure is visible, never silent. |

## Tools (right-click an entry, or the **Tools** button)

- **Review** — read back a day (or one entry); optional AI grammar review that is
  **off by default**, uses a key you set locally, and shows a preview with fresh
  consent per request.
- **Find related** — keyword recall across your history; seed it from a specific
  entry to find similar past prompts (never auto-inserted anywhere).
- **Snippets** — save and reuse useful text; redaction and length limits are
  applied when a snippet is saved.
- **Privacy & data** — optional local (DPAPI-wrapped) encryption with a readable
  export, backup / import, retention, trash / restore.
- **Lock now** — stop recording, wipe shown text, hide to tray.

## What it deliberately does *not* do

- It never starts recording on its own — only after you press Record.
- **Password and Windows credential windows are skipped** before any text is
  read. The keystroke hook pauses while the field reader reports a protected /
  password field focused; that report is a short **lease** (re-confirmed every
  ~750 ms, expiring after 2.5 s if not renewed), so a missed focus event can
  never leave capture silently stuck off in every other app — while a password
  field that is still focused keeps renewing it.
- URL **query strings and fragments are dropped** — only scheme/host/path are
  stored — so tokens some sites put in the URL aren't written to disk.
- No background collector, no telemetry, no clipboard polling, no automatic AI
  inference. The AI path runs only when you ask for it, one request at a time.

## How it works (files in `src/`)

| File | Role |
| --- | --- |
| `GlobalKeyboardCapture.cs` | Low-level keyboard hook (`WH_KEYBOARD_LL`); reconstructs typed text per app with `ToUnicodeEx` (layout-correct). Decodes injected Unicode (`VK_PACKET`, e.g. the emoji / voice-typing panel) and counts OS-flagged injected events for the Diagnostics tab. Pauses on protected fields. |
| `ActiveContext.cs` | Background poller for the active app, window title, and — for browsers — the address-bar URL via UI Automation. |
| `FocusedFieldReader.cs` / `FieldWorkerHost.cs` / `FieldSnapshotClient.cs` | Out-of-process UI Automation field reader (same exe, `--field-worker`) that captures non-keystroke text and signals protected fields. |
| `ClipboardWatch.cs` | Copy / cut / paste capture. |
| `CaptureReconciler.cs` | Groups a typing/paste burst into one session entry; folds pastes so nothing is double-recorded. |
| `Redaction.cs` | Masks obvious secrets before anything is written. |
| `MarkdownStore.cs` / `CaptureProtection.cs` | Daily Markdown writer with a dynamic backtick fence; optional AES-256-CBC + HMAC encryption with a DPAPI-wrapped key (plaintext is the default). Every entry is **force-flushed to physical disk** (`Flush(true)`), so a power loss / hard reset can neither lose it nor leave the day file zero-filled; a corrupt (NUL / headerless) day file is quarantined to `*.md.corrupt-*` and restarted, never silently shown as empty. |
| `CaptureIndex.cs` / `LibraryPanel.cs` | Rebuildable search index and the Library UI. |
| `RecallEngine.cs` / `RecallService.cs` / `ReviewForm.cs` / `SnippetLibrary.cs` | Recall, review, and snippet tools. |
| `AiClient.cs` / `AiSettingsForm.cs` | Optional cloud AI review (off by default, local key, per-request preview + consent). |
| `StartupManager.cs` / `TrayIcon.cs` / `SingleInstanceGuard.cs` | Tray residency, optional start-with-Windows, single-instance guard. |
| `Program.cs` | WinForms UI: consent, Record/Stop, tabs, tools, lock. |

## Status (evidence discipline)

Every claim here is labelled by how it was verified. "Tested here" means on this
machine with the automated harness; "needs physical use" means it could not be
exercised by automation.

**Tested here**

- Builds to a single `TypingRecorder.exe` (~260 KB) with the in-box compiler.
- 52 logic self-tests pass: Markdown seam (plaintext + encrypted), encryption
  round-trip / tamper-detection / wrong-key, encrypted-append data-loss
  protection, recall ranking, proofreading, JSON, retention preview/commit.
- All dialogs and the `LibraryPanel` construct without error (form smoke test),
  including the per-entry tool wiring and `ClearSensitive()` on lock.
- Full UI flow works: consent → **Agree and continue** → main window → **Record**
  toggles to **Stop**; the global keyboard hook installs cleanly and the
  `--field-worker` child process spawns on Record and exits on Stop.

**Needs physical use (automation can't reach it here)**

- Live keystroke → Markdown capture, and the field/clipboard content path. This
  environment does not deliver *synthetic* keyboard input to low-level hooks
  (confirmed: neither `SendInput` nor `SendKeys` reached a raw hook), so only
  physical typing exercises capture.
- Per-browser URL reads across browser families.
- Typing in Teams (WebView2) and in File Explorer's search box after the
  protected-field lease fix — both rely on the keystroke path, which synthetic
  input cannot exercise here.
- AI review with a real provider key (round-trip, limits, cancel-on-lock).
- Encryption round-trip and retention deletes against a real on-disk vault over
  time (the logic is self-tested on synthetic fixtures).
- The per-user installer, start-with-Windows, and tray behaviour on a clean
  machine.

To confirm capture yourself in ~20 seconds: run the exe, Agree, press **Record**,
physically type a sentence in Notepad/VS Code/a browser and press Enter, then
open the **Library** tab (or **Open data folder**) — your text should appear in
today's file, tagged with the app and site.
