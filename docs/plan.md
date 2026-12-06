# Offline Docs Editor with Google Drive Sync: Phased Implementation Plan

**Date:** Dec 6, 2026 · **Author:** @Chris  
**Workflow:** Antigravity on Windows (Pre-Code Plan)

---

## Summary and Key Decisions

Build a Windows word processor that edits `.docx` files fully offline and syncs only the files you choose to Google Drive, where Google Docs can still open and edit them. v1 is about **16–22 weeks** of focused work, gated by a **1–2 week Phase 0** that picks the editor engine and proves Drive sync.

| Decision | Choice | Why |
|---|---|---|
| **File format of record** | `.docx` on disk | Opens email attachments and Word files directly; Google Docs edits `.docx` in Drive without converting it (Office editing) |
| **Platform** | Windows 10/11, C# on .NET 10 LTS, WinUI 3 or WPF (decided by Phase 0 engine winner) | Native Fluent/Mica UI, full WebView2 API; WPF acceptable if Syncfusion WPF wins |
| **Editor engine** | Chosen in Phase 0 (**\$0 budget constraint**): `eigenpal/docx-editor` in WebView2, or Syncfusion WPF DOCX Editor (Community Licence) | Fidelity decides it; hidden behind `IDocumentEngine` so it can be swapped |
| **Google access** | `drive.file` scope only, Google Picker, sign-in in the system browser | Non-sensitive scope: basic verification, no annual security assessment |
| **Sync model** | Opt-in per file; stored in Drive as `.docx`; optional one-way "Google Docs copy" | Avoids lossy round-trip conversion |
| **Offline** | The app never needs Google to edit | Google's own offline setting and admin policy don't apply |
| **Servers** | None. Documents and tokens stay on the PC | Simpler, cheaper, easier for Workspace admins to approve |
| **Pricing & Trial** | **\$25 one-time fee**, **7-day free trial**; after expiry, read-only & export remain unlocked | Zero subscription fatigue; users are never locked out of their own files |
| **Distribution** | **Microsoft Store only (MSIX) for v1** | Store handles payments, 7-day trial, MSIX signing, and updates — \$0 signing cert cost |

**Positioning:** LibreOffice, ONLYOFFICE Desktop Editors, and WPS already edit `.docx` offline for free. This product wins only on **selective Google Drive sync**, a **clean Docs-style interface**, and **split view, mini window, and focus mode**.

---

## Product Scope

v1 is a **documents-only editor**. Spreadsheets and presentations each need their own editor engine and come later, if at all.

### v1 Must-Haves
- Create, open, edit, and save `.docx` with no internet connection
- Autosave and crash recovery
- Export: `.docx`, PDF, plain text, Markdown, HTML
- Choose per file which documents sync to Google Drive
- Split view: two documents side by side, draggable or keyboard-moved divider
- Mini window that stays on top while you work in another app, plus "keep window on top"
- Focus mode: hides everything but the page

### v1 Foundations These Need
- Tabs (up to 20, background tabs stay loaded) and a Home page with new document, recent files, and favourites
- Open from Explorer, email attachments, and drag-and-drop (`.docx`, `.rtf`, `.txt`, `.md` file associations)
- Several Google accounts, personal and work
- Light, dark, and system theme; keyboard access and Narrator labels

### v1.1 and Later
- Command palette (`Ctrl+K` or non-conflicting alternative) and editable shortcuts
- Export to `.odt`, `.rtf`, and EPUB
- Side-by-side compare when a sync conflict happens
- Template gallery
- Spreadsheets (`.xlsx`) and presentations (`.pptx`), each after its own engine bake-off
- Text from pictures (Windows OCR) and read aloud (Windows voices)

**Not planned:** real-time co-editing (Google Docs already does it) and automatic two-way editing of native Google Docs files (see *Google Drive Sync*).

---

## Architecture

> **Only the sync engine talks to Google; editing never needs the network.**

