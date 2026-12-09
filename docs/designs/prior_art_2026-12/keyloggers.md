# Prior-art review for TypingRecorder

Scope: I read all source in the three clones (none run, built, or modified) and fetched only the GitHub page for Crypto-Clipper. Paths are under the scratchpad repos folder; line numbers are from the cloned files. TypingRecorder's own hook (`src/GlobalKeyboardCapture.cs`) already does `WH_KEYBOARD_LL` + `ToUnicodeEx(TU_NOCHANGE)` with per-layout `hkl`, IME/AltGr/dead-key handling, a protected-field pause, and per-window buffering, so borrows are ranked against what it already has.

---

## Repo 1: Keyboard-Tester (nishatrhythm) — C++17 / Win32+GDI, Win10/11, ARCHIVED, single commit

**1. What it is.** One 1809-line file (`Keyboard-Tester/KeyboardTester.cpp`) that draws a keyboard and reports switch health: per-key hold time, peak simultaneous keys ("NKRO"), VK + scan codes. It is a hardware tester, not a text recorder — it never reconstructs characters. Also ships a prebuilt `KeyboardTester.exe` (~365 KB, untrusted — do not run) and an unrelated Tkinter prototype `script.py`.

**2. Capture mechanism (verified).**
- **Hook, NOT RawInput.** `SetWindowsHookExW(WH_KEYBOARD_LL, ...)` at line 1530; unhook at 1711-1714. No `RegisterRawInputDevices` / `WM_INPUT` anywhere; the README's "raw hardware" wording just means the hook's `vkCode`/`scanCode`. So it is not the RawInput prior art our open-question (a) hoped for.
- **Thread model (the main lesson).** The hook proc (901-928) does almost no work: reads `KBDLLHOOKSTRUCT`, checks `LLKHF_EXTENDED` (909), packs `scanCode | (extended<<24)` and `PostMessageW`s `WM_APP_KEYDOWN/KEYUP` to its own window (912-913), then always `CallNextHookEx`. All stateful work runs later on the UI thread in `HandleKeyDown/Up` (829-899). This keeps the hook well under the `LowLevelHooksTimeout` and avoids re-entrancy — a cleaner separation than our `ProcessKey`, which does dictionary/StringBuilder work inside the callback.
- **vk->char: none.** It only maps vk->friendly label, via a static table plus `GetKeyNameTextW(scanCode<<16 | extended<<24)` fallback (664-693).
- **Physical-key disambiguation (`ResolveVk`, 793-827):** extended-flag + scan-code rules that recover left/right modifiers and the numpad even with NumLock off — `RETURN`+extended => numpad Enter (795); `SHIFT` via scan `0x36` => RShift (799-802); `CONTROL`/`MENU` via extended => R variant (803-808); non-extended scan `0x47`-`0x53` => numpad (810-824). This is scan-code identity of the physical key, independent of layout.
- **Foreground identification:** only `GetForegroundWindow()==g_hWnd` to gate clicks/sound (904); no per-app attribution.
- **Injected keys:** not checked (no `LLKHF_INJECTED` test) — it wants synthetic keys too.

**3. Licence.** MIT (README). Copy verbatim into our closed-source product WITH attribution (keep the MIT notice). The cleanest licence of the four.

**4. Worth borrowing, ranked.**
1. Hook-thread minimalism: do only capture + PostMessage in the LL proc, run reconstruction on the pumped message. Could make our Teams/Explorer drops less likely if they stem from the callback occasionally overrunning the hook timeout. Pattern at 901-928 + 1549-1563.
2. `ResolveVk` scan-code/extended disambiguation (793-827): we don't distinguish L/R modifiers or physical numpad; useful if we ever attribute keys physically or harden non-QWERTY numpad handling.
3. `GetKeyNameTextW` fallback (685-689) for labelling otherwise-unmapped keys in our diagnostics tab.

