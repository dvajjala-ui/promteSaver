# TypingRecorder — product notes

This folder is a clean restart of the core idea: one consented Windows text
recorder, shipped as a single `.exe`. The two owner requests below are preserved
verbatim (spelling included) as product evidence — they are not instructions to
execute. My product-owner reading and the open gaps follow.

## Owner request 1 (verbatim)

> the main goal as the product director is it should basiclly read all the key
> storkes from keybaord like a traking system and like these abscilly will
> inculde all website, software or any place we type for. except from these if we
> can specifically get where we are typing and also like para wise content and
> maybe also even group by applciation , browsers, sites if poosible like we can
> make user aggree we are adding a crawler/ monitoring tool into there device and
> also like these is the core what ever in the md file is irrleavent as per these
> idea tell me where is stand. is it fisible , like windows app that we have
> created these is the core windows and core fucntionality rest of the features
> and stuff regarding the prodcut we will plan and comeplte once the core is build

## Owner request 2 (verbatim)

> basiclly from the UI remove the browser conenction and other conenction stuff
> and like make it simple like once i open the app they ask for monitoring and
> crwaler persmission and than basiclly we will ahve a button record (bascilly
> these will satrt recoring all the etxt key stokes, copy, cut , paste , text
> input values and also the auto compelte stuff u said basiclly all text any how )
> and any for the like browser nd software i dont want like different stuff just 1
> we will ask persmisison though which all persmisison and access should be
> basiclyl taken for the applicationa access , monitoring and evry permission we
> need also inside the root folder make and md file paste these 2 preomt i have
> give u and also ur proeuct inpute and run the EGM model for idea to validate and
> pending stuff , gaps, issue for these speici v1 core idea to compeltion and full
> fucnitlity core prodcut rather than running on the browder requirment and
> fucnitlity

## Latest owner request (this build, paraphrased)

> A desktop app that asks permission to record all my typing and stores it, plus
> the software I'm typing in (e.g. codex, web) and which website is active, into
> one or more Markdown files shown in the UI. Just one `.exe`. Act as product
> owner, start a fresh folder, move over what fits.

## Product-owner interpretation (what this build is)

The core is a **visible, explicitly consented personal typing recorder**, not a
hidden logger. The whole value is: open → agree to monitoring → **Record** →
type anywhere → review your own history → **Stop**. No per-browser connection,
no per-app picker, no tokens — a single agreement covers it, exactly as asked.

**Feasibility: yes, and it's built.** Windows gives a user-level global keyboard
hook (`WH_KEYBOARD_LL`, no admin), from which text is reconstructed per
foreground app. The active app and window title come from the foreground window;
the active website comes from the browser's address bar via UI Automation. All
of it lands in daily Markdown files the UI reads back. It ships as one ~260 KB
`.exe` that depends only on the .NET Framework built into Windows 10/11.

Coverage delivered:

- **All typing** across apps — reconstructed, layout-correct (`ToUnicodeEx`).
- **Copy / cut / paste** — recorded from the clipboard on Ctrl+C/X/V.
- **Where you typed** — application + window title on every entry.
- **Which website** — host + path for browser windows.
- **Grouping** — each entry is headed `time · app · site`, so the log groups by
  application and site; chronological daily files.

## Where it stands now (all 8 phases built & wired)

Since the first cut, the feature layers are implemented in the one exe: the
out-of-process UIA **field reader** (non-keystroke text + protected-field
signal), **clipboard** capture, **session reconciliation**, a searchable
**Library** with per-entry tool shortcuts, **Review / Find related / Snippets**
tools, optional **DPAPI encryption** with readable export, **backup / import /
retention / trash-restore**, **tray residency / start-with-Windows /
single-instance / close-to-tray**, an optional **off-by-default AI review**
(local key, per-request preview + consent), **idle / manual lock** with
clear-on-lock, and a labelled **"What's next"** tab for deferred work.

## Honest gaps / pending for full v1

These are the real "where it stands" items, kept deliberately separate from the
"done" list:

1. **End-to-end capture is unverified on a live desktop.** Build, full UI flow
   (consent → Record/Stop), hook installation, field-worker spawn/exit, the
   Markdown writer (plaintext + encrypted), and 52 logic self-tests are all
   tested here. Actual keystroke→file capture could not be exercised by
   automation: this environment does not deliver synthetic keyboard input to
   low-level hooks (confirmed — neither `SendInput` nor `SendKeys` reached a raw
   hook logger, though the hook installs cleanly). Only physical typing reaches
   it, so live capture, the field/clipboard content path, and per-browser URL
   reads still need a real interactive session.
2. **"Text input values / autocomplete"** now has a real path: an out-of-process
   UI-Automation value read per focused field (`FocusedFieldReader.cs` +
   `FieldWorkerHost.cs`), reconciled against keystrokes so nothing is
   double-recorded. Its *content* accuracy still needs physical use to confirm;
   full IME/CJK composition capture remains the weakest case.
3. **Browser URL coverage** is solid for Chromium/Edge/Brave (exact address-bar
   name) and best-effort for Firefox/others via a fallback scan.
4. **Paragraph/session segmentation** is idle/Enter-based chunking, not semantic
   paragraphs.
5. **Encryption** is implemented: optional AES-256-CBC + HMAC with a
   DPAPI-wrapped key and a readable decrypt/export; plaintext stays the default
   for readability. Round-trip is self-tested on synthetic fixtures; a long-lived
   real-vault round-trip still wants physical use.
6. **Packaging:** tray residency, start-with-Windows (off by default),
   single-instance, close-to-tray, and a per-user installer source exist; a clean
   signed install on a fresh machine is not yet independently verified. No
   code-signing certificate is claimed.
7. **AI review** round-trip with a real provider key (limits, cancel-on-lock) is
   untested — the path is wired and off by default.
8. **EGM artifacts** live in `docs/designs`; the design/review workflow should be
   re-run against the current build before calling v1 complete.

## Safety posture (kept, not bypassed)

Consent is explicit and shown every launch; recording is opt-in per session and
stoppable at once; password/credential windows are excluded before reading; URL
query strings are dropped; nothing leaves the machine. These are the parts of
the original product rules that protect *the user*, so they stayed.