```text
On your PC (C#, WinUI 3): works with no internet
┌─────────────────────────────────────────────────────────────────────────┐
│ App shell                                                               │
│ Tabs, Home, split view, mini window, focus mode, export                 │
└─────────────────────────────────────────────────────────────────────────┘
        │                         │                         │
        ▼                         ▼                         ▼
┌─────────────────────┐  ┌─────────────────────┐  ┌───────────────────────┐
│ Editor engine       │  │ Local store         │  │ Sync engine           │
│ IDocumentEngine     │◄►│ .docx in your       │◄►│ opt-in per file       │
│ WebView2 web editor │  │   folders           │  │ offline upload queue  │
│ or native .NET ctrl │  │ SQLite file index   │  │ conflicts keep both   │
└─────────────────────┘  │ last 20 versions    │  └───────────────────────┘
                         └─────────────────────┘         │           │
                                      sign-in, pick files│           │upload, download
                                                         ▼           ▼
                                             ┌──────────────────┐ ┌──────────────────────┐
                                             │ System browser   │ │ Google Drive         │
                                             │ Google sign-in   │ │ drive.file scope only│
                                             │ (loopback) and   │ │ files kept as .docx  │
                                             │ Drive Picker     │ └──────────────────────┘
                                             └──────────────────┘            │
                                                                             │ same .docx file
                                                                             ▼
                                                                  ┌──────────────────────┐
                                                                  │ Google Docs on web   │
                                                                  │ edits synced .docx   │
                                                                  │ without converting   │
                                                                  └──────────────────────┘
```

The shell, editor, and local store work with no connection. The sync engine is the only part that reaches Google, and only for files you switch sync on for.

---

## Editor Engine

The editor engine is the biggest risk and the biggest cost lever, so **Phase 0 runs a bake-off** between the first two options below on real documents. Everything else in the app talks to the engine through one interface (`IDocumentEngine`: load, save, export PDF, print, find/replace, zoom, dirty-state events), so a failed engine can be replaced without rewriting the app.

| Option | Type | Licence and Cost | Assessment |
|---|---|---|---|
| **eigenpal docx-editor** | Web editor bundled in the app, run in WebView2 from local files | Apache-2.0, free for commercial use | Cheapest and runs fully client-side. Young project (2026); one archived fork says it stopped being maintained in June 2026, so check commit activity in Phase 0 |
| **Syncfusion WPF DOCX Editor** | Native .NET control | Free Community Licence under \$1M revenue, 5 or fewer developers, and 10 or fewer employees; paid above that | Mature, Word-style ribbon available. WPF, so the shell would be WPF rather than WinUI 3. Confirm the Community Licence covers the separately sold DOCX Editor SDK |
| **SuperDoc** | Web editor | AGPLv3, or a commercial licence (price on request) | AGPL is unsuitable for a closed commercial app; consider only with a paid licence |
| **TX Text Control for WPF** | Native .NET control | From \$1,649 per developer (Enterprise \$3,398), perpetual | Paid fallback if both free options fail |
| **DevExpress WPF Rich Text Editor** | Native .NET control | Part of a paid DevExpress subscription | Paid fallback |
| **ONLYOFFICE Docs Developer** | Server-based web editors | Commercial, priced per server and connections | Built for servers; too heavy and costly for a desktop app |

### Bake-off Method
1. Collect **40 real `.docx` files**: freelance documents, Word templates, Google Docs exports, and files with tables, images, headers and footers, footnotes, numbered lists, comments, tracked changes, section breaks, and landscape pages.
2. For each engine, load every file, save it, reopen it, and export to PDF.
3. Render each engine's PDF and a LibreOffice reference PDF to images and pixel-diff them; review the worst 10 by eye.
4. Compare document text and styles before and after save with the Open XML SDK to detect silent data loss.
5. Time a 50-page file open and measure typing latency and memory.

**Go criteria:** at least **90%** of files open, at least **85%** judged visually acceptable, **zero text lost** on save, headers and footers editable, 50-page open **under 2 seconds**.

---

## Google Drive Sync

Sync is opt-in per file, never overwrites without keeping a copy, and stores files in Drive as `.docx` so Google Docs can edit them without conversion.

### Sign-In and Permissions
- Sign-in opens the **system browser** with a loopback redirect (`Google.Apis.Auth` for .NET). Google blocks sign-in inside embedded browsers, so never inside WebView2.
- Request only the `drive.file` scope. The app can then create files and open files the user picks with it, but sees nothing else in their Drive. That is what "choose which files sync" needs.
- Open existing Drive files through the **Google Picker for desktop apps**. It opens in the default browser and returns the chosen file IDs to the app; it allows only `drive.file`.
- Refresh tokens are encrypted per account with **Windows DPAPI**. Several accounts can be signed in at once.