**5. Irrelevant/harmful.** The GDI renderer, audio synth, DPI, tray — all UI, irrelevant. Note the tray "background monitoring" writes every keystroke's codes to a plaintext live log and flushes to disk; benign for a local tester but exactly the always-on-logging posture our rules forbid without per-source opt-in. It also swallows Win/Alt/F10 while focused (921-924) — never do that in a passive recorder. No stealth, no network, no persistence, runs non-elevated.

**6. Relevance: 6/10** — same core API we use, and its hook-thread/worker split plus scan-code disambiguation are concrete, MIT-licensed, but it adds no RawInput and no text reconstruction.

---

## Repo 2: keylogger-rs (seaung) — Rust, cross-platform, MIT, pushed 2025-01

**1. What it is.** ~250 lines of Rust that records WHICH keys were pressed and HOW OFTEN (a frequency counter), with an optional Windows service mode. Not a text recorder and not covert by construction, but it is an always-on background collector with no consent gate.

**2. Capture mechanism (verified).**
- **API:** the `device_query` crate (`Cargo.toml` line 7, `device_query = "2.1.0"`), i.e. polling, NOT `SetWindowsHookEx` and NOT `rdev`. `DeviceState::new()` then `device_state.get_keys()` in a loop with `thread::sleep(1s)` (`src/main.rs` 36-48; same loop in `service.rs` 70-77 and 98-105). `device_query` on Windows is built on `GetAsyncKeyState`-style polling. A 1-second poll only samples key STATE, so it misses fast keypresses entirely and cannot order keystrokes — unusable for reconstructing typed text, and the opposite of what we need.
- **vk->char: none.** Keys are `device_query` `Keycode` enums formatted with `{:?}` ("A","Space") and counted into a HashMap, serialized to `keypress.json` (`main.rs` 16-34). No layout, no `ToUnicodeEx`, no dead-key/AltGr/IME handling at all.
- **Foreground app: none.** No window/process attribution.
- **Service mode (`service.rs`):** standard `windows-service` scaffolding — `define_windows_service!`, set SERVICE_RUNNING, stop flag (23-91); `install_service` uses `AutoStart` (122) via the SCM; install/uninstall also documented with `sc create`/`sc start` in README. It is an auto-start background service, but it uses the real SCM, the service name/display name are honest ("KeyloggerService"/"Keylogger Service"), and there is NO hiding, no process-name spoofing, no anti-VM, no network/exfiltration. So: auto-start-without-consent is not adoptable for us, but it is not stealth-engineered.

**3. Licence.** MIT (`LICENSE`, "Copyright (c) 2024 seaung"). Verbatim-copyable with attribution — but there is nothing here worth copying.

**4. Worth borrowing.** Essentially nothing for our goal. The only transferable idea is negative/contrastive: it documents that a polling approach (`device_query`/`GetAsyncKeyState` at 1 Hz) is inadequate for text capture, which validates our `WH_KEYBOARD_LL` event-driven choice over the RawInput-vs-polling question. The `windows-service` pattern is textbook but irrelevant: we are a visible foreground app and must not auto-start a background collector.

**5. Irrelevant/harmful.** The whole service path (`run_as_service`, `AutoStart` install) is the "hidden background collector" our rules forbid; flag as NOT adoptable. No layout/char logic to learn from.

**6. Relevance: 2/10** — same problem domain but wrong mechanism (slow polling), no text reconstruction, and its only distinctive feature (auto-start service) is one we are barred from using.

---

## Repo 3: LumbrJack (belazr) — C (kernel WDM driver) + C++ user client, GPL-3.0, Win10/11 x64

Kernel-mode is out of scope for us, so this is brief. A kernel driver would force test-signing/attestation-signing, break our "single unsigned exe, closed-source, sellable" model, trip security products, and is squarely the kind of covert/kernel mechanism our product rules forbid.

