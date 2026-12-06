# ADR-0002: UI Framework Selection (.NET 10 WPF with Fluent Theme + WebView2)

**Status:** Accepted  
**Date:** 2026-12-06  
**Phase:** Phase 0 (Shell Spike)

---

## Context
The initial plan proposed WinUI 3 (Windows App SDK) on .NET 10 LTS, with WPF noted as an acceptable alternative. During the Phase 0 Shell Spike, we tested both WinUI 3 (`Microsoft.WindowsAppSDK 1.7`) and WPF (`net10.0-windows`) on this Windows development machine.

## Empirical Findings
1. **WinUI 3 CLI Build Blocker:** Running `dotnet build` on a WinUI 3 project with `.NET 10 SDK` + VS 2022 BuildTools failed in `MrtCore.PriGen.targets` (`MSB4062: Microsoft.Build.Packaging.Pri.Tasks.dll` missing — requires full Visual Studio IDE MSIX workload rather than standalone `dotnet` CLI).
2. **WPF (.NET 10 LTS) + WebView2 Passed Every Exit Gate:**
   - Built in **7.21 seconds** with **0 warnings, 0 errors** using plain `dotnet build` (clean local + GitHub Actions CI experience).
   - Native Windows 11 **Fluent UI (`ThemeMode="System"` / Light / Dark)** is built directly into .NET 10 WPF.
   - Hosts **`Microsoft.Web.WebView2`** natively with `SetVirtualHostNameToFolderMapping("app.local", ...)` for 100% offline local bundle loading (`BlockedExternalRequests = 0`) and `CoreWebView2.PrintToPdfAsync` for \$0 PDF export.
   - Verified multi-tab `TabControl`, mouse + keyboard-accessible `GridSplitter` split view, Focus Mode, and **Always-on-Top Mini Window** (`Topmost = true` + compact window bounds save/restore).
   - Supports **Microsoft Store MSIX packaging** cleanly for v1 distribution.

## Decision
Use **C# on .NET 10 LTS with WPF (`ThemeMode="System"` Fluent styling) + `Microsoft.Web.WebView2`** for the desktop shell (`src/App.Wpf`). Keep `src/Core` and `src/Sync` in plain UI-free .NET 10 class libraries.

## Consequences
- Fast, reliable `dotnet build` and `dotnet test` workflow both locally with Antigravity and in GitHub Actions (`windows-latest`).
- Full Windows 10 and Windows 11 compatibility with native Fluent theming and Narrator/UI Automation support (testable with FlaUI in Phase 3).
- No dependency on heavy Visual Studio IDE workloads to compile or run automated tests.