### Local State
- Documents live in normal folders the user chooses. A **SQLite index** stores, per file: local path, Drive file ID, account, sync on/off, last-synced SHA-256 hash, last-synced Drive revision ID, and state.
- The **last 20 saved versions** of each file are kept in app data as local version history.

### Sync Rules

| Local changed since last sync | Drive changed since last sync | Action |
|---|---|---|
| No | No | Nothing |
| Yes | No | Upload new version |
| No | Yes | Download and replace; previous local version kept in history |
| Yes | Yes | Conflict: keep both, e.g. `Report (Google copy 2026-12-06).docx`, and show a banner |

- **Push:** 5 seconds after a save, if online. Before uploading, check the file's current Drive revision; if it moved, treat it as a conflict.
- **Pull:** poll Drive's change feed every 60 seconds while online and when the window regains focus.
- **Offline:** pending uploads queue in SQLite and retry with backoff when the connection returns.
- **Status per file:** `Local only`, `Synced`, `Pending`, `Conflict`, `Error`.

### Native Google Docs Files (Created in Google Docs, Not `.docx`)
- v1 opens them as a local `.docx` copy (Drive export). Changes stay local unless the user picks **"Replace the Google Doc with my version"**, which warns that comments and suggestions in the Google Doc will be lost.
- **"Also make a Google Docs copy"** creates a separate converted copy, one way only.
- **Limit to accept:** with `drive.file` the app cannot sync a whole Drive folder it wasn't given. Broader access needs a restricted scope: stricter Google verification, plus an annual third-party security assessment if data ever passes through servers.

---

## Work Accounts and Workspace Admin Controls

An admin who turns off Google's offline mode does not affect this app: editing is local and never touches Google. Admins can only affect sync, through third-party app access controls.

### What Admins Control (`Admin console → Security → Access and data control → API controls`)
- Each third-party app can be set to **Trusted**, **Limited**, **Specific Google data**, or **Blocked**.
- Admins can restrict Drive so only trusted apps get high-risk scopes, while still letting users grant non-high-risk scopes, such as user-selected files, to apps they haven't trusted. `drive.file` is in that non-high-risk group.
- Unconfigured apps can be blocked; users can then request access, which puts the app on the admin's review list.

### What We Do About It
- Use only `drive.file`, so the app passes the most common restriction.
- Complete Google's **OAuth brand verification** early, so the consent screen and Admin console show the app as verified.
- Publish an **admin guide page**: OAuth client ID, the one scope requested, "no servers, all data stays on the device", and the steps to mark the app Trusted.
- In the app, when Google refuses access because of an admin policy, show: *"Your organisation blocks Drive access for this app. Editing still works on this PC."* plus a copy button for the client ID and a link to the admin guide.
- Test against a Workspace test domain with each policy setting during Phase 0 and Phase 5.

---

## Phased Plan with Go/No-Go Checks

Seven phases; no phase starts until the previous phase's exit gate passes. Durations assume one developer working with **Antigravity** and are rough.

| Phase | Weeks | Delivers | Exit Gate |
|---|---|---|---|
| **0. Spikes and decisions** | 1–2 | Engine choice, proven Drive round trip, proven mini window | All three spikes pass; decisions written up |
| **1. Foundation** | 1 | Solution skeleton, CI, packaging | CI green; installer clean |
| **2. Local editor** | 3–4 | Open, edit, save, autosave, recovery, file associations | Corpus round trip and recovery tests pass |
| **3. Workspace UI** | 2–3 | Tabs, Home, split view, mini window, focus mode | UI tests and accessibility scan pass |
| **4. Export** | 1–2 | `.docx`, PDF, `.txt`, Markdown, HTML | Golden-file tests pass |
| **5. Google sync** | 4–5 | Accounts, per-file sync, offline queue, conflicts, Picker | Sync state tests, offline and conflict tests pass |
| **6. Hardening and release** | 2–3 | Verification, Store listing, beta | Store accepted; beta crash-free ≥ 99% |

### Phase 0: Spikes and Decisions
- **Engine bake-off** (see *Editor Engine*) with a small test harness app.
- **Google spike:** create a Google Cloud project and a Desktop OAuth client with `drive.file`; upload a `.docx`; edit it in Google Docs in the browser; pull it back; diff it. Test the desktop Picker callback. Repeat with a Workspace test account under each admin policy.
- **Shell spike:** WinUI 3 window with a `TabView` and two editor panes side by side; switch to the always-on-top compact overlay (mini window) and back; confirm the editor loads from local files with the network adapter disabled.
- **Checks:** bake-off go criteria met; Drive round trip leaves the document text unchanged; mini window stays on top over another app. Write three short decision records (engine, UI framework, sync format) in `docs/adr/`.

