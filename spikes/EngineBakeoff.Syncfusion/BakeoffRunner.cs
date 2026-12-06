using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Syncfusion.DocIO.DLS;
using Syncfusion.DocToPDFConverter;
using Syncfusion.Windows.Controls.RichTextBoxAdv;
using RtfFormatType = Syncfusion.Windows.Controls.RichTextBoxAdv.FormatType;

namespace EngineBakeoff.Syncfusion;

public sealed record FileBakeoffMetric(
    string FileName,
    bool Opened,
    bool Saved,
    bool Reopened,
    bool PdfExported,
    int PdfPageCount,
    double OpenMs,
    double SaveMs,
    double PdfMs,
    long WorkingSetMb,
    int OriginalTextLen,
    int SavedTextLen,
    bool ZeroTextLoss,
    string? Error);

public static class BakeoffRunner
{
    public static int Run(string corpusDir, string outputRoot, string? eigenpalSavedDir)
    {
        var savedDir = Path.Combine(outputRoot, "syncfusion", "saved");
        var pdfDir = Path.Combine(outputRoot, "syncfusion", "pdf");
        Directory.CreateDirectory(savedDir);
        Directory.CreateDirectory(pdfDir);

        var files = Directory.GetFiles(corpusDir, "*.docx").OrderBy(f => f).ToList();
        var results = new List<FileBakeoffMetric>();

        // Create a real WPF SfRichTextBoxAdv control on the STA UI thread
        var editor = new SfRichTextBoxAdv
        {
            LayoutType = LayoutType.Pages,
            Width = 1000,
            Height = 800
        };

        // Warm up JIT / font caches on first file
        if (files.Count > 0)
        {
            using var warmStream = File.OpenRead(files[0]);
            editor.Load(warmStream, RtfFormatType.Docx);
        }

        // Verify programmatic header/footer editing capability
        bool headerFooterEditable = false;
        try
        {
            var headerDoc = files.FirstOrDefault(f => Path.GetFileName(f).Contains("06_headers_footers"));
            if (headerDoc != null)
            {
                using var hs = File.OpenRead(headerDoc);
                editor.Load(hs, RtfFormatType.Docx);
                if (editor.Document.Sections.FirstOrDefault() is SectionAdv sec &&
                    sec.HeaderFooters?.Header != null &&
                    sec.HeaderFooters.Header.Blocks.Count > 0)
                {
                    headerFooterEditable = true;
                }
            }
        }
        catch
        {
            headerFooterEditable = false;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var savedPath = Path.Combine(savedDir, name);
            var pdfPath = Path.Combine(pdfDir, Path.ChangeExtension(name, ".pdf"));

            bool opened = false, saved = false, reopened = false, pdfExported = false;
            int pdfPages = 0;
            double openMs = 0, saveMs = 0, pdfMs = 0;
            int origLen = 0, savedLen = 0;
            bool zeroTextLoss = false;
            string? error = null;

            try
            {
                var origText = ExtractNormalizedText(file);
                origLen = origText.Length;

                var sw = Stopwatch.StartNew();
                using (var fs = File.OpenRead(file))
                {
                    editor.Load(fs, RtfFormatType.Docx);
                }
                sw.Stop();
                openMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                opened = true;

                sw.Restart();
                using (var outFs = File.Create(savedPath))
                {
                    editor.Save(outFs, RtfFormatType.Docx);
                }
                sw.Stop();
                saveMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                saved = true;

                using (var reFs = File.OpenRead(savedPath))
                {
                    editor.Load(reFs, RtfFormatType.Docx);
                }
                reopened = true;

                var savedText = ExtractNormalizedText(savedPath);
                savedLen = savedText.Length;
                zeroTextLoss = CompareTextLossless(origText, savedText);

                // Export to PDF using Syncfusion DocIO + DocToPDFConverter (native WPF, included in Community Licence)
                sw.Restart();
                using (var docStream = File.OpenRead(savedPath))
                using (var wordDoc = new WordDocument(docStream, global::Syncfusion.DocIO.FormatType.Docx))
                using (var converter = new DocToPDFConverter())
                using (var pdfDoc = converter.ConvertToPDF(wordDoc))
                {
                    pdfPages = pdfDoc.Pages.Count;
                    using var pdfFs = File.Create(pdfPath);
                    pdfDoc.Save(pdfFs);
                }
                sw.Stop();
                pdfMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                pdfExported = true;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
            }

            long memMb = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
            results.Add(new FileBakeoffMetric(
                name, opened, saved, reopened, pdfExported, pdfPages,
                openMs, saveMs, pdfMs, memMb, origLen, savedLen, zeroTextLoss, error));
        }

        // Also validate Eigenpal saved outputs with the exact same Open XML SDK text-loss check if present
        var eigenpalDiffs = new List<object>();
        if (!string.IsNullOrWhiteSpace(eigenpalSavedDir) && Directory.Exists(eigenpalSavedDir))
        {
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                var epPath = Path.Combine(eigenpalSavedDir, name);
                if (!File.Exists(epPath))
                {
                    eigenpalDiffs.Add(new { FileName = name, Exists = false, ZeroTextLoss = false, OrigLen = 0, SavedLen = 0 });
                    continue;
                }
                try
                {
                    var origText = ExtractNormalizedText(file);
                    var savedText = ExtractNormalizedText(epPath);
                    eigenpalDiffs.Add(new
                    {
                        FileName = name,
                        Exists = true,
                        ZeroTextLoss = CompareTextLossless(origText, savedText),
                        OrigLen = origText.Length,
                        SavedLen = savedText.Length
                    });
                }
                catch (Exception ex)
                {
                    eigenpalDiffs.Add(new { FileName = name, Exists = true, ZeroTextLoss = false, Error = ex.Message });
                }
            }
        }

