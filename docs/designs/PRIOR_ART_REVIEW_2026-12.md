# Prior-art review: 13 keystroke / selection repositories vs TypingRecorder

Date: 9 December 2026. Scope: the 13 GitHub repositories the owner listed, reviewed one by one
against the active `TypingRecorder/` build (C# WinForms, single exe). Method: 12 repositories were
shallow-cloned into an isolated scratch folder and read (never built or run); Crypto-Clipper was read
from its GitHub page only because it is malware source. Every mechanism claim below was taken from
the repository's own source, with file and line references, and the top findings were re-checked
by hand. Licence facts come from each repository's LICENSE file and GitHub metadata.

## Verdict in one paragraph

Nobody in this list has built our core. None of the 13 projects reconstructs typed *text* across
applications with app/site attribution: they are on-screen key-name overlays for streamers (keyviz,
keycastr, YetAnotherKeyDisplayer, KeyboardOverlay, Captura's overlay), a hardware switch tester
(Keyboard-Tester), an activity counter (aw-watcher-input), a macro recorder (atbswp), hobby keyloggers
(keylogger-rs, Swift-Keylogger, LumbrJack) and one clipboard hijacker (Crypto-Clipper). Our existing
chain (WH_KEYBOARD_LL + ToUnicodeEx, out-of-process UIA field reader, clipboard listener, browser URL
reader, session reconciler) already does more than any of them. **One repository is a genuine find:
`0xfullex/selection-hook` (MIT).** It solves a problem we have not solved, copy-only / selected-text
capture without reading the clipboard, and its hook-thread design is cleaner than ours. A second,
smaller find is the MIT `rdev` crate vendored inside keyviz, which handles `VK_PACKET` text that our
hook silently drops. Everything else yields at most a snippet or a cautionary example.

## Ranking

| # | Repository | What it really is | Lang | Licence | Maintained | Score (Windows now) | Take |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | 0xfullex/selection-hook | Cross-app selected-text monitor: UIA, then MSAA, then clipboard fallback; dedicated hook thread; MTA UIA worker | C++ (Node addon) | MIT | Yes (Oct 2026) | **7/10** | Selection-read chain, hook thread, modifier/injected handling |
| 2 | nishatrhythm/Keyboard-Tester | Win32 switch tester, WH_KEYBOARD_LL with a near-empty callback | C++ | MIT | Archived | 6/10 | Thin-callback + PostMessage pattern; scan-code L/R + numpad resolution |
| 3 | mulaRahul/keyviz (its vendored `rdev` crate) | Tauri 2 key visualizer; Rust `rdev` fork does the hooking | Rust + TS | App GPL-3.0; `rdev` MIT | Yes (Dec 2026) | 4/10 | `VK_PACKET` handling; keyboard-state sync idea (from `rdev` only) |
| 4 | Jagailo/YetAnotherKeyDisplayer | WPF key-name overlay | C# | MIT | Yes (Nov 2026) | 2/10 | IME virtual-key ignore set only |
| 5 | MathewSachin/Captura | Screen recorder; keystroke overlay via NuGet MouseKeyHook | C# | MIT (lib BSD-3) | No (banner says unmaintained) | 2/10 | Nothing to copy; confirms chunking we already have |
| 6 | seaung/keylogger-rs | 1 Hz `GetAsyncKeyState` polling counter + Windows service | Rust | MIT | Stale (Jan 2025) | 2/10 | Nothing; polling is the anti-pattern |
| 7 | keycastr/keycastr | macOS CGEventTap visualizer | Obj-C | BSD-3 | Yes (Sep 2026) | 1/10 (macOS later: 8/10) | macOS port reference only |
| 8 | ActivityWatch/aw-watcher-input | Counts key events, stores no key values; hook lives in another repo | Python | MPL-2.0 (declared, no LICENSE file) | Yes (Nov 2026) | 1/10 | Nothing |
| 9 | RMPR/atbswp | pynput macro recorder with `exec()` replay | Python | GPL-3.0 | Yes | 1/10 | Nothing (GPL, thin wrapper) |
| 10 | belazr/LumbrJack | Kernel-mode kbdclass filter driver | C | GPL-3.0 | Stale (2023) | 1/10 | Excluded: kernel driver, GPL |
| 11 | SkrewEverything/Swift-Keylogger | IOKit HID keylogger, Swift 4, 2018 | Swift | MIT | Dead | 0/10 (macOS later: 1/10) | Excluded: stealth posture, wrong layer |
| 12 | tiger2005/KeyboardOverlay | Electron 12 + iohook overlay, ships a prebuilt exe | JS | MIT (iohook layer LGPL, not vendored) | Dead (2022) | 0/10 | Nothing |
| 13 | alexjensen2005/Crypto-Clipper | Clipboard address-swapping malware with process-name spoofing and Run-key persistence | Python | None | n/a | 0/10 | Excluded entirely |

## What to borrow, in priority order

All references are to the cloned source as reviewed on 9 Dec 2026; `TR` = `TypingRecorder/src`.

### 1. selection-hook: selected-text capture without the clipboard (MIT, verbatim port allowed with notice)

- **Retrieval chain** `src/windows/core/engine.cc:111-208` and `420-539`: resolve the owning process,
  then on the *focused* element (not the HWND) try `TextPattern.GetSelection`, first non-empty range,
  `GetText(-1)` with U+FFFC stripped; then `LegacyIAccessiblePattern.get_accSelection`; then walk up
  to 10 ancestors with the control-view walker (needed for Chromium/Edge); then MSAA
  `AccessibleObjectFromWindow(OBJID_CLIENT)`. This is exactly the "copy without changing a field"
  lane that `V1_MONITORING_CORE.md` lists as not implemented. It belongs inside our existing
  `--field-worker` child, behind the `IsPassword` / protected-field gate in `TR/FocusedFieldReader.cs`
  (selection-hook has no password handling of its own; grep confirms zero hits).
- **Trigger design** `src/windows/selection_hook.cc:916-1149`: mouse-up after a drag of 8 px or more
  in an unmoved window, double-click, Shift+click; and a physical Ctrl+C / Ctrl+X / Ctrl+Insert
  observed in the hook (`core/clipboard_activity.h:106-145`). For us the trigger is the Ctrl+C/X we
  already see in `TR/GlobalKeyboardCapture.cs`: read the selection *before* the app writes the
  clipboard, which also covers context-menu copy and Ctrl+A.
- **NonTextSelection classification** `engine.cc:277-349`: a selection that comes back as an object,
  row or file list is stopped before it can be recorded as text.
- **Dedicated hook thread** `selection_hook.cc:1559-1635`: `PeekMessageW` to force the queue,
  install both LL hooks on that thread, signal a ready event, loop on
  `MsgWaitForMultipleObjectsEx(..., QS_ALLINPUT, MWMO_INPUTAVAILABLE)`, unhook on the same thread. The
  callbacks (`1640-1788`) only snapshot the event to the heap and push to a bounded queue (128
  keyboard / 512 mouse, dropped when full); all translation happens on the consumer.
- **Modifier state from the hook stream** seeded and verified with `GetAsyncKeyState`
  (`clipboard_activity.h:58-68, 115-136`; `selection_hook.cc:1736-1742`), and **event-time
  timestamps** from `KBDLLHOOKSTRUCT.time` for boundaries, never drain time.
- **Own-input tagging**: `dwExtraInfo` marker plus `LLKHF_INJECTED` check (`clipboard_activity.h:14-18,
  106-113`; `engine.cc:1162`).
- **Caution it documents**: never issue `DocumentRange` attribute / whole-document queries against
  Chromium; a former probe froze Chromium about 30 s per call (`engine.cc:405-413`, issue #25). Our
  `TR/FocusedFieldReader.cs:206-208` reads `DocumentRange.GetText(MaxSnapshot+1)`; it is length-bounded
  but should be timed on a complex Chromium `contenteditable` page.
- **Do not import**: the `SendInput` Ctrl+Insert / Ctrl+C clipboard fallback (`engine.cc:618-1203`)
  injects keystrokes into other apps and rewrites the clipboard. That conflicts with our
  no-covert-behaviour rule and is unnecessary: when TextPattern and MSAA fail we record a gap.
  Also skip its "suppress hook events while a retrieval is in flight" behaviour, which would drop
  keystrokes.

### 2. `rdev` crate (MIT, vendored in keyviz under `src-tauri/crates/rdev`): VK_PACKET and keyboard-state sync

- `src/windows/common.rs:39-47`: when `vkCode == VK_PACKET (0xE7)` the UTF-16 unit is in `scanCode`.
  Text injected with `SendInput(KEYEVENTF_UNICODE)` (AutoHotkey, auto-typers, the Windows emoji and
  voice panels, some RDP paths) arrives this way. Our hook has no `VK_PACKET` branch, so that text is
  dropped today. Pair it with an `LLKHF_INJECTED` check so the entry can be labelled as injected
  rather than typed.
- `src/windows/keyboard.rs:105-315`: builds the 256-byte key-state array for `ToUnicodeEx` after
  syncing with the foreground thread. Take the *idea*, not the `AttachThreadInput` call (hang and
  integrity-level risks): synthesise the array from `GetAsyncKeyState` / `GetKeyState` for
  Shift/Ctrl/Alt/CapsLock. Our `VkToText` calls `GetKeyboardState` on the UI thread from inside the LL
  callback, which can lag the key that just arrived.
- Borrow from upstream `Narsil/rdev` or the RustDesk fork (both MIT) rather than keyviz's edited copy,
  because keyviz's own edits inside the vendored crate are not clearly relicensed.

### 3. Keyboard-Tester (MIT): keep the LL callback nearly empty

- `KeyboardTester.cpp:901-928`: the hook proc reads `KBDLLHOOKSTRUCT`, packs scan code + extended
  flag, `PostMessageW`s to its own window and returns. All work happens on the pumped message
  (`829-899`). Our `ProcessKey` currently does `GetForegroundWindow`, process-name resolution,
  `GetKeyboardState` and `ToUnicodeEx` inside the callback on the WinForms UI thread. If that thread
  stalls past `LowLevelHooksTimeout`, Windows silently removes the hook. That is a plausible cause of
  the "typed but nothing saved" reports behind the recent `--trace` / `--no-field` diagnostics.
- `ResolveVk` (`793-827`): scan-code + extended-flag rules that identify left/right modifiers and
  the physical numpad with NumLock off. Useful if we ever attribute keys physically.
- `GetKeyNameTextW` fallback (`685-689`) for labelling unmapped keys in the Diagnostics tab.

### 4. YetAnotherKeyDisplayer (MIT): IME virtual-key set

- `YAKD/Hooks/Keyboard/KeyboardHook.cs:12-25`: treat 0x15 KANA/HANGUL, 0x16 IME_ON, 0x17 JUNJA,
  0x18 FINAL, 0x19 KANJI/HANJA, 0x1A IME_OFF, 0x1C CONVERT, 0x1D NONCONVERT, 0x1E ACCEPT,
  0x1F MODECHANGE and 0xE5 PROCESSKEY as "never text, IME transition". We only special-case
  VK_PROCESSKEY. Seeing any of these is a cheap signal to flush the keystroke buffer and defer to the
  UIA field-value path for the composed CJK text.
- Its 1.6 changelog is evidence, not code: a leaked second hook instance measurably lagged
  system-wide input, and any blocking UI reachable from the callback froze the keyboard for every
  app. Both argue for a single-instance hook on a non-UI thread.

### 5. keycastr (BSD-3) and `rdev` macOS code (MIT): for the later macOS port only

- Session-level listen-only `CGEventTap` with separate key and flags taps, where the key tap's NULL
  result doubles as the permission probe (`keycastr/KCEventTap.m:126-184`); layout cache invalidated
  on `kTISNotifySelectedKeyboardInputSourceChanged`; `UCKeyTranslate` with persistent dead-key state
  and the layout fallback chain from `rdev/src/macos/keyboard.rs:154-249`.
- Neither repository checks `IsSecureEventInputEnabled` or `AXSecureTextField`; we must add both.
  Avoid the IOKit HID layer that Swift-Keylogger uses: it has no layout, dead-key, IME or secure-input
  semantics and needs Input Monitoring consent anyway.

## Gaps in our own hook that this review exposed (verified in `TR/GlobalKeyboardCapture.cs`)

1. The LL callback runs on the WinForms UI thread and does process lookup, `GetKeyboardState` and
   `ToUnicodeEx` inline (`221-346`). A UI stall can get the hook silently removed by Windows.
2. No `LLKHF_INJECTED` filter and no `VK_PACKET` (0xE7) branch: injected Unicode text is dropped and
   injected key events are indistinguishable from typing.
3. `GetKeyboardState` / `GetKeyState` are read synchronously in the callback (`349-356, 365`); for an
   LL hook the event has not reached any thread's queue yet, so the state can be stale.
4. No hook-timeout detection or re-registration anywhere. None of the 13 repositories has this either,
   so it stays an open design item.
5. Copy-only selection capture is not implemented; selection-hook is the reference.

## What no repository solves

- Browser site / tab attribution beyond what we already do with the Chromium address bar.
- IME / CJK composition text: every repository either ignores IME keys or drops them.
- Paragraph / editing-session boundaries: only Captura has a 2 s / 15-char chunker, which we exceed.
- Password / secure-field exclusion on Windows: not one repository checks `IsPassword`; our gate is
  ahead of all of them.
- RawInput (`WM_INPUT` / `RIDEV_INPUTSINK`) as an alternative to `WH_KEYBOARD_LL`: no repository uses
  it; Keyboard-Tester's "raw hardware" wording refers to the hook's scan codes.

## Licence summary

- Copy with attribution: selection-hook (MIT), `rdev` upstream (MIT), Keyboard-Tester (MIT),
  YetAnotherKeyDisplayer (MIT, but not its `RTSSCustomOSD` LGPL folder or the Xceed non-commercial
  toolkit), keycastr (BSD-3, no use of its name for endorsement), Captura (MIT; its MouseKeyHook
  dependency is BSD-3 but would be an unreviewed decade-old production dependency).
- Pattern only, no snippets: keyviz app code (GPL-3.0), atbswp (GPL-3.0), LumbrJack (GPL-3.0),
  aw-watcher-input (MPL-2.0, file-level copyleft).
- Not adoptable in any form: Crypto-Clipper (malware: covert clipboard replacement, process-name
  spoofing, persistence, exfiltration), LumbrJack (kernel driver), keylogger-rs service auto-start
  (hidden background collector), Swift-Keylogger (stealth posture).

## Suggested next steps (not started)

1. Move the keyboard hook to a dedicated message-loop thread with a thin callback and a bounded
   queue; translate with `ToUnicodeEx` on the consumer using a synthesised key-state array
   (selection-hook + Keyboard-Tester + `rdev` patterns).
2. Add `VK_PACKET` and `LLKHF_INJECTED` handling with an "injected" label on the entry.
3. Port selection-hook's UIA / MSAA selection read into `--field-worker`, triggered by the Ctrl+C /
   Ctrl+X we already observe, behind the existing protected-field gate; record a gap, never fall back
   to synthetic Ctrl+C.
4. Extend the IME virtual-key set and flush to the field reader on IME transitions.
5. Time `DocumentRange.GetText` against a heavy Chromium `contenteditable` page.
6. Keep keycastr / `rdev` macOS notes for the later port; add the secure-input checks they lack.

Per-repository reviewer notes with full file and line citations are in `prior_art_2026-12/`
(four files, one per review group); this document carries the conclusions.