### Phase 1: Foundation
- **Build:** solution layout (below), dependency injection, logging (Serilog), settings, SQLite, GitHub Actions on `windows-latest` running build and tests, MSIX packaging with a test signing certificate.
- **Checks:** CI green on every push; MSIX installs, launches, and uninstalls cleanly on a fresh Windows 10 and Windows 11 machine or VM; cold start under 1.5 seconds.

### Phase 2: Local Editor
- **Build:** new, open, save, and save-as for `.docx`; open `.rtf`, `.txt`, and `.md`; autosave every 30 seconds and on window blur to a recovery file; crash recovery on next launch; file associations and drag-and-drop; recent files; find and replace; print; zoom; undo and redo.
- **Checks:** the 40-file corpus round-trips with zero text loss in CI; killing the process mid-edit loses at most 30 seconds of work; double-clicking a `.docx` in Explorer or an email attachment opens it in the app; a 100-page file opens in under 3 seconds.

### Phase 3: Workspace UI
- **Build:** tabs (up to 20, background tabs stay loaded); Home page with new document, favourites, recent files, and a filter; split view with a mouse- and keyboard-movable divider; focus mode; mini window; keep on top; full screen (`F11`); light, dark, and system theme with Mica on Windows 11.
- **Checks:** FlaUI UI tests cover every command and shortcut; Accessibility Insights reports no critical issues; every control has a Narrator label and visible keyboard focus.

### Phase 4: Export
- **Build:** export to `.docx`, PDF, `.txt`, Markdown, and HTML from the toolbar; a panel listing finished exports with "open" and "show in folder".
- **Checks:** golden-file tests for each format; exported `.docx` converts without errors in headless LibreOffice in CI; PDF page count matches the editor's page count.

### Phase 5: Google Sync
- **Build:** sign in to several accounts; per-file sync toggle and Drive folder choice; the sync engine and rules from *Google Drive Sync*; status icons; offline queue; conflict copies; open from Drive via the Picker; "Also make a Google Docs copy"; the admin-blocked message.
- **Checks:** unit tests cover every local/remote state combination against a fake Drive; nightly integration tests run against a dedicated test Google account; offline test: edit 3 files offline, reconnect, all synced within 2 minutes; conflict test keeps both versions with no data loss; revoking the app's access in the Google account shows a clear re-sign-in prompt.

### Phase 6: Hardening and Release
- **Build:** OAuth brand verification; privacy policy and terms; admin guide page; opt-in crash reporting; auto-update; Store listing with pricing or trial; final accessibility and performance pass.
- **Checks:** Windows App Certification Kit passes; Store submission accepted; Google verification approved; a 10-person beta runs two weeks with at least 99% crash-free sessions and no reported data loss.

---

## Antigravity Working Setup

Run **Antigravity** on your Windows PC in the repo folder: WinUI 3 and MSIX builds need Windows. Keep the document model and sync engine in plain .NET libraries so their tests also run anywhere.

### Repository Layout
```text
src/App.WinUI        shell: windows, tabs, split view, mini window
src/Core             document index, settings, export (no UI)
src/Sync             Google auth, Drive client, sync engine (no UI)
src/Editor           the chosen engine behind IDocumentEngine
tests/Core.Tests     xUnit
tests/Sync.Tests     xUnit, fake Drive + nightly integration tests
tests/Ui.Tests       FlaUI
tests/Fidelity       the 40-file corpus and diff tools
docs/adr             decision records
docs/plan.md         this plan
```

### Antigravity Rules (`AGENTS.md` / `.agents/rules/`) Should State
- Build: `dotnet build`. Fast tests: `dotnet test --filter Category!=Integration`. Full tests before closing a phase.
- One task per branch; finish each task by running its checks and committing.
- A phase is done only when every check in its exit gate passes; tag the commit `phase-N`.
- Never commit tokens or test-account passwords; use `dotnet user-secrets` and CI secrets.
- Record any architecture change as a new file in `docs/adr/`.
- Never change sync rules without adding a test for the new case.