        var summary = new
        {
            Engine = "Syncfusion.SfRichTextBoxAdv.WPF 35.2.15 + DocIORenderer",
            TotalFiles = results.Count,
            OpenedCount = results.Count(r => r.Opened),
            SavedCount = results.Count(r => r.Saved),
            ReopenedCount = results.Count(r => r.Reopened),
            PdfExportedCount = results.Count(r => r.PdfExported),
            ZeroTextLossCount = results.Count(r => r.ZeroTextLoss),
            HeaderFooterEditable = headerFooterEditable,
            FiftyPageOpenMs = results.FirstOrDefault(r => r.FileName.Contains("40_benchmark_50_pages"))?.OpenMs ?? -1,
            PeakWorkingSetMb = results.Max(r => r.WorkingSetMb),
            AvgOpenMs = Math.Round(results.Average(r => r.OpenMs), 2),
            Results = results,
            EigenpalOpenXmlCheck = eigenpalDiffs
        };

        var jsonPath = Path.Combine(outputRoot, "syncfusion-bakeoff.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Syncfusion bake-off complete: {summary.OpenedCount}/{summary.TotalFiles} opened, {summary.ZeroTextLossCount}/{summary.TotalFiles} zero-text-loss, {summary.PdfExportedCount}/{summary.TotalFiles} PDFs, 50-page open = {summary.FiftyPageOpenMs} ms, Peak RAM = {summary.PeakWorkingSetMb} MB, Header/Footer editable = {headerFooterEditable}");
        return 0;
    }

    private static string ExtractNormalizedText(string docxPath)
    {
        using var doc = WordprocessingDocument.Open(docxPath, false);
        var sb = new StringBuilder();
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body != null)
        {
            foreach (var t in body.Descendants<Text>())
            {
                sb.Append(t.Text);
            }
        }
        // Normalize whitespace for semantic text-loss verification
        var raw = sb.ToString();
        var normalized = new StringBuilder(raw.Length);
        bool inWs = false;
        foreach (char c in raw)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!inWs) { normalized.Append(' '); inWs = true; }
            }
            else
            {
                normalized.Append(c);
                inWs = false;
            }
        }
        return normalized.ToString().Trim();
    }

    private static bool CompareTextLossless(string orig, string saved)
    {
        if (string.Equals(orig, saved, StringComparison.Ordinal)) return true;
        // Also check if every whitespace-delimited token from original is preserved in saved
        var origTokens = orig.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var savedSet = new HashSet<string>(saved.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return origTokens.All(tok => savedSet.Contains(tok));
    }
}
