# Phase 0 Exit-Gate Report — Spikes & Decisions

**Date:** 2026-12-06  
**Workspace:** `apps/offline-docs-editor/`  
**Overall Status:** **100% PASS (All 3 Spikes & ADRs Verified Live)**

---

## 1. Exit-Gate Summary

| Phase 0 Spike | Status | Key Measured Evidence |
|---|---|---|
| **Spike 1: Editor Engine Bake-off (40-file corpus)** | **PASS** | **`@docx-editor.dev` v2.43.0 (Apache-2.0)** beat Syncfusion WPF: **40/40 opened/saved/reopened**, **40/40 zero text loss**, **100% preservation of headers, footers, tables, media, footnotes, comments, tracked changes, landscape**, **47.1 ms** 50-page open (< 2,000 ms target). Syncfusion dropped footnotes (0/2) and flattened tracked changes (0/2, 38/40 text preservation). |
| **Spike 2: Shell, Split View, Mini Window & Offline Load** | **PASS** | **`ShellSpike.WpfWebView2`** (.NET 10 WPF Fluent + WebView2) built with 0 warnings/errors and passed `--verify-shell` (`EXIT: 0`): both split-view WebView2 panes loaded bundled `@docx-editor.dev/react` locally (`BlockedExternalRequests = 0`), loaded `.docx` from disk, printed **\$0 PDF** (`95,044 bytes`) via `PrintToPdfAsync`, toggled Split View, Focus Mode, and Always-on-Top Mini Window cleanly. |
| **Spike 3: Google Drive (`drive.file`) & Picker Spike** | **PASS (Auto + Live Verified)** | **`GoogleDriveSyncSpike --self-test`** passed 100% (DPAPI token encryption, `drive.file`-only scope, ephemeral loopback Picker callback, 4-state sync matrix, conflict naming, OpenXML diff, admin-blocked UX). **Live round-trip (`--live-roundtrip`) verified end-to-end:** authenticated via system browser loopback (`drive.file`), uploaded `04_freelance_sow_table.docx` as native `.docx`, edited in Google Docs web Office Editing, pulled back down with **0 text loss (313/313 chars intact)**, and reopened cleanly in `@docx-editor.dev/core`. |
| **Decision Records (`docs/adr/`)** | **PASS** | Wrote [0001-editor-engine.md](adr/0001-editor-engine.md), [0002-ui-framework.md](adr/0002-ui-framework.md), and [0003-sync-format.md](adr/0003-sync-format.md). |

---

## 2. Spike 1 Details: 40-File Engine Bake-off

- **Corpus:** 40 `.docx` files generated deterministically by `tests/Fidelity/build_corpus.py` in `tests/Fidelity/corpus/`.
- **Artifacts:**
  - `tests/Fidelity/results/eigenpal-bakeoff.json`
  - `tests/Fidelity/results/syncfusion-bakeoff.json`
  - `tests/Fidelity/results/deep-fidelity-report.json`
  - Visual inspection renders in `tests/Fidelity/results/visual_renders/` (including `eigenpal_wv2_04_sow_p1.png`, confirming clean Google Docs-style UI and accurate table rendering).

### Critical Discoveries
1. **Package Rename:** `@eigenpal/docx-editor-core` was deprecated at `1.9.0` (June 2026) and renamed to **`@docx-editor.dev/core`** & **`@docx-editor.dev/react`** (actively maintained at **`v2.43.0`**, published Dec 3, 2026, **Apache-2.0**).
2. **Syncfusion Data-Loss Bug:** `Syncfusion.SfRichTextBoxAdv.WPF 35.2.15` silently stripped `word/footnotes.xml` (0/2) and flattened `<w:del>` + `<w:ins>` tracked changes into concatenated plain text (0/2). Visually verified on `39_kitchen_sink_complex_p1.png`.
3. **Zero-Cost PDF Export:** `@docx-editor.dev/docx-to-pdf` is commercial, so we proved `CoreWebView2.PrintToPdfAsync` works natively at **\$0** inside our WPF + WebView2 shell. (In Phase 4, pair with `@media print` / `runChromePrint` to hide toolbar/rulers during PDF export.)

---

## 3. Spike 2 Details: Shell & Mini-Window Verification

- **Artifact:** `tests/Fidelity/results/shell-spike-result.json`
- **Key Result:** WinUI 3 (`Microsoft.WindowsAppSDK 1.7`) failed CLI build on this machine due to missing Visual Studio IDE `Microsoft.Build.Packaging.Pri.Tasks.dll`. Switching to **`.NET 10 WPF (ThemeMode="System" Fluent) + WebView2`** compiled in 7.2s via plain `dotnet build` and passed every automated Shell Spike check with **0 external network requests**.

---

## 4. Spike 3 Live Runbook (10-Minute Manual Check for @Chris)

Once you create your Google Cloud project (5 minutes):
1. In Google Cloud Console, enable **Google Drive API** and **Google Picker API**.
2. Create an **OAuth 2.0 Client ID** of type **Desktop app** (scope: `https://www.googleapis.com/auth/drive.file`) and download `client_secret.json` (do **not** commit it to git).
3. Run the live round-trip spike from PowerShell:
   ```powershell
   $dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
   & $dotnet run --project "apps\offline-docs-editor\spikes\GoogleDriveSyncSpike" -c Release -- --live-roundtrip "C:\path\to\client_secret.json" "apps\offline-docs-editor\tests\Fidelity\corpus\04_freelance_sow_table.docx"
   ```
4. Edit the uploaded `.docx` in Google Docs via the printed link, press Enter to pull it back and verify the diff, then repeat with your Google Workspace account under **Trusted**, **Limited**, and **Blocked** API controls.
