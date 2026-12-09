# Prior-art review: YetAnotherKeyDisplayer, Captura, KeyboardOverlay

Read-only review of three shallow-cloned repos (nothing run, built or modified; contents treated as untrusted data).
Base path `R` = `C:\Users\DWARKE~1.VAJ\AppData\Local\Temp\claude\s\881845431979\scratchpad\repos`.

Comparison baseline: `F:\dwarkesh\promteSaver\promteSaver\TypingRecorder\src\GlobalKeyboardCapture.cs`, which already has
WH_KEYBOARD_LL installed on the UI thread, ToUnicodeEx with the no-state-change flag, GetKeyboardLayout of the foreground
thread, GetKeyboardState, VK_PROCESSKEY detection (line 91, 284), AltGr pass-through (291-293), per-window buffers,
Ctrl+V/X/C gap events. It has NO LLKHF_INJECTED filter, no VK_PACKET handling, no hook timeout / re-registration, and no
dedicated hook thread (grep confirmed).

## Bottom line

None of the three repos solves (a) keystroke-chain reliability, (b) text arriving without keystrokes, (c) browser
attribution or (d) paragraph/session boundaries beyond what TypingRecorder already does. All three are key-NAME
visualizers for streamers, not text recorders. One small direct borrow (YAKD's IME virtual-key set) plus some cautionary
evidence; nothing else worth copying.

| Repo | Own hook code? | VK -> char | Foreground app | Licence | Score |
|---|---|---|---|---|---|
| YetAnotherKeyDisplayer | Yes, WH_KEYBOARD_LL + WH_MOUSE_LL (UI thread) | None (Keys enum name + rename table) | No | MIT | 2/10 |
| Captura | No, NuGet MouseKeyHook 5.6.0 (BSD-3) | None used (static JSON keymaps) | No (only for capture-source picking) | MIT | 2/10 |
| KeyboardOverlay | No, npm iohook (libuiohook) | None (scan-code tables) | No | MIT (JS only) | 0/10 |

---

## 1. YetAnotherKeyDisplayer (`R\YetAnotherKeyDisplayer`)

### 1.1 What it is
WPF on-screen display of currently held keyboard/mouse keys for streamers, optionally rendered into the RivaTuner
Statistics Server (RTSS) OSD. C#, .NET Framework 4.8.1, WPF, forced x86 because of the RTSS mixed-mode DLL
(`YAKD\YAKD.csproj:10-11`). Windows only. Actively maintained: v1.6 released 2026-11-01, last push 2026-11-03.

### 1.2 Capture mechanism
- **Hook type**: WH_KEYBOARD_LL via `SetWindowsHookEx(..., threadId 0)` in `YAKD\Hooks\Keyboard\KeyboardHook.cs:101-111`;
  WH_MOUSE_LL in `YAKD\Hooks\Mouse\MouseHook.cs:130-141`. hMod from `Marshal.GetHINSTANCE(modules[0])`.
- **Thread model**: installed from the WPF UI thread (constructed in `KeyDisplayerForm.xaml.cs:59` and
  `MainWindow.xaml.cs:622-629`). No dedicated hook thread.
- **Callback** `KeyboardHook.cs:76-99`: `code < 0` -> CallNextHookEx; ignored IME VKs -> CallNextHookEx; raises
  `KeyDown`/`KeyUp` synchronously. Subscribers do UI work inline inside the callback
  (`KeyDisplayerForm.xaml.cs:145-147` -> `AddKey` (199-223) -> `ShowKeys` sets `TextBlock.Text` at line 183).
  The hook callback therefore blocks on WPF rendering.
- **Down/up**: decided from LLKHF_UP (`flags & 0x80`, lines 88-96), not from wParam.
- **VK -> character**: none. Key name = `((Keys)vkCode).ToString()` then a static rename dictionary
  (`KeyboardHookEventArgs.cs:28`; `Helpers\KeyboardListConverter.cs:26-82`). No ToUnicode/ToUnicodeEx/MapVirtualKey, no
  GetKeyboardLayout, no keyboard state, no Shift/CapsLock, no dead keys, no AltGr. CHANGELOG 1.6 states punctuation is
  shown as unshifted US-layout characters regardless of layout.
- **IME**: hard-coded `IgnoredVkCodes` skipped in the callback (`KeyboardHook.cs:12-25, 83-86`; added in 1.5 for issue #43):
  0x15 KANA/HANGUL, 0x16 IME_ON, 0x17 JUNJA, 0x18 FINAL, 0x19 KANJI/HANJA, 0x1A IME_OFF, 0x1C CONVERT, 0x1D NONCONVERT,
  0x1E ACCEPT, 0x1F MODECHANGE, 0xE5 PROCESSKEY.
- **Injected keys**: not checked (no LLKHF_INJECTED).
- **Key repeat**: not filtered in the hook; display dedupes by name (`KeyDisplayerForm.xaml.cs:213-217`).
- **Hook timeout / re-registration**: none. `Dispose` and a finalizer call `UnhookWindowsHookEx`
  (`KeyboardHook.cs:66-74, 113-122`).
- **Foreground app/window**: never identified.
- **Mouse hook** synthesizes a wheel "key up" with `Task.Delay(300)` (`MouseHook.cs:124-128`).
- **CHANGELOG.md 1.6 "Fixed"**: hooks of a hidden window stayed active and "could slow down input"; an RTSS message box
  opened while a key was held "blocking keyboard and mouse input".

### 1.3 Licence
MIT (`LICENSE`, Alexey Yagelo 2018-2026). History per CHANGELOG: GPLv3 until 1.4, "modified MIT" in 1.5, plain MIT in 1.6.
Verbatim copy into a proprietary product is allowed with attribution. Do NOT touch `RTSSCustomOSD\` (LGPL-3.0) or
anything derived from Extended WPF Toolkit (Xceed non-commercial licence); see `THIRD-PARTY-NOTICES.md`.

### 1.4 Worth borrowing (ranked)
1. **The IME virtual-key set** (`KeyboardHook.cs:12-25`). TypingRecorder only special-cases VK_PROCESSKEY
   (`GlobalKeyboardCapture.cs:91, 284`). Treating the whole 0x15-0x1F family as "never text + IME mode transition" is a
   cheap signal to flush the buffer and defer to the UIA field-value path for CJK input (problems a/b).
2. **Evidence, not code**: the 1.6 fixes show that a leaked second hook instance measurably lags system-wide input, and
   that any blocking UI reachable from the hook callback freezes the keyboard for every app. Supports moving our hook to a
   dedicated non-UI message-loop thread with strict single-instance install/uninstall (problem e). YAKD itself is the
   counter-example (UI work inside the callback).
3. Nothing else; the LLKHF_UP flag check is cosmetic.

### 1.5 Irrelevant or harmful
No text reconstruction; layout-blind naming (would record wrong punctuation); UI rendering inside the hook callback;
`Task.Delay(300)` wheel synthesis; RTSS shared memory (LGPL); x86-only build; Xceed non-commercial dependency.

### 1.6 Score
**2/10** - a key-name overlay with no character reconstruction, no app attribution and a blocking-UI hook; only the IME VK
list and the changelog's cautionary evidence transfer.

---

## 2. Captura (`R\Captura`)

### 2.1 What it is
WPF screen recorder (screenshots, AVI/GIF/MP4 via SharpAvi/FFmpeg, audio mixing, webcam) with an optional keystroke and
mouse-click overlay burned into the video. C#, .NET Framework 4.7.2 (`src\Captura.MouseKeyHook\Captura.MouseKeyHook.csproj:3`),
Windows only. `README.md` line 4 banner: "This repository is no longer actively maintained"; the only commit in the clone is
a dependabot Newtonsoft.Json bump dated 2026-04-10.

### 2.2 Capture mechanism
- **Captura does NOT implement a hook.** `src\Captura.MouseKeyHook\Captura.MouseKeyHook.csproj:18` references NuGet package
  **MouseKeyHook 5.6.0** (`Gma.System.MouseKeyHook`, George Mamaladze). Wrapper `src\Captura.MouseKeyHook\MouseKeyHook.cs:12`
  calls `Hook.GlobalEvents()` and merely forwards WinForms `KeyDown`/`KeyUp`/`KeyPress` and mouse events (lines 15-84;
  interface `IMouseKeyHook.cs`). The library's source is not in the tree, so its hook type, thread model, ToUnicode use,
  dead-key / AltGr / injected / timeout handling could NOT be verified here.
- **Message loop**: the library hooks on the calling thread and needs a pump. The console build runs
  `Application.Run(new ApplicationContext())` purely for it (`src\Captura.Console\ConsoleManager.cs:166-167`, comment
  "MouseKeyHook requires a Window Handle to register"). The GUI build creates the hook on the WPF thread inside
  RecordingModel (`src\Captura.Core\ViewModels\RecordingModel.cs:235, 271`).
- **VK -> display**: the `KeyPress` (char) event is never consumed anywhere (grep: only `Console.CancelKeyPress`).
  `KeyRecord\KeyRecord.cs:13-27` takes `KeyEventArgs.KeyCode` + Control/Shift/Alt + `Console.CapsLock` and looks the key up
  in user-selected JSON keymaps (`keymaps\en.json, de.json, en-IN.json, ml.json, tr.json`; `KeymapViewModel.Find`,
  `KeymapViewModel.cs:110-119`), falling back to `Key.ToString().ToUpper()` (`KeyRecord.cs:126-130`). "Layout" is a static
  table, not GetKeyboardLayout; no dead keys, AltGr, IME, injected-key or repeat-rate handling.
- **Modifiers**: a bare modifier is shown only if released without another key pressed in between (`_modifierSingleDown`,
  `KeyOverlay.cs:13, 174-177, 190, 218`).
- **Repeat**: identical consecutive keys collapsed into `RepeatKeyRecord` "x N" (`KeyOverlay.cs:220-227`;
  `KeyRecord\RepeatKeyRecord.cs`).
- **Grouping**: single-character keys concatenated into one `DummyKeyRecord` while elapsed <= `Timeout` (default 2 s) and
  combined length <= `MaxTextLength` (15) (`KeyOverlay.cs:201-212`; `Models\KeystrokesSettings.cs:7-17`).
  `Steps\KeyStep.cs:72-90` does the same merge for "steps" recording.
- **Foreground**: not used for keystrokes. `src\Captura.Windows\Window.cs:84` wraps GetForegroundWindow/GetWindowText only
  to pick a capture source.
- **Keystroke log**: `SeparateTextFile` writes `"<elapsed>: <keyname>"` per KeyDown to `<video>.keys.txt` in plain text
  (`MouseKeyOverlay.cs:41-73`).
- Hotkeys use `RegisterHotKey` (`src\Captura.Hotkeys\HotKey.cs:62`), unrelated to capture.

### 2.3 Licence
MIT (`LICENSE.md`, Mathew Sachin 2020) - verbatim copy OK with attribution. Dependency MouseKeyHook is shipped under
BSD-3-Clause (`licenses\MouseKeyHook.txt`, (c) 2004-2015 George Mamaladze) - proprietary-compatible with notice, but it
would be an unreviewed, decade-old production dependency under AGENTS.md rules. Other licences in `licenses\` (FFmpeg etc.)
are irrelevant to us.

### 2.4 Worth borrowing (ranked)
1. Time-gap + length-cap chunking (`KeyOverlay.cs:201-212`, `KeyStep.Merge`) as a sanity reference for (d). We already have
   idle-timer + Enter flush + MaxBufferChars, so this is confirmation, not new code.
2. Evidence for (e): a hook thread must actually run a message pump (`Application.Run` / GetMessage), not just exist
   (`ConsoleManager.cs:166`).
3. Prior-art pointer only: if replacing our own hook with a library is ever considered, MouseKeyHook (BSD-3) is what Captura
   chose - but Captura never exercises its char-reconstruction (`KeyPress`) path, so it offers zero evidence about that
   library's text quality.
Nothing to copy verbatim.

### 2.5 Irrelevant or harmful
About 95% of the tree (video/audio/FFmpeg/webcam/Imgur/YouTube). `RepeatKeyRecord` collapsing loses real repeated
characters. Static JSON keymaps instead of ToUnicodeEx break on layout switches. The plain-text `.keys.txt` keystroke log
with no app attribution, exclusions or encryption is exactly the pattern our rules forbid. Unmaintained.

### 2.6 Score
**2/10** - keystroke capture is delegated to a third-party package whose internals are not in the repo; Captura's own logic
is key-name chunking for a video overlay.

---

## 3. KeyboardOverlay (`R\KeyboardOverlay`)

### 3.1 What it is
Electron 12 + jQuery on-screen keyboard visualizer for streamers / rhythm-game players (key highlight, press counts, KPS,
heatmap, shortcut display, configurable layouts); also runs in a plain browser via DOM keydown. JavaScript;
Windows/macOS/Linux. Last commit 2022-05-16; depends on Electron 12 and iohook ^0.9.3, both end-of-life, so effectively
abandoned.

### 3.2 Capture mechanism
- **No own hook.** `package.json:8` declares the native module **iohook** (wrapper around libuiohook); not vendored in the
  tree. `scripts\main.js:675-690`: `require("iohook")`, `ioHook.useRawcode(false)`, `ioHook.start(false)`, then
  `on("keydown"/"keyup"/"mousedown"/"mouseup"/"mousewheel")`. All of this runs in the Electron renderer process with
  `nodeIntegration:true` and `contextIsolation:false` (`main.js:24-28`). Hook type, thread model and timeout handling live
  inside iohook and could not be verified here.
- **Key identity**: `e.keycode` = libuiohook scan-code-style numbers (Esc=1, F1=59 in `asserts\main\bindings.json:1-12`)
  mapped through a `codeToKey` table; browser mode uses `e.code` (`scripts\main.js:410, 601`). No VK -> char conversion of
  any kind, no layout, no keyboard state, no dead keys, no AltGr, no IME. Modifiers come from iohook's
  `e.shiftKey/ctrlKey/altKey/metaKey` fields (e.g. `scripts\main.js:420-426`).
- **Key repeat**: a `hitMatrix` counter ignores repeated keydowns until keyup (`scripts\main.js:476-485`; reset at 602).
- **Injected keys**: not handled. **Foreground app/window**: never identified.
- **Windows always-on-top**: spawns a PREBUILT BINARY checked into the repo, `windowTop\win_x64.exe` (source
  `windowTop\windows.cpp`, reproduced in README), which loops `SetWindowPos(HWND_TOPMOST)` every 100 ms (`main.js:67-75`).
  `hookWindowMessage(278 = WM_INITMENU)` is swallowed to block the system menu (`main.js:46-55`).

### 3.3 Licence
MIT (`LICENSE`, tiger2005 2022) for the repo's JS. FontAwesome has its own licence (`fontawesome\LICENSE.txt`).
iohook/libuiohook licences are NOT in the tree; upstream libuiohook is LGPL-3.0 to my knowledge (not verified in this
clone), so nothing from that layer should be assumed MIT. There is no C# and no hook code to copy in any case.

### 3.4 Worth borrowing
Nothing. The closest candidate, the "ignore auto-repeat until keyup" counter (`scripts\main.js:476-485`), is actively wrong
for a text recorder because a held key legitimately types repeated characters.

### 3.5 Irrelevant or harmful
All of it: Electron, renderer-side global hook, a prebuilt executable in the repo (never run it), the TOPMOST spin loop, an
abandoned native dependency. Its key-code tables are libuiohook-specific and useless for Win32 VK / ToUnicodeEx work.

### 3.6 Score
**0/10** - a visual overlay with no character reconstruction, no attribution and no Windows hook code of its own; nothing
transfers to a C# text recorder.

---

## Cross-cutting observations (from this review, not from the repos' code)

- None of the three filters LLKHF_INJECTED (0x10) / LLKHF_LOWER_IL_INJECTED, handles VK_PACKET (0xE7, Unicode injected via
  SendInput by some IMEs/automation tools), detects hook timeouts or re-registers the hook, uses a dedicated hook thread, or
  captures text that arrives without keystrokes (paste / autocomplete / IME result). Those remain open for TypingRecorder
  and need different prior art.
- If real prior art for dead keys / AltGr / injected keys is wanted, the two sources these repos lean on but do not include
  deserve a separate, licence-aware look: `Gma.System.MouseKeyHook` (BSD-3; its
  `KeyboardNativeMethods.TryGetCharFromKeyboardState` / dead-key retry) and libuiohook's Windows input hook (LGPL-3.0:
  pattern study only, no copying). Neither was read in this review, so treat that as a lead, not a finding.
