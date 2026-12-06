# ADR-0001: Editor Engine Selection (`@docx-editor.dev/core` + `@docx-editor.dev/react`)

**Status:** Accepted  
**Date:** 2026-12-06  
**Phase:** Phase 0 (Engine Bake-off)

---

## Context
We need a **\$0-cost** `.docx` editor engine for v1 that edits `.docx` files completely offline with high visual fidelity, Google Docs-like cleanliness, zero silent data loss, editable headers/footers, and fast open times (< 2 seconds for a 50-page document).

In Phase 0, we ran a head-to-head bake-off across a **40-file `.docx` corpus** (business letters, SOW tables, merged cells, nested tables, embedded PNGs, headers/footers with page numbers, different first-page headers, landscape section breaks, multi-column layouts, footnotes, comments, tracked changes `w:ins`/`w:del`, Unicode/CJK, and a 50-page stress benchmark) comparing the two \$0 contenders:
1. **`@docx-editor.dev/core` & `@docx-editor.dev/react` v2.43.0** (the active renamed successor to `@eigenpal/docx-editor-core`, published Dec 3, 2026, **Apache-2.0**) bundled locally inside WebView2.
2. **`Syncfusion.SfRichTextBoxAdv.WPF` v35.2.15** (native WPF control under Syncfusion Community Licence).

## Measured Bake-off Results

| Metric / Go Criterion | `@docx-editor.dev` v2.43.0 (Apache-2.0) | Syncfusion `SfRichTextBoxAdv` 35.2.15 | Go Criterion |
|---|---|---|---|
| **Files Opened / Saved / Reopened** | **40 / 40 (100%)** | **40 / 40 (100%)** | ≥ 90% |
| **Zero Text Loss (Open XML SDK)** | **40 / 40 (100%)** | **38 / 40** (lost/mangled `w:ins` text) | **Zero text lost** |
| **Headers & Footers Preserved** | **4/4 headers, 2/2 footers** | **4/4 headers, 2/2 footers** | Editable |
| **Tables / Media / Landscape** | **10/10, 4/4, 1/1** | **10/10, 4/4, 1/1** | Preserved |
| **Footnotes Preserved (`word/footnotes.xml`)** | **2 / 2 (100%)** | **0 / 2 (silently dropped!)** | No silent loss |
| **Tracked Changes Preserved (`w:ins`/`w:del`)** | **2 / 2 (100%)** | **0 / 2 (silently flattened!)** | No silent loss |
| **Comments Preserved (`word/comments.xml`)** | **2 / 2 (100%)** | **2 / 2 (100%)** | Preserved |
| **50-Page Document Open Time** | **47.1 ms** | **1,315.9 ms** | **< 2,000 ms** |
| **Visual UI Fit** | Native Google Docs-like toolbar, rulers, outline | Traditional Word ribbon | Clean Docs-style UI |
| **Licence & Cost** | **Apache-2.0 forever (\$0, no revenue cap)** | Community Licence (<\$1M rev, ≤5 devs) | \$0 for v1 |

## Decision
Select **`@docx-editor.dev/core` + `@docx-editor.dev/react` (v2.43.0, Apache-2.0)** hosted inside **WebView2** from local bundled assets, abstracted behind our `IDocumentEngine` interface.

## Consequences & Mitigations
- **Zero silent data loss:** `@docx-editor.dev/core` preserves unmodeled OOXML parts (footnotes, comments, tracked changes) losslessly on save—even without purchasing the commercial `@docx-editor.dev/pro` review UI package.
- **PDF export under \$0 budget:** `@docx-editor.dev/docx-to-pdf` is commercial (`LicenseRef-EigenPal-Pro-Evaluation-1.0`), so v1 will use **`CoreWebView2.PrintToPdfAsync`** paired with `@docx-editor.dev/core`'s `runChromePrint` / `@media print` stylesheet (proven in the Phase 0 Shell Spike at 95 KB PDF output with \$0 cost).
- **Markdown export:** `@docx-editor.dev/docx-to-markdown` is **Apache-2.0** and can be used directly in Phase 4.
- **Maintenance risk:** Pin package versions in `package-lock.json`, ship Apache-2.0 `LICENSE` and `NOTICE` files, and keep all host interactions behind `IDocumentEngine` so the engine remains swappable.
