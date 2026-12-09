# Prior-art review: keyviz, keycastr, Swift-Keylogger (for TypingRecorder)

Read-only source review, 2026-12-09. Nothing was built or run. Paths are absolute into the read-only clones under `C:\Users\DWARKE~1.VAJ\AppData\Local\Temp\claude\s\881845431979\scratchpad\repos\`. Line numbers refer to the files as cloned. Claims marked "not verified" could not be confirmed from the source.

Comparison baseline (what we already have, verified in `F:\dwarkesh\promteSaver\promteSaver\TypingRecorder\src\GlobalKeyboardCapture.cs`): WH_KEYBOARD_LL, `ToUnicodeEx` with the `0x4` no-state-change flag (line 121, 367), `GetKeyboardLayout` of the foreground thread (358-364), `GetKeyboardState` without `AttachThreadInput` (365), `VK_PROCESSKEY` IME gap (284-289), AltGr pass-through when Ctrl+Alt (291-305), dead key `-1` ignored (368-372), Ctrl+V/X/C gap markers (294-305). Not present in our file: `VK_PACKET` (0xE7) handling, `LLKHF_INJECTED` check, hook re-registration.

---

## 1. keyviz (github.com/mulaRahul/keyviz)

### 1. What it is
A keystroke/mouse visualizer overlay for screencasts. The current tree (v2.1.2, last merge 2026-12-04, `winget.yml` release workflow) is a **Tauri 2 app: Rust backend + React 19/TypeScript/Vite frontend**. No Dart/Flutter or Electron remains (no `*.dart`, `pubspec.*`; `package.json` has `@tauri-apps/api` only). GitHub reports TypeScript because the UI (`src/components/**`, `src/lib/keymaps.ts`) dominates line count. Targets Windows (.msi), macOS (.dmg, not notarized), Linux X11 from source. A paid "Keyviz Pro" tier exists.

### 2. Capture mechanism
The native layer is a **vendored fork of the Rust `rdev` crate** at `keyviz\src-tauri\crates\rdev` (`Cargo.toml`: name rdev, version `0.5.0-2`, author Nicolas Patry, `license = "MIT"`; comments reference rustdesk issues at `src\windows\keyboard.rs:123,216`, so it is the RustDesk-lineage fork, not crates.io 0.5.3).

- App entry: `keyviz\src-tauri\src\app\event.rs:40-44` spawns a thread and calls `rdev::listen`.
- Windows hook: `crates\rdev\src\windows\listen.rs:63-77` → `set_key_hook` = `SetWindowsHookExA(WH_KEYBOARD_LL, …, null, 0)` at `windows\common.rs:149-158`, plus `WH_MOUSE_LL` (160-168), then a bare `GetMessageA` loop (listen.rs:74).
- Callback: `listen.rs:25-49` → `convert()` at `common.rs:80-133` maps `WM_(SYS)KEYDOWN/UP` to `Key` via `key_from_code(vkCode)` (`keycodes\windows.rs`). `get_code` (`common.rs:39-47`) substitutes `scanCode` when `vkCode == VK_PACKET`; `get_scan_code` (49-63) builds extended scancodes `0xE0xx` from `flags & 0x01`, special-casing right Shift (0x36) and Pause (0x45). `dwExtraInfo` is passed through as `extra_data` (listen.rs:41,57-61) but `LLKHF_INJECTED` is never tested.
- **The listen path sets `unicode: None` (listen.rs:37)**: keyviz never calls `ToUnicodeEx`. The crate's `ToUnicodeEx` code (`windows\keyboard.rs:105-315`) is only reached from the `grab` path (`windows\grab.rs:52-62`), which keyviz does not use.
- Key → label: Rust emits the enum variant name `format!("{:?}", key)` (event.rs:51, 96-101), drops `Unknown(n)`/`RawKey(n)` by checking for `(` (52-55). Frontend `src\lib\keymaps.ts:40+` is a static `Record<string, DisplayData>` keyed by those names with hard-coded US labels (`Num2 → label "2", symbol "@"`, lines 197-200) and `switchPlatform` for mac/win wording. So labels are physical-key, layout-agnostic; it does not show typed text.
- Modifiers/repeat: Rust keeps `pressed_keys: Vec<String>` and ignores a KeyPress already in it (event.rs:56-61) to suppress auto-repeat; the toggle hotkey is a vector equality (63). Frontend `src\types\event.ts:192-201` MODIFIERS set; filter modes `none|modifiers|custom` in `src\stores\key_event.ts:34-35, 225-232`.
- Secure input / password fields: **nothing** in app or crate (grep for secure/password/IsSecureEventInput: no hits).
- Hook timeout/re-registration: none in the listen path (no `UnhookWindowsHookEx`, no error recovery). macOS tap: no `kCGEventTapDisabledByTimeout` handling, no autorepeat flag check.
- `Win32_UI_Accessibility` in Cargo is only `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` to keep the overlay topmost (`src\app\window.rs:114-140`), not UIA text reading.

### 3. Licence
keyviz itself: **GPL-3.0** (`LICENSE`, 35 KB GPLv3) → patterns only for a proprietary product. The vendored `crates\rdev` carries its own **MIT** `LICENSE` and `license = "MIT"` in `Cargo.toml`; upstream `Narsil/rdev` and the RustDesk fork are MIT. Caution: keyviz-authored edits inside the vendored dir (e.g. the CapsLock burst coalescing with tests in `macos\common.rs:226-267`) are not clearly relicensed; safest to borrow from upstream rdev / the RustDesk fork rather than this copy. Porting MIT Rust to C# is a derivative work: keep the MIT notice.

### 4. Worth borrowing (ranked)
1. **`VK_PACKET` → scanCode-as-UTF-16** (`windows\common.rs:39-47`, MIT). Solves our open problem (b): text injected via `SendInput(KEYEVENTF_UNICODE)` (AutoHotkey, autotype tools, voice/emoji panel, RDP) arrives as `VK_PACKET` with the code unit in `scanCode`; feeding it to `ToUnicodeEx` yields nothing. We currently drop it. Pair with an `LLKHF_INJECTED` (flags bit 4) check so injected text is recorded with provenance or treated as a `PASTE_EVENT`-style gap by policy (password-manager autotype arrives this way).
2. **Foreground-thread keyboard state via `AttachThreadInput` + `GetKeyboardState` + manual modifier overlay** (`windows\keyboard.rs:115-203`, MIT). Problem (a): a LL hook's own thread sees stale Shift/CapsLock/AltGr state; we only force-sync Ctrl/Alt via `GetKeyState`. Borrow the idea, not the call: `AttachThreadInput` can block on a hung foreground thread and fails across integrity levels; the lower-risk variant is synthesising the 256-byte array from `GetAsyncKeyState` (modifiers) + `GetKeyState` (toggles).
3. **Extended-scancode normalisation** (`common.rs:49-63`) and the C0-control filter (`keyboard.rs:289-300`) are small, correct details for problem (a).
4. For macOS later: the UCKeyTranslate pipeline in `macos\keyboard.rs:154-249` (persistent `dead_state` with `kUCKeyTranslateDeadKeysBit`, layout fallback chain `TISCopyCurrentKeyboardInputSource → …KeyboardLayoutInputSource → …ASCIICapable…` at 160-183 for IMEs with no uchr data, `LMGetKbdType`, skip when Cmd/Ctrl held at 134-139, main-thread dispatch 143-150) and the FlagsChanged press/release derivation (`macos\common.rs:226-267`).

The dead-key "clear buffer by calling ToUnicodeEx until ≥0" loop (`keyboard.rs:304-315`) is **not** a borrow: our `0x4` flag already avoids the side effect.

### 5. Irrelevant or harmful
The whole visualizer/UI layer; physical-key labels instead of typed text; repeat suppression (repeats are real text for us); Tauri/WebView overlay (RAM-heavy vs our 4–8 GiB target); no secure-input handling to learn from; `static mut` global callback design.

### 6. Relevance
Windows-now: **4/10** — two concrete, cheap borrows (VK_PACKET, keyboard-state sync) from the MIT crate; the app itself adds nothing. macOS-later: **6/10** — rdev's UCKeyTranslate/dead-key/layout-fallback code is a usable MIT reference for keycode→character.

---

## 2. keycastr (github.com/keycastr/keycastr)

### 1. What it is
A macOS menu-bar keystroke visualizer (`LSUIElement=1`), Objective-C with ARC, Xcode project, visualizer plug-ins, Sparkle updater and ShortcutRecorder as submodules. v0.11.1 tagged 2026-09-06; actively maintained since 2009 (© Stephen Deken; © 2014-2024 Andrew Kitchen in headers). Not sandboxed (`KeyCastr.entitlements` is an empty dict).

### 2. Capture mechanism
- **Two `CGEventTapCreate(kCGSessionEventTap, kCGHeadInsertEventTap, kCGEventTapOptionListenOnly, …)` taps** in `keycastr\keycastr\KCEventTap.m`: key tap for KeyDown|KeyUp (134-141) and a second tap for mouse + `kCGEventFlagsChanged` (150-165). The comment at 131-133 explains why: a tap containing only FlagsChanged succeeds *without* permission, so the key tap is created first and its NULL result is the permission probe. Run-loop sources on the current run loop, default mode (174-179); `removeTap` invalidates and releases (186-201). No `NSEvent addGlobalMonitor`, no IOKit.
- Keycode → string: callbacks wrap the CGEvent as `[NSEvent eventWithCGEvent:]` (226-238); `KCKeystroke.m:40-49` copies `keyCode`, `characters`, `charactersIgnoringModifiers`. For the display cap it uses `UCKeyTranslate(_uchrData, keyCode, kUCKeyActionDisplay, 0, LMGetKbdType(), kUCKeyTranslateNoDeadKeysBit, …)` in `KCEventTransformer.m:354-360`, with `_uchrData` from `TISCopyCurrentKeyboardLayoutInputSource` + `kTISPropertyUnicodeKeyLayoutData` (82-98). **Layout changes invalidate the cached transformer** via a distributed-notification observer on `kTISNotifySelectedKeyboardInputSourceChanged` (39-46, 120-132). Special-key glyph table at 160-215 (includes JIS 英数/かな, F1-F20). Modifier glyph composition at 217-318.
- Permissions: no `AXIsProcessTrusted`, `CGPreflightListenEventAccess`, `CGRequestListenEventAccess` or `IOHIDRequestAccess`. On tap failure, macOS < 10.15 gets a custom alert whose "Open System Preferences" runs AppleScript to reveal `Privacy_Accessibility` (`KCAppController.m:186-224`); on ≥ 10.15 it silently relies on the OS Input Monitoring prompt and the README tells the user to restart the app. No runtime re-check after grant.
- Secure input: **no `IsSecureEventInputEnabled`/`EnableSecureEventInput` call anywhere** (grep: none). README's "will never receive or display your passwords" relies on the window server withholding key events from session taps while secure input is active. Not verified in code.
- Robustness: no `kCGEventTapDisabledByTimeout`/`ByUserInput` re-enable (grep: none). `NSWorkspaceDidActivateApplicationNotification` sends a nil key-up to clear stuck keys (`KCAppController.m:154-160`); disabling capture clears modifier flags (456-464).
- `KCVisualizerTests\KCKeystrokeConversionTests.m` holds real fixtures: Option+u / Option+e dead keys give `characters:@""` (164, 249-266), Shift-Tab is U+0019 (226-229), ß on keyCode 27 (280, 350-352).

### 3. Licence
**BSD-3-Clause** (`LICENSE.md`). Code may be copied into a proprietary macOS build with the copyright notice/disclaimer retained and no use of the KeyCastr name for endorsement.

### 4. Worth borrowing (macOS port; nothing for Windows-now)
1. **Tap setup + permission probe** (`KCEventTap.m:126-184`): session-level, listen-only, split taps so FlagsChanged cannot mask a missing Input Monitoring grant. Add what it lacks: `CGPreflightListenEventAccess`/`CGRequestListenEventAccess` (10.15+), and re-enable on `kCGEventTapDisabledByTimeout`.
2. **Layout cache invalidation on `kTISNotifySelectedKeyboardInputSourceChanged`** (`KCEventTransformer.m:39-46,120-132`): cheaper than rdev's per-keystroke `TISCopyCurrent…` calls — matters for idle-CPU goals.
3. **Use `NSEvent.characters` from `eventWithCGEvent` as the primary typed-text source** (`KCEventTap.m:226-231`, `KCKeystroke.m:40-49`) with `UCKeyTranslate` only as fallback; the test fixtures show CGEvent strings do not compose dead keys, so combine with rdev's persistent `dead_state` (or an AX focused-value read, our Windows UIA analogue) for accents/IME.
4. **Stuck-modifier reset on app switch** (`KCAppController.m:154-160`) — same bug class as our "protected-field pause stuck" fix.
5. Test vectors from `KCKeystrokeConversionTests.m` for a macOS keycode→char unit suite.

### 5. Irrelevant or harmful
Visualizer views, Sparkle (network updater), ShortcutRecorder, AppleScript to System Preferences (deprecated pane IDs on Ventura+; use `x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent`), absence of any secure-input check — we must add `IsSecureEventInputEnabled()` polling/flush plus AX `AXSecureTextField` role checks rather than trust README claims.

### 6. Relevance
Windows-now: **1/10** — macOS only. macOS-later: **8/10** — the cleanest, permissively licensed reference for the exact tap type, permission probe and layout-change handling we will need.

---

## 3. Swift-Keylogger (github.com/SkrewEverything/Swift-Keylogger)

### 1. What it is
A ~420-line Swift 4 command-line keylogger (2017; last commit 2018-07-06, unmaintained) that logs HID keyboard usages to plaintext files per day and per frontmost app, intended to run detached with `nohup` and killed via `ps`/`kill`. Three files: `Keylogger\Keylogger\Keylogger.swift`, `CallBackFunctions.swift`, `main.swift`.

### 2. Capture mechanism
- `IOHIDManagerCreate` (`Keylogger.swift:28`), matching dictionaries for `kHIDPage_GenericDesktop`/`kHIDUsage_GD_Keyboard` and `_Keypad` (49-52, 118-125), `IOHIDManagerRegisterInputValueCallback` (69), `IOHIDManagerOpen` (127-130), scheduled on the main run loop (`start` 133-136, `stop` 139-142); device connect/removal callbacks log device descriptions (`CallBackFunctions.swift:18-79`); `main.swift:10-13` runs `RunLoop.main`.
- Value callback (`CallBackFunctions.swift:81-161`): keeps usage page 0x07, usages 4…231, `IOHIDValueGetIntegerValue` = pressed. Mapping is a **hard-coded US-QWERTY table** `usage → [unshifted, shifted]` (`Keylogger.swift:145-256`) rebuilt as a computed property on every keystroke. The "shifted" column is only selected by a CapsLock toggle (135-139, 145-152); Shift itself is not applied — modifiers 224-231 are written as `\LS(` … `)` wrappers (140-143, 156-159). No layout awareness, no dead keys, no IME, no window title/URL. App attribution is `NSWorkspace.didActivateApplicationNotification` → `localizedName` (`Keylogger.swift:59-62, 80-115`).
- Secure input: **no detection**. README claims secure fields are not captured "due to EnableSecureEventInput"; the code contains nothing to that effect (not verified; raw-HID access was historically the way to bypass secure input, which is one reason Apple gated it).
- Current-macOS viability: `IOHIDManagerOpen` on keyboard devices requires the **Input Monitoring TCC grant (10.15+)**, attributed to the launching process (Terminal when run via `nohup`), with no `IOHIDRequestAccess(kIOHIDRequestTypeListenEvent)` call; the sandbox advice (`com.apple.security.device.usb`) is insufficient today. Swift 4 syntax (`NSArray.adding`, force casts to `CFMutableDictionary`) may not compile cleanly. Treat as non-viable as written.

### 3. Licence
**MIT** (`LICENSE`, 2017, blank copyright name). Legally copyable with notice, but there is nothing technically worth copying.

### 4. Worth borrowing
Nothing concrete. The only reusable fact is architectural: the IOKit HID route yields raw usage codes with no layout, no dead keys, no IME and no secure-input semantics, so for our macOS port it is the wrong layer; use a CGEventTap (keycastr) plus Accessibility reads. Its "usage 4…231, page 0x07" filter (`CallBackFunctions.swift:86-94`) is the only correct snippet and is trivial.

### 5. Irrelevant or harmful (not adoptable)
Stealth posture: `nohup` background run, no UI or consent, no pause, kill via `ps`; plaintext logs next to the executable including per-device inventory; HID-level capture that sidesteps the window server's secure-input mechanism; hard-coded US layout with wrong Shift handling; per-keystroke dictionary rebuild (CPU). All contrary to our consent-first, encrypted, protected-field-excluding design.

### 6. Relevance
Windows-now: **0/10** — macOS-only and nothing transferable. macOS-later: **1/10** — useful only as the documented counter-example for why IOKit HID is not the right capture layer.

---

## Cross-cutting answers to the open problems

- **(a) keystroke chain on Windows**: only keyviz/rdev is relevant; borrow `VK_PACKET` and foreground-thread keyboard-state sync; none of the three handle hook timeouts, re-registration or `LLKHF_INJECTED` — no prior art here, we remain on our own.
- **(b) text without keystrokes**: `VK_PACKET` (rdev) is the single concrete hit; nothing addresses paste/IME commit/autofill beyond that.
- **(c) hook performance**: nothing new; keycastr's layout-cache invalidation is the only idle-CPU-relevant pattern (macOS).
- **(d) macOS design**: CGEventTap at `kCGSessionEventTap`, ListenOnly, split key/flags taps (keycastr) + `CGPreflight/RequestListenEventAccess` + `kCGEventTapDisabledByTimeout` re-enable (none do it) + explicit `IsSecureEventInputEnabled()` checks and AX `AXSecureTextField` role exclusion (none do it) + `NSEvent.characters` primary / `UCKeyTranslate` with persistent dead-key state and the rdev layout fallback chain as secondary. Avoid IOKit HID.
- **(e) licences**: keycastr BSD-3 and rdev MIT are directly usable with attribution; keyviz app code is GPL-3 (patterns only); Swift-Keylogger MIT but worthless.
