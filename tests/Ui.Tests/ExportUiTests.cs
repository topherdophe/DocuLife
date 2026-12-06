using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Tools;

namespace DocuLife.Ui.Tests;

[Collection("UiTests")]
[Trait("Category", "Integration")]
[Trait("Suite", "UI")]
public sealed class ExportUiTests
{
    [Fact]
    public void ExportMenu_PdfAndMarkdown_ExportsFilesMatchesEditorPageCount_AndPopulatesExportsPanel()
    {
        string corpusDoc = LocateCorpusFile("09_section_breaks_landscape.docx");
        string outDir = Path.Combine(Path.GetTempPath(), $"DocuLife_ExportUiOut_{Guid.NewGuid():N}");
        Directory.CreateDirectory(outDir);

        string pdfOutPath = Path.Combine(outDir, "exported_section_breaks.pdf");
        string mdOutPath = Path.Combine(outDir, "exported_section_breaks.md");

        try
        {
            using var session = UiTestSession.Launch(initialFilePath: corpusDoc);

            // Wait for WebView2 editor to finish loading the corpus .docx
            AutomationElement statusDoc = session.WaitForById("StatusDocumentText");
            session.WaitUntil(
                () => (statusDoc.Name ?? string.Empty).Contains("09_section_breaks_landscape.docx", StringComparison.OrdinalIgnoreCase),
                "StatusDocumentText should show 09_section_breaks_landscape.docx",
                TimeSpan.FromSeconds(20));

            AutomationElement statusWords = session.WaitForById("StatusWordCountText");
            session.WaitUntil(
                () => !string.Equals(statusWords.Name, "0 words", StringComparison.Ordinal),
                "StatusWordCountText should update after WebView2 loads document",
                TimeSpan.FromSeconds(25));

            AutomationElement statusPage = session.WaitForById("StatusPageText");
            int editorPageCount = ParseTotalPages(statusPage.Name ?? string.Empty);
            Assert.True(editorPageCount >= 2, $"Expected multi-page corpus doc (>= 2 pages), got '{statusPage.Name}'.");

            // 1. Export PDF via ExportPdfButton + SaveFileDialog ("Export Document")
            UiTestSession.InvokeButton(session.WaitForVisibleById("ExportPdfButton"));
            CompleteSaveFileDialog(session, pdfOutPath);

            session.WaitUntil(
                () => File.Exists(pdfOutPath) && new FileInfo(pdfOutPath).Length > 0,
                $"PDF export should create non-empty '{pdfOutPath}'",
                TimeSpan.FromSeconds(25));

            // Verify PDF page count matches WebView2 editor page count via Python pymupdf
            (int pdfPageCount, string pdfText) = ReadPdfWithPyMuPdf(pdfOutPath);
            Assert.Equal(editorPageCount, pdfPageCount);
            Assert.False(string.IsNullOrWhiteSpace(pdfText));

            // 2. Export Markdown via ExportMenuButton -> ExportFormatMenu -> ExportMarkdownMenuItem
            UiTestSession.InvokeButton(session.WaitForVisibleById("ExportMenuButton"));
            AutomationElement mdMenuItem = WaitForProcessElementById(session, "ExportMarkdownMenuItem");
            mdMenuItem.Patterns.Invoke.Pattern.Invoke();

            CompleteSaveFileDialog(session, mdOutPath);

            session.WaitUntil(
                () => File.Exists(mdOutPath) && new FileInfo(mdOutPath).Length > 0,
                $"Markdown export should create non-empty '{mdOutPath}'",
                TimeSpan.FromSeconds(20));
            Assert.False(string.IsNullOrWhiteSpace(File.ReadAllText(mdOutPath, Encoding.UTF8)));

            // 3. Verify ExportsPanel is open and lists both exports with accessible Open / Show in Folder buttons
            session.WaitForVisibleById("ExportsPanel");
            AutomationElement exportsList = session.WaitForVisibleById("ExportsHistoryList");
            session.WaitUntil(
                () => exportsList.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length == 2,
                "ExportsHistoryList should list 2 completed exports",
                TimeSpan.FromSeconds(10));

            List<AutomationElement> openButtons = exportsList
                .FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .Where(b => (b.Properties.AutomationId.ValueOrDefault ?? string.Empty).StartsWith("ExportOpenButton_", StringComparison.Ordinal))
                .ToList();
            List<AutomationElement> showButtons = exportsList
                .FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .Where(b => (b.Properties.AutomationId.ValueOrDefault ?? string.Empty).StartsWith("ExportShowInFolderButton_", StringComparison.Ordinal))
                .ToList();

            Assert.Equal(2, openButtons.Count);
            Assert.Equal(2, showButtons.Count);

            foreach (AutomationElement btn in openButtons)
            {
                Assert.True(btn.Properties.IsEnabled.ValueOrDefault);
                Assert.Equal("Open Exported File", btn.Properties.Name.ValueOrDefault);
                Assert.True(btn.Properties.IsKeyboardFocusable.ValueOrDefault);
            }

            foreach (AutomationElement btn in showButtons)
            {
                Assert.True(btn.Properties.IsEnabled.ValueOrDefault);
                Assert.Equal("Show Exported File in Folder", btn.Properties.Name.ValueOrDefault);
                Assert.True(btn.Properties.IsKeyboardFocusable.ValueOrDefault);
            }

            // Audit ExportsPanel header buttons
            AutomationElement clearBtn = session.WaitForVisibleById("ExportsPanelClearButton");
            AutomationElement closeBtn = session.WaitForVisibleById("ExportsPanelCloseButton");
            Assert.False(string.IsNullOrWhiteSpace(clearBtn.Properties.Name.ValueOrDefault));
            Assert.True(clearBtn.Properties.IsKeyboardFocusable.ValueOrDefault);
            Assert.False(string.IsNullOrWhiteSpace(closeBtn.Properties.Name.ValueOrDefault));
            Assert.True(closeBtn.Properties.IsKeyboardFocusable.ValueOrDefault);

            // 4. Clear history -> ExportsPanelEmptyText visible
            UiTestSession.InvokeButton(clearBtn);
            session.WaitForVisibleById("ExportsPanelEmptyText");
            session.WaitUntil(
                () => exportsList.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem)).Length == 0,
                "ExportsHistoryList should have 0 items after Clear");