### Working Rhythm
- Start each phase in plan mode (`/plan`): ask **Antigravity** to break the phase into tasks of half a day or less.
- Implement one task at a time and run the fast tests after each.
- At the phase's end, ask **Antigravity** to run the full exit-gate checks and report pass or fail per check.
- Add a pre-commit hook that runs `dotnet format --verify-no-changes` and the fast tests.

---

## Risks, Costs and Legal

The two risks that could sink the product are **editor fidelity** and **sync data loss**; both get tested before anything is built on top of them.

| Risk | Impact | Mitigation |
|---|---|---|
| Editor shows documents wrongly | Users' files look broken | Phase 0 bake-off; engine behind an interface; paid engine as fallback |
| Sync loses or overwrites work | Trust gone | Never overwrite without a copy; local version history; tests for every state combination |
| Open-source engine stops being maintained | No bug or security fixes | Pin the version, be ready to fork, budget for a paid engine |
| Google verification slow or policy changes | Sync can't launch | `drive.file` only; start verification in Phase 1 |
| Workspace admins block the app | Work users can't sync | Admin guide; app still edits locally |
| Free suites (LibreOffice, ONLYOFFICE, WPS) | Hard to charge | Lead with Drive sync and the Docs-style workspace; keep the price low |

### Costs to Budget
- **Google Drive API:** no charge at normal usage; `drive.file` needs only basic verification, with no paid security assessment.
- **Editor engine:** £0 for Apache-2.0 or an eligible Syncfusion Community Licence; otherwise from about \$1,649 per developer.
- **Distribution:** Microsoft Store developer account and a code-signing certificate for direct downloads (check current prices).
- **Testing:** Test devices or VMs for Windows 10 and 11, and a Workspace test domain.

### Legal Points *(not legal advice; get a lawyer for the final terms)*
- Keep Google's names and logos out of the app name and icon; describe it as working with Google Drive.
- Follow the Google API Services User Data Policy, including its Limited Use rules, and publish a privacy policy (required for the OAuth consent screen).
- Apache-2.0 components: ship their licence and `NOTICE` files.
- Syncfusion Community Licence: move to a paid licence once the business passes its revenue, developer, or employee limits.

---

### Open Questions & Locked-In Decisions

- [x] **Pricing & trial:** **\$25 one-time fee** with a **7-day free trial** *(locked in)*
- [x] **Post-trial behavior:** **Read-only + export remain enabled** after trial expiry so users are never locked out of their documents *(locked in)*
- [x] **Distribution (v1):** **Microsoft Store only** (MSIX handles Store trial, \$25 purchase, updates, and signing — no code-signing cert or external payment backend needed for v1) *(locked in)*
- [x] **Syncfusion eligibility & WPF:** Qualified for Syncfusion Community Licence; **WPF is acceptable** if Syncfusion wins Phase 0 *(locked in)*
- [x] **Engine budget:** **\$0 hard constraint** for v1 (rules out paid commercial engines like TX Text Control / DevExpress / paid SuperDoc) *(locked in)*
- [x] **Phase 0 `.docx` corpus:** Assemble 30–40 free/public real-world `.docx` samples (Word templates, Google Docs exports, OOXML edge cases) during Phase 0 *(locked in)*
- [x] **Google Cloud & Workspace:** Access to a **Google Workspace** account for policy testing; Google Cloud project + Desktop OAuth client (`drive.file`) will be created in Phase 0 *(locked in)*
- [x] **File associations:** Register `.docx` (plus `.rtf`, `.txt`, `.md`); **offer `.gdoc` association in Settings, off by default** *(locked in)*
- [ ] **Product name & icon** *(deciding later, before Phase 6 Store submission & OAuth brand verification; must not use Google trademarks)*
- [ ] **Spreadsheets & presentations** *(post-v1; no impact on v1 architecture)*

---

## Sources
- Google: Work on Docs, Sheets and Slides offline
- Google: Work with Office files using Office editing
- Google: Choose Drive API scopes
- Google: Restricted scope verification
- Google: OAuth 2.0 for desktop apps
- Google: Google Picker for desktop apps
- Google Workspace Admin: Control which apps access Workspace data
- ToDesktop: Google blocks sign-in in embedded browsers (Electron)
- Microsoft: WebView2 browser extensions API
- eigenpal docx-editor
- Syncfusion WPF DOCX Editor and Community Licence
- SuperDoc
- TX Text Control WPF pricing
- ONLYOFFICE Docs editions
