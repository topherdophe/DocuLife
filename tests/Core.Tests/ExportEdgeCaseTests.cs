using System.Text;
using DocuLife.Core;
using DocuLife.Core.Export;
using DocuLife.Core.Formats;
using DocuLife.Core.Licensing;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DocuLife.Core.Tests;

public sealed class ExportEdgeCaseTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;
    private readonly OpenXmlDocumentConverter _converter = new();

    public ExportEdgeCaseTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_ExportEdge_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
    }

    [Fact]
    public async Task ExportAsync_ConcurrentMultiThreadExportsAndHistoryReads_LeaveZeroTmpFilesAndSucceed()
    {
        var docIndex = new SqliteDocumentIndex(_paths);
        var history1 = new SqliteExportHistoryStore(_paths);
        var history2 = new SqliteExportHistoryStore(_paths);

        // Concurrent initialization of shared doculife.db tables
        await Task.WhenAll(
            Task.Run(() => docIndex.Initialize()),
            Task.Run(() => history1.Initialize()),
            Task.Run(() => history2.Initialize()));

        var exporter1 = new DocumentExporter(_converter, history1);
        var exporter2 = new DocumentExporter(_converter, history2);
        byte[] sampleDocx = ExportGoldenTests.CreateGoldenSampleDocx();
        string outDir = Path.Combine(_tempRoot, "ConcurrentOut");

        IEnumerable<Task<ExportRecord>> exportTasks = Enumerable.Range(0, 20).Select(async i =>
        {
            DocumentExporter exporter = i % 2 == 0 ? exporter1 : exporter2;
            SqliteExportHistoryStore reader = i % 2 == 0 ? history2 : history1;

            ExportFormat format = (i % 5) switch
            {
                0 => ExportFormat.Docx,
                1 => ExportFormat.Txt,
                2 => ExportFormat.Markdown,
                3 => ExportFormat.Html,
                _ => ExportFormat.Pdf
            };

            string ext = format.GetDefaultExtension();
            // Half the tasks write to distinct files; half contend on a shared path per format
            string fileName = i < 10 ? $"export_{i}{ext}" : $"shared{ext}";
            string outPath = Path.Combine(outDir, fileName);

            ExportRecord rec = await exporter.ExportAsync(new ExportRequest(
                DocxBytes: sampleDocx,
                SourcePath: @"C:\Docs\Concurrent.docx",
                OutputPath: outPath,
                Format: format,
                KnownPageCount: i + 1,
                PdfExportCallback: async (tempPath, ct) =>
                {
                    await File.WriteAllBytesAsync(tempPath, "%PDF-1.4\n%%EOF\n"u8.ToArray(), ct);
                }));

            _ = reader.GetRecent(10);
            return rec;
        });

        ExportRecord[] records = await Task.WhenAll(exportTasks);
        Assert.Equal(20, records.Length);
        Assert.All(records, r => Assert.Equal("Succeeded", r.Status));

        IReadOnlyList<ExportRecord> stored = history1.GetRecent(50);
        Assert.Equal(20, stored.Count);

        Assert.Empty(Directory.GetFiles(outDir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ExportAsync_SpecialCharactersSpacesCommasAmpersandsInPath_AndNestedDirCreation_Work()
    {
        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();
        var exporter = new DocumentExporter(_converter, history);
        byte[] sampleDocx = ExportGoldenTests.CreateGoldenSampleDocx();

        string nestedDir = Path.Combine(_tempRoot, "Deep", "Dir With Spaces, & #1 (Draft)");
        string htmlPath = Path.Combine(nestedDir, "Q4 'Report', & Summary #1 🚀.html");
        string txtPath = Path.Combine(nestedDir, "Q4 'Report', & Notes.txt");
        string pdfPath = Path.Combine(nestedDir, "Q4 'Report', & Print.pdf");

        ExportRecord htmlRec = await exporter.ExportAsync(new ExportRequest(
            sampleDocx,
            SourcePath: @"C:\Docs\Q4 'Report'.docx",
            OutputPath: htmlPath,
            Format: ExportFormat.Html,
            KnownPageCount: 4));

        ExportRecord txtRec = await exporter.ExportAsync(new ExportRequest(
            sampleDocx,
            SourcePath: null,
            OutputPath: txtPath,
            Format: ExportFormat.Txt,
            KnownPageCount: 4));

        ExportRecord pdfRec = await exporter.ExportAsync(new ExportRequest(
            sampleDocx,
            SourcePath: null,
            OutputPath: pdfPath,
            Format: ExportFormat.Pdf,
            KnownPageCount: 4,
            PdfExportCallback: (tempPath, ct) => File.WriteAllBytesAsync(tempPath, "%PDF-1.4\n%%EOF\n"u8.ToArray(), ct)));

        Assert.True(File.Exists(htmlPath));
        Assert.True(File.Exists(txtPath));
        Assert.True(File.Exists(pdfPath));

        // Verify HTML title escaped '&' and '\'' safely
        string html = await File.ReadAllTextAsync(htmlPath, Encoding.UTF8);
        Assert.Contains("&amp;", html);
        Assert.Contains($"<title>{System.Net.WebUtility.HtmlEncode(Path.GetFileNameWithoutExtension(htmlPath))}</title>", html);

        Assert.Equal(4, htmlRec.PageCount);
        Assert.Equal(4, txtRec.PageCount);
        Assert.Equal(4, pdfRec.PageCount);
        Assert.Equal(Path.GetFullPath(htmlPath), htmlRec.OutputPath);
        Assert.Equal(Path.GetFileName(htmlPath), htmlRec.FileName);
    }

    [Fact]
    public async Task ExportAsync_WhenTrialExpiredReadOnly_RemainsAllowedAcrossFormats()
    {
        var settingsStore = new JsonSettingsStore(_paths);
        var trialService = new TrialService(settingsStore);
        var launchUtc = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        _ = trialService.GetStatus(launchUtc);

        TrialStatus expiredStatus = trialService.GetStatus(launchUtc.AddDays(10));
        Assert.Equal(TrialState.ExpiredReadOnly, expiredStatus.State);
        Assert.False(expiredStatus.CanEdit);
        Assert.True(expiredStatus.CanExport);

        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();
        var exporter = new DocumentExporter(_converter, history);
        byte[] sampleDocx = ExportGoldenTests.CreateGoldenSampleDocx();
        string outDir = Path.Combine(_tempRoot, "ExpiredTrialExports");

        foreach (ExportFormat fmt in Enum.GetValues<ExportFormat>())
        {
            string outPath = Path.Combine(outDir, $"expired{fmt.GetDefaultExtension()}");
            ExportRecord rec = await exporter.ExportAsync(new ExportRequest(
                sampleDocx,
                SourcePath: @"C:\Docs\ReadOnly.docx",
                OutputPath: outPath,
                Format: fmt,
                KnownPageCount: 2,
                PdfExportCallback: (tempPath, ct) => File.WriteAllBytesAsync(tempPath, "%PDF-1.4\n%%EOF\n"u8.ToArray(), ct)));

            Assert.Equal("Succeeded", rec.Status);
            Assert.True(File.Exists(outPath));
        }

        Assert.Equal(5, history.GetRecent().Count);
    }

    [Fact]
    public async Task ExportAsync_EmptyPdfOutputLockedTargetAndCancelledToken_CleanUpTmpAndPreserveTarget()
    {
        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();
        var exporter = new DocumentExporter(_converter, history);
        byte[] sampleDocx = ExportGoldenTests.CreateGoldenSampleDocx();
        string outDir = Path.Combine(_tempRoot, "FailureModes");
        Directory.CreateDirectory(outDir);

        // 1. Empty 0-byte PDF produced by callback -> throws InvalidOperationException and cleans .tmp
        string emptyPdf = Path.Combine(outDir, "empty_cb.pdf");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ExportRequest(
                sampleDocx,
                null,
                emptyPdf,
                ExportFormat.Pdf,
                KnownPageCount: 1,
                PdfExportCallback: (tempPath, ct) => File.WriteAllBytesAsync(tempPath, [], ct))));
        Assert.False(File.Exists(emptyPdf));

        // 2. Locked existing output file -> throws IOException, cleans .tmp, preserves original file bytes
        string lockedOut = Path.Combine(outDir, "locked.txt");
        byte[] originalBytes = "original-locked-content"u8.ToArray();
        await File.WriteAllBytesAsync(lockedOut, originalBytes);

        using (new FileStream(lockedOut, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Exception lockEx = await Record.ExceptionAsync(() =>
                exporter.ExportAsync(new ExportRequest(sampleDocx, null, lockedOut, ExportFormat.Txt)));
            Assert.NotNull(lockEx);
            Assert.True(lockEx is IOException or UnauthorizedAccessException, $"Unexpected exception type: {lockEx.GetType()}");
        }

        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(lockedOut));

        // 3. Pre-cancelled token -> throws OperationCanceledException and leaves zero .tmp files
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        string cancelledOut = Path.Combine(outDir, "cancelled.md");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            exporter.ExportAsync(new ExportRequest(sampleDocx, null, cancelledOut, ExportFormat.Markdown), cts.Token));
        Assert.False(File.Exists(cancelledOut));

        // 4. Empty DocxBytes -> throws InvalidDataException
        string emptyInputOut = Path.Combine(outDir, "empty_input.docx");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            exporter.ExportAsync(new ExportRequest(ReadOnlyMemory<byte>.Empty, null, emptyInputOut, ExportFormat.Docx)));

        Assert.Empty(Directory.GetFiles(outDir, "*.tmp", SearchOption.AllDirectories));

        IReadOnlyList<ExportRecord> recent = history.GetRecent();
        Assert.Equal(4, recent.Count);
        Assert.All(recent, r => Assert.Equal("Failed", r.Status));
    }

    [Fact]
    public void ExportHistoryStore_LimitRemoveAndClearEdgeCases_BehaveSafely()
    {
        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();

        Assert.Empty(history.GetRecent(0));
        Assert.Empty(history.GetRecent(-10));

        // Removing non-existent id is a safe no-op
        history.Remove("does-not-exist");

        // Invalid ids throw ArgumentException
        Assert.Throws<ArgumentException>(() => history.Remove(""));
        Assert.Throws<ArgumentException>(() => history.Remove("   "));

        var r1 = new ExportRecord(
            Id: "id-1",
            SourcePath: null,
            OutputPath: @"C:\Out\a.pdf",
            FileName: "a.pdf",
            Format: ExportFormat.Pdf,
            ByteCount: 123,
            PageCount: 7,
            CreatedUtc: DateTimeOffset.UtcNow,
            Status: "Succeeded",
            ErrorMessage: null);
        history.Record(r1);

        Assert.Single(history.GetRecent(1));
        Assert.Equal(7, history.GetRecent(1)[0].PageCount);

        history.Clear();
        Assert.Empty(history.GetRecent(50));

        // Re-recording after Clear works cleanly
        history.Record(r1 with { Id = "id-2", PageCount = 12 });
        IReadOnlyList<ExportRecord> after = history.GetRecent(50);
        Assert.Single(after);
        Assert.Equal("id-2", after[0].Id);
        Assert.Equal(12, after[0].PageCount);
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
