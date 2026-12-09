# Review: selection-hook, aw-watcher-input, atbswp (prior art for TypingRecorder)

Read-only review of three shallow-cloned repositories; nothing was run, built or modified. All findings were verified in the cloned source. Where something could not be found, that is stated rather than guessed.

Path abbreviations (all expand to absolute paths):

- `R` = `C:\Users\DWARKE~1.VAJ\AppData\Local\Temp\claude\s\881845431979\scratchpad\repos`
- `W` = `R\selection-hook\src\windows`
- `TR` = `F:\dwarkesh\promteSaver\promteSaver\TypingRecorder\src`

---

## 1. selection-hook (`R\selection-hook`)

### 1.1 What it is

A Node-API C++ addon (v2.1.2, `package.json`) that emits a cross-application `text-selection` event (selected text, owning exe name, screen rectangles) plus global mouse/keyboard events on Windows, macOS and Linux. Windows pipeline: UI Automation -> MSAA/IAccessible -> simulated-copy clipboard fallback. HEAD commit 2026-10-20, CI workflow and unit/integration test suite present, used in production by Cherry Studio. Actively maintained.

### 1.2 Mechanism (Windows)

**Threads** (`W\selection_hook.cc:15-24`): JS thread, a dedicated hook thread, and an MTA worker thread.

- Hook thread `MouseKeyboardHookThreadProc` (`W\selection_hook.cc:1559-1635`): `std::thread`; `PeekMessageW` forces the thread's message queue to exist (1565); `SetWindowsHookEx(WH_MOUSE_LL)` and `SetWindowsHookEx(WH_KEYBOARD_LL)` (1566-1567); signals a ready event that `Start()` waits on (1587, 602); loops on `MsgWaitForMultipleObjectsEx(stopEvent, INFINITE, QS_ALLINPUT, MWMO_INPUTAVAILABLE)` with a flag toggle to avoid spinning on sent/internal messages (1590-1618); unhooks on the same thread (1622-1632).
- Hook callbacks (`W\selection_hook.cc:1640-1788`) never call UIA/MSAA/clipboard. Mouse: update an atomic button mask before any filtering (1650-1680); on left down/up only: `GetCursorInfo`, `WindowFromPoint` (fallback `GetForegroundWindow`), `GetWindowRect`, `GetClipboardSequenceNumber` (1693-1715); modifier snapshot via `GetAsyncKeyState` (1736-1742); event time taken from `MSLLHOOKSTRUCT.time`, not drain time (1724-1727); heap context -> TSFN `NonBlockingCall` with bounded queues (512 mouse / 128 keyboard; dropped if full: 69-70, 1749-1753). Keyboard: records vk/scan/flags into a heap context -> TSFN (1772-1784).
- No `LowLevelHooksTimeout` handling and no hook re-registration anywhere (grep over `src/windows` and docs: zero hits).
- Emitted keyboard events do NOT filter injected input (1763-1788). Injected filtering exists only in the clipboard-evidence path: `LLKHF_INJECTED` and a process-local `dwExtraInfo` tag applied to its own `SendInput` (`W\core\clipboard_activity.h:14-18, 106-113`; tag set in `W\core\engine.cc:1162`).

**vk -> char** (`W\lib\keyboard.cc:196-263`): static US-layout table (`vkCodeMaps`, `oemKeyMaps`, `SHIFTED_NUMBERS`); Shift from `GetAsyncKeyState`, CapsLock from `GetKeyState`, cached 15 ms (165-188), evaluated on the JS thread. No `ToUnicodeEx`, no layout awareness, no dead keys, no AltGr, no IME. Strictly inferior to `TR\GlobalKeyboardCapture.cs`.

**How it decides a selection happened** (mouse only; `ProcessMouseEvent`, `W\selection_hook.cc:916-1149`, runs on the JS thread from the TSFN):

