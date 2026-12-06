using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DocuLife.Core;
using DocuLife.Core.Export;
using DocuLife.Core.Formats;
using Microsoft.Data.Sqlite;

namespace DocuLife.Core.Tests;

[Trait("Category", "Integration")]
[Trait("Suite", "ExportTools")]
public sealed class ExportToolsVerificationTests : IDisposable
{
    private const string LibreOfficePath = @"C:\Program Files\LibreOffice\program\soffice.exe";

    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public ExportToolsVerificationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_ExportTools_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
    }

    [Fact]
    public async Task LibreOffice_ConvertsExportedGoldenDocxToPdf_AndPyMuPdfExtractsExpectedText()
    {
        Assert.True(File.Exists(LibreOfficePath), $"LibreOffice was not found at '{LibreOfficePath}'.");

        var converter = new OpenXmlDocumentConverter();
        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();
        var exporter = new DocumentExporter(converter, history);

        byte[] sampleBytes = ExportGoldenTests.CreateGoldenSampleDocx();
        string outDir = Path.Combine(_tempRoot, "GoldenPdf");
        string exportedDocx = Path.Combine(outDir, "golden_for_pdf.docx");

        ExportRecord record = await exporter.ExportAsync(
            new ExportRequest(sampleBytes, null, exportedDocx, ExportFormat.Docx, KnownPageCount: 1));
        Assert.Equal("Succeeded", record.Status);

        string pdfPath = ConvertDocxToPdfWithLibreOffice(exportedDocx, outDir);
        Assert.True(File.Exists(pdfPath), $"LibreOffice did not create '{pdfPath}'.");
        Assert.True(new FileInfo(pdfPath).Length > 0);

        (int pageCount, string extractedText) = ExtractPdfPagesAndTextWithPyMuPdf(pdfPath);
        Assert.True(pageCount >= 1, $"Expected >= 1 page, got {pageCount}.");
        Assert.Contains("DocuLife Q4 Specification", extractedText, StringComparison.Ordinal);
        Assert.Contains("Formatting & Security", extractedText, StringComparison.Ordinal);
        Assert.Contains("Local files remain strictly offline.", extractedText, StringComparison.Ordinal);
        Assert.Contains("Cold Start", extractedText, StringComparison.Ordinal);
        Assert.Contains("< 1500 ms", extractedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LibreOffice_ConvertsExportedCorpusSowTableDocxToPdf_AndPyMuPdfExtractsTableContent()
    {
        Assert.True(File.Exists(LibreOfficePath), $"LibreOffice was not found at '{LibreOfficePath}'.");

        string sowPath = LocateCorpusFile("04_freelance_sow_table.docx");
        byte[] sowBytes = await File.ReadAllBytesAsync(sowPath);

        var converter = new OpenXmlDocumentConverter();
        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();
        var exporter = new DocumentExporter(converter, history);

        string outDir = Path.Combine(_tempRoot, "SowPdf");
        string exportedDocx = Path.Combine(outDir, "04_sow_exported.docx");

        ExportRecord record = await exporter.ExportAsync(
            new ExportRequest(sowBytes, sowPath, exportedDocx, ExportFormat.Docx));
        Assert.Equal("Succeeded", record.Status);

        string pdfPath = ConvertDocxToPdfWithLibreOffice(exportedDocx, outDir);
        Assert.True(File.Exists(pdfPath), $"LibreOffice did not create '{pdfPath}'.");
        Assert.True(new FileInfo(pdfPath).Length > 0);

        (int pageCount, string extractedText) = ExtractPdfPagesAndTextWithPyMuPdf(pdfPath);
        string normalized = Regex.Replace(extractedText, @"\s+", " ");
        Assert.True(pageCount >= 1, $"Expected >= 1 page, got {pageCount}.");
        Assert.Contains("Statement of Work", normalized, StringComparison.Ordinal);
        Assert.Contains("Acme Robotics Ltd.", normalized, StringComparison.Ordinal);
        Assert.Contains("Discovery & Wireframes", normalized, StringComparison.Ordinal);
        Assert.Contains("$1,500", normalized, StringComparison.Ordinal);
        Assert.Contains("Design System & Prototype", normalized, StringComparison.Ordinal);
        Assert.Contains("$3,000", normalized, StringComparison.Ordinal);
    }

    private string ConvertDocxToPdfWithLibreOffice(string docxPath, string outputDir)
    {
        string profileDir = Path.Combine(_tempRoot, $"lo_profile_{Guid.NewGuid():N}");
        Directory.CreateDirectory(profileDir);
        string userInstallUri = new Uri(profileDir).AbsoluteUri;

        var psi = new ProcessStartInfo(LibreOfficePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add($"-env:UserInstallation={userInstallUri}");
        psi.ArgumentList.Add("--headless");
        psi.ArgumentList.Add("--norestore");
        psi.ArgumentList.Add("--convert-to");
        psi.ArgumentList.Add("pdf");
        psi.ArgumentList.Add(docxPath);
        psi.ArgumentList.Add("--outdir");
        psi.ArgumentList.Add(outputDir);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start soffice.exe.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        bool exited = process.WaitForExit(60_000);
        if (!exited)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"LibreOffice timed out converting '{docxPath}'.");
        }

        Assert.True(process.ExitCode == 0, $"LibreOffice failed (exit {process.ExitCode}): stdout={stdout}; stderr={stderr}");
        return Path.Combine(outputDir, Path.GetFileNameWithoutExtension(docxPath) + ".pdf");
    }

    private static (int PageCount, string Text) ExtractPdfPagesAndTextWithPyMuPdf(string pdfPath)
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
        bool exited = process.WaitForExit(30_000);
        if (!exited)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Python pymupdf timed out.");
        }

        Assert.True(process.ExitCode == 0, $"Python pymupdf failed (exit {process.ExitCode}): {stderr}");

        using var doc = System.Text.Json.JsonDocument.Parse(stdout);
        int pageCount = doc.RootElement.GetProperty("pages").GetInt32();
        string text = doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
        return (pageCount, text);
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

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
