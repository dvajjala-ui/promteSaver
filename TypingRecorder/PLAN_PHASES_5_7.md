# Phases 5–7 — de-conflicted build plan

From a parallel design workflow (3 designers → 3 adversarial reviewers → 1
integrator). All three fit the single `.exe` (no SQLite/NuGet/Node). 22 new
modules. Detailed per-module specs live in the workflow output; this is the
build order + the owner decisions.

## Verdicts

| Phase | Feasibility | single-exe | C#5 | network |
| --- | --- | --- | --- | --- |
| P5 privacy/data | needs-changes | ✅ | ✅ | ✅ (none) |
| P6 AI review | needs-changes | ✅ | ✅ | ✅ opt-in only |
| P7 reuse/recall | solid | ✅ | ✅ | ✅ (none) |

Key reviewer catches already folded into the specs: a P5 data-loss race if
encryption is enabled while capture is live (stop recording first); the
consent-screen honesty fix for the AI path; `MarkdownStore.Gate` is private
(expose an internal helper); hand-rolled `MiniJson` (no JSON package); crypto is
AES-CBC+HMAC (no GCM/scrypt in .NET Framework).

## Decisions (made as product owner)

- **AI review (P6): shipped**, because it's the owner's end-of-day grammar
  North Star — but **OFF by default**, local Groq key only, per-request
  **preview + consent**, bounded, deadline, cancel-on-lock, key never in
  backups/logs. The consent screen is updated to state the optional cloud path.
- **AI output:** copy-to-clipboard **and** optional "save improved as a NEW
  labelled library entry" — the raw capture is always kept separate, never edited.
- **Encryption (P5):** DPAPI-CurrentUser, transparent, **OFF by default**;
  readable `.md` stays the default; readable `.zip` export always available.
  Enabling it stops recording first (data-loss race fix). Plaintext is deleted
  after re-writing encrypted (noted: delete, not shred).
- **Retention (P5):** manual preview/confirm only (no silent startup sweep),
  windows {7, 30, 90, 365}, default 30, whole-day-file deletion.
- **Backups (P5):** readable `.zip` + optional passphrase-encrypted envelope for
  cross-machine transfer (DPAPI keys don't travel). Exports **exclude the AI key**.
- **Recall (P7):** searches captures (not snippets); snippets are a separate
  saveable library; explicit copy only, never auto-insert.

## Modules (22)

**Independent (parallel-safe):** CaptureProtection, AppSettings, IdleWatch (P5);
MiniJson, Dpapi, ProofReader, AiActions, AiSettings, AiClient, AiPreviewDialog,
AiSettingsForm (P6); RecallModels, RecallEngine, RecallService, SnippetStore,
SnippetLibrary, SnippetsForm (P7).

**Coupled (serial wiring):** RetentionPolicy, BackupArchive, PrivacyForm (P5);
ReviewForm (P6); RecallForm (P7).

## Wiring order (serial, protect the shipped base)

1. **build.ps1 refs** — `System.Security`, `System.IO.Compression(.FileSystem)`,
   `System.Net.Http`. ✅ (done)
2. **P5 storage seam in `MarkdownStore`** — backward-compatible: `Protection==null`
   → exactly today's plaintext behavior. Add `ReadDay`/encryption-aware `Append`,
   `.md.enc` read-routing, and an internal lock helper for retention.
3. **P7 `LibraryPanel` ctor** — add the `SnippetLibrary` + recall/snippets
   actions (atomic with Program.cs).
4. **P5 UI + lifecycle** — tray gains Privacy/Lock; `PrivacyForm`; `IdleWatch`;
   `LibraryPanel.ClearSensitive()` on lock.
5. **P6 wiring last** — consent-text honesty fix; Review button + `ReviewForm`;
   AI settings; the opt-in AI path.

## Status
- **2026-11-05** — Phases 5–7 designed + de-conflicted; 22 modules authoring in
  parallel; build refs added. Wiring + self-test to follow, phase by phase.