- On `WM_LBUTTONUP`: drag if distance >= 8 px, elapsed <= 8 s, same HWND as mouse-down, window not moved more than 2 px (constants 73-76; logic 992-1007; `HasWindowMoved` `W\lib\utils.cc:46-53`); double-click if previous click valid, <= 3 px, within `GetDoubleClickTime` (1009-1031); Shift+click with no Ctrl/Alt (1033-1044). Uses event-time timestamps and modifier masks, not current state (977-981, 1036-1038).
- Then `GetForegroundWindow()` -> `EnqueueAutomaticSelection` (1132-1135, 1282-1316). One automatic retrieval at a time (`autoRetrievalInFlight` gate). While any retrieval is in flight, new hook events are suppressed (1682, 1772; documented at `R\selection-hook\docs\WINDOWS.md:41`).
- No keyboard-driven trigger (Shift+Arrow, Ctrl+A). Instead the host calls synchronous `getCurrentSelection()` (649-688), which targets the window under the mouse (`GetWindowUnderMouse`, `W\lib\utils.cc:26-41`) on the caller's STA UIA client. The demo calls it on Control key-up in passive mode (`R\selection-hook\examples\node-demo.js:253-270`).

**MTA worker** (`W\core\worker.cc`): own thread, `CoInitializeEx(COINIT_MULTITHREADED)` + `CUIAutomation` created and released on that thread (280-289, 417-426); value-only request/result structs (`W\core\types.h:220-247`); single pending slot, no backlog (180-195); ready timeout 5 s, stop timeout 2 s, then "controlled abandonment" (detach + pin the module, max 4 abandoned workers) because UIA provider calls cannot be hard-cancelled (27-35, 197-272, 443-454); logs any retrieval > 2000 ms (396-398). Motivation: issue #17 (a provider call blocked the Electron main thread while a file dialog was open).

**Retrieval chain** `SelectionEngine::GetSelectedText` (`W\core\engine.cc:111-208`); order is declared fixed (`W\core\engine.h:72-75`):