            // 5. Close ExportsPanel -> collapses panel
            UiTestSession.InvokeButton(closeBtn);
            session.WaitUntilCollapsedOrMissing("ExportsPanelCloseButton");
        }
        finally
        {
            if (Directory.Exists(outDir))
            {
                Directory.Delete(outDir, recursive: true);
            }
        }
    }

    private static void CompleteSaveFileDialog(UiTestSession session, string targetPath)
    {
        Window? saveDialog = Retry.WhileNull(
            () =>
            {
                Window? modal = session.MainWindow.ModalWindows.FirstOrDefault(w =>
                    string.Equals(w.Title, "Export Document", StringComparison.Ordinal));
                if (modal is not null)
                {
                    return modal;
                }

                AutomationElement[] topWins = session.Automation.GetDesktop().FindAllChildren(cf =>
                    cf.ByControlType(ControlType.Window).And(cf.ByProcessId(session.Application.ProcessId)));
                foreach (AutomationElement win in topWins)
                {
                    if (string.Equals(win.Properties.Name.ValueOrDefault, "Export Document", StringComparison.Ordinal))
                    {
                        return win.AsWindow();
                    }
                }

                return null;
            },
            TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(100)).Result;

        if (saveDialog is null)
        {
            throw new TimeoutException("SaveFileDialog ('Export Document') did not appear within 15 seconds.");
        }

        AutomationElement? fileNameEdit = Retry.WhileNull(
            () => saveDialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit).And(cf.ByName("File name:")))
                  ?? saveDialog.FindFirstDescendant(cf => cf.ByAutomationId("1001").And(cf.ByControlType(ControlType.Edit))),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100)).Result;

        if (fileNameEdit is null)
        {
            throw new TimeoutException("Could not find 'File name:' edit box inside SaveFileDialog.");
        }

        fileNameEdit.AsTextBox().Text = targetPath;

        AutomationElement? saveBtn = saveDialog.FindFirstDescendant(cf =>
                cf.ByAutomationId("1").And(cf.ByControlType(ControlType.Button)))
            ?? saveDialog.FindFirstDescendant(cf =>
                cf.ByControlType(ControlType.Button).And(cf.ByName("Save")));

        if (saveBtn is null)
        {
            throw new TimeoutException("Could not find 'Save' button inside SaveFileDialog.");
        }

        saveBtn.AsButton().Invoke();
    }

    private static AutomationElement WaitForProcessElementById(UiTestSession session, string automationId)
    {
        AutomationElement? found = Retry.WhileNull(
            () =>
            {
                AutomationElement? inMain = session.TryFindById(automationId);
                if (inMain is not null)
                {
                    return inMain;
                }

                return session.Automation.GetDesktop().FindFirstDescendant(cf =>
                    cf.ByProcessId(session.Application.ProcessId).And(cf.ByAutomationId(automationId)));
            },
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100)).Result;

        return found ?? throw new TimeoutException($"Timed out waiting for process element '{automationId}'.");
    }

    private static int ParseTotalPages(string statusPageText)
    {
        Match m = Regex.Match(statusPageText, @"Page\s+\d+\s+of\s+(\d+)", RegexOptions.IgnoreCase);
        Assert.True(m.Success, $"Unexpected StatusPageText format: '{statusPageText}'");
        return int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static (int PageCount, string Text) ReadPdfWithPyMuPdf(string pdfPath)
    {
        string script =
            "import json, sys, pymupdf; " +
            "doc = pymupdf.open(sys.argv[1]); " +
            "pages = [p.get_text('text') for p in doc]; " +
            "print(json.dumps({'pages': len(doc), 'text': '\\n'.join(pages)}))";

        var psi = new ProcessStartInfo("python")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(pdfPath);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start python.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30_000), "Python pymupdf timed out.");
        Assert.True(process.ExitCode == 0, $"Python pymupdf failed (exit {process.ExitCode}): {stderr}");

        using var json = System.Text.Json.JsonDocument.Parse(stdout);
        return (
            json.RootElement.GetProperty("pages").GetInt32(),
            json.RootElement.GetProperty("text").GetString() ?? string.Empty);
    }

    private static string LocateCorpusFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "tests", "Fidelity", "corpus", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate corpus file '{fileName}' from '{AppContext.BaseDirectory}'.");
    }
}
