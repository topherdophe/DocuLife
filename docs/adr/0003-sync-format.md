# ADR-0003: Document Format & Selective Google Drive Sync Strategy

**Status:** Accepted  
**Date:** 2026-12-06  
**Phase:** Phase 0 (Google Drive Sync Spike)

---

## Context
Users want reliable offline editing without Google's finicky Chrome offline extension or Workspace offline policies, while still collaborating on selected files in Google Docs on the web. We also have a hard **\$0 server / \$0 annual security audit** constraint for v1.

## Decision
1. **Format of Record:** Store and edit documents locally as standard **`.docx`** files in the user's normal folders. Synced files are stored in Google Drive as **`.docx`** (`application/vnd.openxmlformats-officedocument.wordprocessingml.document`), which Google Docs edits natively on the web ("Office editing") without lossy conversion.
2. **OAuth Scope & Auth Flow:**
   - Request **only** `https://www.googleapis.com/auth/drive.file` (non-sensitive scope → basic OAuth brand verification, **no annual CASA third-party security assessment**).
   - Authenticate exclusively in the **system default browser** via loopback redirect (`http://127.0.0.1:<ephemeral-port>` using `Google.Apis.Auth`), never inside WebView2.
   - Encrypt per-account refresh tokens locally with **Windows DPAPI** (`ProtectedData`, `DataProtectionScope.CurrentUser`).
   - Open existing Drive files via the **Google Picker for desktop apps** (system browser + local loopback callback).
3. **Sync Rules & Conflict Safety:**
   - **Opt-in per file**, tracked in local SQLite (`local_path`, `drive_file_id`, `account_id`, `sync_enabled`, `last_sha256`, `last_revision_id`, `state`).
   - Keep the **last 20 local saved versions** per file in app data.
   - Never overwrite silently: if both local and Drive changed since last sync, preserve both by saving a conflict copy (`<Name> (Google copy YYYY-MM-DD).docx`) and showing a banner.
   - Native Google Docs files open as a local `.docx` export; pushing back requires explicit user confirmation ("Replace the Google Doc with my version") or creating a one-way "Google Docs copy".
4. **File Associations:** Register `.docx` (plus `.rtf`, `.txt`, `.md`); offer `.gdoc` association in Settings (**off by default**).

## Verification Status (Phase 0)
- **Automated Spike (`GoogleDriveSyncSpike --self-test`):** Passed 100% — verified `drive.file` scope, DPAPI encryption round-trip, ephemeral loopback Picker callback server, 4-state sync matrix, conflict naming, Open XML SDK diffing, and Workspace admin-blocked message.
- **Live Round-Trip (`--live-roundtrip`):** **PASSED** on 2026-12-06 — authenticated via system browser loopback (`drive.file`), uploaded `04_freelance_sow_table.docx` as native `.docx`, edited in Google Docs web Office Editing, downloaded back with 0 text loss (`313/313` chars intact), and reopened cleanly in `@docx-editor.dev/core`.