0. Owning process: `GetWindowThreadProcessId` -> `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` -> `QueryFullProcessImageNameW`, file name only (`W\lib\utils.cc:58-90`); global include/exclude filter by substring (129-144, 211-226).
1. UIA (`GetTextViaUIAutomation`, 420-519): `ElementFromHandle(hwnd)` used only as a probe, then selection is read from `automation->GetFocusedElement` (434-449); focused control type recorded (451-454).
   - 1a `TextPattern.GetSelection` on the focused element; first non-empty range wins; `GetText(-1)`; U+FFFC object-replacement chars stripped with one adjacent line break each side (358-417, 41-86).
   - 1b `LegacyIAccessiblePattern.GetIAccessible` -> `get_accSelection` (460-480; VARIANT handling 300-349).
   - 1c `ControlViewWalker` ancestors up to 10 levels, `GetSelection` only (482-513) for Chromium/Edge where a `tabindex` container has focus but the Document owns the selection (issue #18, PR #14).
   - Explicitly NO `DocumentRange` probing: a former `DocumentRange.GetAttributeValue` probe made Chromium walk the whole page on its browser UI thread, freezing every browser window ~30 s per call, twice per gesture (405-413; `W\core\engine.h:105-111`; issue #25).
2. MSAA: `AccessibleObjectFromWindow(hwnd, OBJID_CLIENT)` -> `get_accSelection` (522-539). `VT_UNKNOWN`, `VT_ARRAY`, or a non-text role in the TITLEBAR..OUTLINEBUTTON range is classified `NonTextSelection` and stops the pipeline before any clipboard copy (277-297, 321-345, 184-187).
3. Clipboard fallback (`GetTextViaClipboard`, 618-1146), gated by `ShouldProcessViaClipboard` (229-275): enabled flag, per-app include/exclude list, cursor heuristic (I-beam at mouse-down or mouse-up passes; arrow/hand passes only if the focused UIA control type is Group/Document/Text; any other custom cursor needs the `EXCLUDE_CLIPBOARD_CURSOR_DETECT` allowlist). Refuses windows owned by the calling thread (664-665; `IsWindowOnCallingThread` `W\lib\utils.cc:95-103`). Process-wide mutex (31, 668-683). Waits up to ~200 ms (5 x 40 ms) if the user is holding Ctrl/C/X/V (706-739). `BackupClipboard` of every HGLOBAL format plus CF_ENHMETAFILE, skipping synthesized/private/GDI formats (`W\lib\clipboard.cc:20-53, 158-228`); `EmptyClipboard`; `SendInput` Ctrl+Insert after releasing held Alt/Shift, using VK_RCONTROL (1149-1203); poll `GetClipboardSequenceNumber` 20 x 5 ms (891-902); if no change, `SendInput` Ctrl+C and poll 36 x 5 ms (918-943); 10 ms settle; read CF_UNICODETEXT (fallback CF_TEXT, `clipboard.cc:61-106`); `RestoreClipboard` on every exit via a scope guard (796-841; `clipboard.cc:236-311`). A physical Ctrl+C / Ctrl+X / Ctrl+Insert / Shift+Delete key-down seen by the hook during the transaction, before any injection, lets the user's own copy survive restoration (`W\core\clipboard_activity.h:106-174`; `engine.cc:786-834`). Apps on `INCLUDE_CLIPBOARD_DELAY_READ` (Acrobat) use a legacy path with a 135 ms settle (959-1146). `WM_COMMAND/ID_EDIT_COPY` is explicitly rejected because it crashes JetBrains IDEs (741-742).

**Other**: selection rectangles from `GetBoundingRectangles` with width > 1 and height < 100 filters (542-609). Skips D3D-fullscreen/presentation mode via `SHQueryUserNotificationState` cached 10 s (`W\selection_hook.cc:1424-1453`). Sets per-monitor DPI awareness for the whole process at construction (1796-1825). Modifier bitmask for the evidence path is seeded from `GetAsyncKeyState` at hook activation and then maintained from the hook stream (`clipboard_activity.h:58-68, 115-122`), with a `GetAsyncKeyState` cross-check against missed key-ups (132-136).

**Password fields**: no handling at all. `grep -i "password|IsPassword"` across `src/` and `docs/` returns zero hits.

**Browsers and Electron on Windows**: only `programName` (exe file name). No URL, tab, or site. Chromium-specific behaviour is limited to the ancestor walk, U+FFFC cleanup, the control-type cursor exceptions and the "no DocumentRange" rule. macOS has `AXEnhancedUserInterface`/`AXManualAccessibility` activation (`R\selection-hook\docs\GUIDE.md:135-139`), irrelevant on Windows.

**Documented limitations** (`R\selection-hook\docs\WINDOWS.md:155-205`): UIPI prevents a non-elevated process from receiving hook events for elevated windows (workarounds: focus monitoring, or a signed UIAccess manifest); synchronous `getCurrentSelection()` can block on a hung provider; the clipboard fallback cannot run for a window owned by the calling thread; Electron launched with `--disable-renderer-accessibility` defeats both UIA and MSAA, leaving only the clipboard path; custom cursors skip the fallback; Acrobat multi-stage clipboard writes; a context-menu copy during the transaction can be overwritten by restoration; restoration is best effort. From code: only the first non-empty range of a multi-range selection is kept (`engine.cc:378-400`); keystrokes/mouse events are dropped while a retrieval is in flight. No issues folder is vendored; the code references issues #14, #17, #18, #24 and #25.

### 1.3 Licence

MIT (`R\selection-hook\LICENSE`; per-file headers, e.g. `W\core\engine.cc:5-6`). Verbatim copying, or porting the C++ to C# P/Invoke, is permitted in a proprietary product provided the copyright and permission notice are retained.

### 1.4 Worth borrowing for TypingRecorder (ranked)

1. **[problem b: text without keystrokes / copy-only selected text]** On-demand selection read without touching the clipboard: `TextPattern.GetSelection` on the focused element -> `LegacyIAccessiblePattern` -> ancestor walk (10 levels, `GetSelection` only) -> MSAA `OBJID_CLIENT` (`W\core\engine.cc:420-539`). Trigger it (i) from the mouse-up gestures (`W\selection_hook.cc:983-1044`) and (ii) from a physical Ctrl+C / Ctrl+X key-down observed in the hook (`clipboard_activity.h:106-145`; demo pattern `node-demo.js:253-270`). This yields what the user selected or copied before the app writes the clipboard, covers context-menu copy and Ctrl+A, and provides the "selected but never copied" case. Run it in the existing out-of-process worker and keep `TR\FocusedFieldReader.cs` `IsPassword`/`IsEligibleMetadata` gating in front of it; selection-hook has no such gate.
2. **[b]** `NonTextSelection` classification (`engine.cc:277-349`) so a selected file, row, or UI object is never recorded as text.
3. **[e, a: hook performance and reliability]** Dedicated hook thread with ready/stop events and a `MsgWaitForMultipleObjectsEx` loop (`W\selection_hook.cc:1559-1635`), plus "snapshot to heap, bounded non-blocking queue, translate on the consumer" (1718-1753). TypingRecorder's hook currently runs on the WinForms UI thread and performs `GetForegroundWindow`, `OpenProcess` (`ProcessNames.Resolve`), `GetKeyboardState` and `ToUnicodeEx` inside the callback (`TR\GlobalKeyboardCapture.cs:221-346`). Any UI stall beyond `LowLevelHooksTimeout` leads Windows to silently remove the hook, which is a plausible cause of "Teams/Explorer not recorded". Caveat: `ToUnicodeEx` must still be given the foreground thread's HKL; pass vk/scan/flags/time plus an async modifier snapshot across and translate on the consumer.
4. **[a: keyboard state from the hook thread vs foreground thread]** Track modifiers from the hook stream itself (seeded from `GetAsyncKeyState` at activation) and verify with `GetAsyncKeyState` (`clipboard_activity.h:58-68, 115-136`; `W\selection_hook.cc:1736-1742`). TypingRecorder uses `GetKeyState`/`GetKeyboardState` on the UI thread inside the hook (`TR\GlobalKeyboardCapture.cs:349-356, 365`); a low-level hook fires before the key message reaches any thread's queue, so that synchronous state can be stale.
5. **[a: injected keys]** Tag your own `SendInput` via `dwExtraInfo` and skip `LLKHF_INJECTED` / own-tag events (`clipboard_activity.h:14-18, 106-113`; `engine.cc:1162`). TypingRecorder has no `LLKHF_INJECTED` check (grep over `TR\*.cs`: only the struct field `dwExtraInfo` is declared).
6. **[d: paragraph/session boundaries]** Use event-time `KBDLLHOOKSTRUCT.time` / `MSLLHOOKSTRUCT.time` and event-time modifiers for timing decisions, never drain time (`W\selection_hook.cc:977-981, 1724-1742`), so a lagging consumer does not collapse real intervals.
7. **[caution]** Never issue `DocumentRange` attribute or whole-document queries against Chromium (`engine.cc:405-413`). `TR\FocusedFieldReader.cs:206-208` reads `DocumentRange.GetText(MaxSnapshot+1)`; it is length-bounded, but if the focused element is a page Document (contenteditable) the same provider walk may apply. Measure it on a complex Chromium page with no selection.
8. Bounded worker stop plus controlled abandonment instead of an unbounded join (`W\core\worker.cc:197-272`). Lower priority: TypingRecorder already has a heartbeat-monitored out-of-process worker (`TR\FieldSnapshotClient.cs`, `TR\FieldWorkerHost.cs`).
9. Small wins: `SHQueryUserNotificationState` fullscreen/presentation gate cached 10 s (`W\selection_hook.cc:1424-1453`); U+FFFC strip (`engine.cc:41-86`).

Not a borrow (already present in TypingRecorder): exe name via `QueryFullProcessImageName` (`TR\ProcessNames.cs`); `GetClipboardSequenceNumber` baseline plus verified-change correlation (`TR\ClipboardWatch.cs:45-74`, `TR\Program.cs:642-667`); the US-only vk table is worse than `ToUnicodeEx`.

### 1.5 Irrelevant or harmful

- The `SendInput` Ctrl+Insert / Ctrl+C clipboard fallback (`engine.cc:618-1203`, `clipboard.cc`) injects keystrokes into other applications and rewrites the clipboard; it conflicts with "no covert behaviour" and carries app-specific breakage (Acrobat, JetBrains, context-menu copies overwritten).
- Suppressing hook events while a retrieval is in flight (`W\selection_hook.cc:1682, 1772`) would drop keystrokes in a typing recorder.
- US-only vk -> char table; cursor-shape heuristics; process-global DPI awareness call; macOS/Linux code; N-API/TSFN plumbing; popup-coordinate output.
- Nothing for problem (c): no URL/tab/site attribution. Nothing for layouts, dead keys, AltGr or IME.

### 1.6 Relevance

**7/10.** A direct, MIT-licensed, production-tested answer to "what did the user select or copy without reading the clipboard", plus a reference hook-thread design that addresses hook-removal and stale key state; no help for layouts/IME/site attribution, and its clipboard fallback must not be imported.

---

## 2. aw-watcher-input (`R\aw-watcher-input`)

### 2.1 What it is

A 69-line Python CLI watcher for ActivityWatch that counts keyboard and mouse activity in 5-second buckets and heartbeats them to aw-server (`R\aw-watcher-input\src\aw_watcher_input\main.py`). The README calls it work-in-progress and states it is "not a keylogger, and never will be". HEAD 2026-11-17 ("fix(main): don't exit when aw-server starts slowly at boot (#44)"); CI on Ubuntu/Windows/macOS with Python 3.9; version 0.1.0.

### 2.2 Mechanism

- Listeners are imported, not implemented here: `from aw_watcher_afk.listeners import KeyboardListener, MouseListener` (`main.py:9`). `aw-watcher-afk` is a git dependency (`pyproject.toml`), pinned 0.2.0 in `poetry.lock:75-81`; `pynput` 1.8.2 is pinned (`poetry.lock:635-641`); the PyInstaller spec lists hidden imports `pynput.keyboard._xorg` and `pynput.mouse._xorg` (`R\aw-watcher-input\aw-watcher-input.spec`). Conclusion: pynput-based via aw-watcher-afk. The listener code itself is NOT in this clone, so I could not read how it hooks or counts.
- Counts only, confirmed as far as this repo shows: the loop sleeps to a wall-clock-aligned 5 s boundary (`main.py:46-49`), merges the dicts returned by `keyboard.next_event()` and `mouse.next_event()` (57-59), and tests `all(v == 0)` on the merged values (63), i.e. numeric counters. Code comments: "FIXME: Counts both keyup and keydown" and "FIXME: Doesn't account for scrolling" (55-56). Bucket event type `os.hid.input` (30). A heartbeat with all-zero data uses a pulsetime of `poll_time + 0.1` to merge idle spans (62-69).
- No key values, no foreground app or window, no layout/IME handling, no attribution of any kind.

### 2.3 Licence

No `LICENSE` file in the repository root (directory listing: `.github`, `.gitignore`, `Makefile`, `README.md`, `aw-watcher-input.spec`, `poetry.lock`, `pyproject.toml`, `src`, `visualization`). `pyproject.toml` declares `license = "MPL-2.0"`; `visualization/package.json` also declares `"license": "MPL-2.0"`. The ActivityWatch umbrella project is MPL-2.0 to my knowledge; this cannot be verified from the clone. MPL-2.0 is file-level copyleft: files copied verbatim must remain MPL with source made available; reusing patterns is unrestricted. Nothing here is worth copying in any case.

### 2.4 Worth borrowing

Only the privacy posture (content-free counters and the explicit "never which keys" wording) as precedent for TypingRecorder's diagnostics, which already exist (`TR\GlobalKeyboardCapture.cs:135-141`, `keysSeen` / `chunksFlushed`). Wall-clock-aligned polling (`main.py:46-49`) is trivial. Nothing for problems (a) through (e).

### 2.5 Irrelevant

The aw-server/bucket/heartbeat pipeline, the pug + chart.js visualization, PyInstaller packaging, and the Python/pynput stack as a whole.

### 2.6 Relevance

**1/10.** It deliberately does the opposite of our goal (no key values), and the actual hook code lives in a different repository.

---

## 3. atbswp (`R\atbswp`)

### 3.1 What it is

A Python 3 + wxPython desktop macro recorder: records mouse and keyboard with pynput, writes a pyautogui Python script, and replays it with `exec()`. GPL-3.0. The shallow clone's HEAD is dated 2026-03-25 ("Update instructions to run from source"); the October 2026 push cited in the task is not what the clone shows. `R\atbswp\atbswp-rs` is a GTK4 UI skeleton whose buttons only `println!` (`main.rs:34-37, 46-49`); it has no capture code. Tests consist of a single version assert (`atbswp/tests/test_atbswp.py`). `pyproject.toml` declares `requires-python = ">=3.14"`.

### 3.2 Mechanism (`R\atbswp\atbswp\control.py`)

- `from pynput import keyboard, mouse` (32). `mouse.Listener(on_move, on_click, on_scroll)` and `keyboard.Listener(on_press, on_release)` are created and started when the Record toggle is pressed (329-335, 354-355).
- Characters come from pynput's `key.char` (272-275). Non-character keys map through the `LOOKUP_SPECIAL_KEY` dict to pyautogui names (133-175); an unknown key emits the literal `"### This key is not supported yet"` (124, 279-280). `on_release` decides char-vs-special by `len(str(key)) <= 3` (287).
- Repeated `keyDown` of the same key is collapsed into a single `press` (211-215). Inter-event `time.sleep(delta)` lines are emitted from `time.perf_counter()` deltas (222-226, 266-270). Mouse moves are thresholded by a "Mouse Speed" sensitivity setting (195-199).
- No foreground app/window identification, no layout handling, no dead-key/AltGr/IME handling, no injected-key filtering, no password handling. The hook thread model and the vk -> char translation live inside pynput, not in this repository, so they cannot be cited from the clone.
- Recording/playback hotkeys (F2-F12) are handled as wx key events in `R\atbswp\atbswp\gui.py:268-278`.

### 3.3 Licence

GPL-3.0 (`R\atbswp\LICENSE`; header in `control.py:3-18`). Pattern reuse only; no verbatim copying into a proprietary product.

### 3.4 Worth borrowing

Nothing concrete. The one transferable idea is collapsing key auto-repeat into a single event (`control.py:211-215`), which is a reminder to confirm how TypingRecorder treats low-level-hook auto-repeat; the explicit "unsupported key" marker is a weak precedent for the existing `onGap` codes.

### 3.5 Irrelevant or harmful

Replay via `exec()` of a generated file (404), `pyautogui.FAILSAFE = False` (52), compile-to-`.pyc` (447-477), infinite playback, the game-farming use case. No attribution or privacy concepts at all.

### 3.6 Relevance

**1/10.** A thin pynput wrapper; TypingRecorder's hook already exceeds it on every axis.

---

## Cross-cutting notes

- Only selection-hook is worth further reading; the actionable items are 1.4 points 1-6, all MIT.
- Gaps in TypingRecorder that selection-hook's design highlights: the hook runs on the UI thread and does process/UIA/`ToUnicodeEx` work inside the callback (`TR\GlobalKeyboardCapture.cs:221-346`); synchronous `GetKeyState`/`GetKeyboardState` inside the hook (349-356, 365); no `LLKHF_INJECTED` filtering; no selection read on Ctrl+C or mouse-up (TypingRecorder currently reads the clipboard after a verified change, `TR\Program.cs:642-667`).
- None of the three repositories offers anything for browser site/tab attribution (problem c) or for IME/CJK/dead-key reconstruction beyond what TypingRecorder already has.