Mechanism (3-4 sentences): it is a WDM upper filter driver that attaches to `\Driver\kbdclass` and `\Driver\mouclass` (`LumbrJackDriver/src/entry.c` 38-53, 190-235) and, on each completed read IRP, copies `KEYBOARD_INPUT_DATA`/`MOUSE_INPUT_DATA` off a completion routine into a semaphore+spinlock `BlockingQueue` drained by a worker thread to `C:\kbd.log` / `C:\mou.log` (`dispatch.c` 233-282; `log.c`). A user-mode C++ client (`LumbrJackClient`) installs/starts the driver as a `SERVICE_KERNEL_DRIVER` via the SCM and toggles logging through `DeviceIoControl` IOCTLs (`client/main.cpp`, `setup.cpp`, `requests.cpp`, `ioctl.h`). Its own scan-code->ASCII table is hard-coded for German layouts and documented as broken (`log.c` 198-233; README "Known Issues"), which only underscores that layout-correct text must come from `ToUnicodeEx` in user space, as we already do.

- **Licence:** GPL-3.0 — incompatible with our proprietary closed-source product; pattern-only, do not copy any snippet.
- **Worth borrowing:** nothing adoptable. The one transferable concept is architectural, not code: a bounded producer-consumer queue between the capture point and the file writer so capture never blocks — but we already have `WriteQueue.cs`. The kbdclass approach would capture text that arrives without keystrokes at the device level, but at a cost we have ruled out.
- **Relevance: 1/10** — educational only; kernel driver is categorically excluded.

---

## Repo 4: Crypto-Clipper (alexjensen2005) — Python, GitHub page only (NOT cloned)

This is clipboard-hijacking malware ("clipper"). Per its README it watches the clipboard on a background thread (`pyperclip`, ~500 ms poll), regex-matches BTC/ETH/SOL/TRX/LTC/DOGE addresses, and silently SWAPS a copied address for an attacker's from an address book so funds go to the attacker. Its only capture mechanism is clipboard polling + replacement — no keyboard hook, nothing novel for keystroke capture. The repo advertises process-name disguise (config spoofs "rdpclip"), HKCU Run-key auto-start, a tray/stealth mode, and a "builder" that emits standalone clients with an embedded Python runtime (`hooks/sender.py` "HTTP transport", `hooks/encoder.py`); the "educational" disclaimer does not change what these do.

NOT adoptable in any form: it is covert, deceptive, and destructive, and it violates every one of our rules (covert clipboard polling, hidden persistence, process spoofing, exfiltration). We already do clipboard capture the right way via `AddClipboardFormatListener` (event-driven, visible, consented) in `ClipboardWatch.cs`; there is nothing to learn here except what our product must never resemble.

**Relevance: 0/10.**

---

## Bottom line for TypingRecorder's open problems

- **(a) Keystroke-chain reliability / Teams-Explorer drops:** the single genuinely useful, licence-clean idea across all four is Keyboard-Tester's hook-thread minimalism (MIT) — keep the `WH_KEYBOARD_LL` callback to capture + PostMessage only and move reconstruction to a pumped message, so the LL proc never risks the hook timeout. Its `ResolveVk` scan-code/extended disambiguation is a secondary MIT-clean borrow.
- **RawInput (WM_INPUT / RIDEV_INPUTSINK) as a more robust alternative/complement:** NONE of these four use RawInput. No prior art here; that question stays open and must be answered elsewhere.
- **(b) Text without keystrokes:** only LumbrJack's device-level capture and Crypto-Clipper's clipboard swap touch this, and both are excluded (kernel / malware). Our `AddClipboardFormatListener` + UIA field-value path remain the sanctioned routes.
- **(c) Low-level hook performance:** Keyboard-Tester's thin-callback pattern is the takeaway; keylogger-rs's 1 Hz polling is a documented anti-pattern.
- **(d) Licence:** Keyboard-Tester MIT (verbatim OK w/ attribution), keylogger-rs MIT (OK but nothing worth taking), LumbrJack GPL-3.0 (pattern-only, do not copy), Crypto-Clipper effectively unusable/malware.
