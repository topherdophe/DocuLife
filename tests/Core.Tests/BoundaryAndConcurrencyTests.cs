using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using DocuLife.Core;
using DocuLife.Core.Formats;
using DocuLife.Core.Licensing;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DocuLife.Core.Tests;

public sealed class BoundaryAndConcurrencyTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly OpenXmlDocumentConverter _converter = new();

    public BoundaryAndConcurrencyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_BoundaryTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void OpenXmlConverter_EmptyAndMinimalInputs_ProduceValidDocxOrRejectInvalid()
    {
        byte[] emptyTxt = _converter.ImportBytesToDocx(ReadOnlyMemory<byte>.Empty, ".txt");
        Assert.True(_converter.ValidateDocx(emptyTxt, out string? txtErr), txtErr);

        byte[] emptyMd = _converter.ImportBytesToDocx(ReadOnlyMemory<byte>.Empty, ".md");
        Assert.True(_converter.ValidateDocx(emptyMd, out string? mdErr), mdErr);

        byte[] minimalRtf = _converter.ImportBytesToDocx(Encoding.Latin1.GetBytes(@"{\rtf1}"), ".rtf");
        Assert.True(_converter.ValidateDocx(minimalRtf, out string? rtfErr), rtfErr);

        Assert.Throws<InvalidDataException>(() =>
            _converter.ImportBytesToDocx(ReadOnlyMemory<byte>.Empty, ".rtf"));
        Assert.Throws<InvalidDataException>(() =>
            _converter.ImportBytesToDocx(ReadOnlyMemory<byte>.Empty, ".docx"));
    }

    [Fact]
    public void OpenXmlConverter_MalformedAndDeeplyNestedRtf_DoNotCrashOrOverflow()
    {
        // Unclosed braces, truncated hex escape, trailing backslash, negative \u, \uc2 skip, Windows-1252 quotes
        byte[] malformed = Encoding.Latin1.GetBytes(
            @"{\rtf1 {\b bold \'e \' \uc2\u8364?? \'93hi\'94\tab a\~b\_c\-d\line end\");
        byte[] docx = _converter.ImportBytesToDocx(malformed, ".rtf");
        Assert.True(_converter.ValidateDocx(docx, out string? err), err);

        string text = _converter.ExportToPlainText(docx);
        Assert.Contains("bold", text);
        Assert.Contains('\u20AC', text);
        Assert.DoesNotContain('?', text);
        Assert.Contains('\u201C', text);
        Assert.Contains('\u201D', text);
        Assert.Contains('\t', text);
        Assert.Contains('\u00A0', text);

        // 5,000 nested brace groups should parse iteratively without StackOverflowException
        var deepRtf = new StringBuilder(@"{\rtf1 ");
        for (int i = 0; i < 5000; i++)
        {
            deepRtf.Append('{');
        }
        deepRtf.Append("deep-payload");
        for (int i = 0; i < 5000; i++)
        {
            deepRtf.Append('}');
        }
        deepRtf.Append('}');

        byte[] deepDocx = _converter.ImportBytesToDocx(Encoding.Latin1.GetBytes(deepRtf.ToString()), ".rtf");
        Assert.Contains("deep-payload", _converter.ExportToPlainText(deepDocx));
    }

    [Fact]
    public void OpenXmlConverter_PathologicalMarkdownAndUnsafeLinks_HandleSafelyAndFast()
    {
        var md = new StringBuilder();
        md.AppendLine("# Title");
        md.AppendLine("**unclosed *italic `code [xss](javascript:alert(1))");
        md.AppendLine(new string('*', 10_000));
        md.AppendLine("```csharp");
        md.AppendLine("var x = 1; // unclosed fence");

        var sw = Stopwatch.StartNew();
        byte[] docx = _converter.ImportBytesToDocx(Encoding.UTF8.GetBytes(md.ToString()), ".md");
        sw.Stop();

        Assert.True(_converter.ValidateDocx(docx, out string? err), err);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Markdown import took too long: {sw.Elapsed}");

        string html = _converter.ExportToHtml(docx, title: null);
        Assert.Contains("<title>Document</title>", html);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OpenXmlConverter_InvalidUtf8BytesInTextAndMarkdown_DoNotThrow()
    {
        byte[] badUtf8 = [0xFF, 0xFE, 0x41, 0x42];

        byte[] txtDocx = _converter.ImportBytesToDocx(badUtf8, ".txt");
        byte[] mdDocx = _converter.ImportBytesToDocx(badUtf8, ".md");

        Assert.True(_converter.ValidateDocx(txtDocx, out _));
        Assert.True(_converter.ValidateDocx(mdDocx, out _));
        Assert.Contains("AB", _converter.ExportToPlainText(txtDocx));
        Assert.Contains("AB", _converter.ExportToPlainText(mdDocx));
    }

    [Fact]
    public void OpenXmlConverter_DeeplyNestedJaggedEmptyTablesAndTrackedChanges_ExportCleanly()
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, DocumentFormat.OpenXml.WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            var inner = new Table(new TableRow(new TableCell(new Paragraph(new Run(new Text("LeafCell"))))));
            for (int depth = 0; depth < 20; depth++)
            {
                inner = new Table(
                    new TableRow(
                        new TableCell(new Paragraph(new Run(new Text($"L{depth}")))),
                        new TableCell(inner, new Paragraph())));
            }

            var emptyTable = new Table();
            var jaggedTable = new Table(
                new TableRow(new TableCell(new Paragraph(new Run(new Text("H1"))))),
                new TableRow(
                    new TableCell(new Paragraph(new Run(new Text("C1")))),
                    new TableCell(new Paragraph(new Run(new Text("C2")))),
                    new TableCell(new Paragraph(new Run(new Text("C3"))))));

            var trackedPara = new Paragraph(
                new Run(new Text("Keep ")),
                new DeletedRun(new Run(new DeletedText("SecretDeleted"))),
                new InsertedRun(new Run(new Text("Added"))),
                new Hyperlink(new Run(new Text(" Jump"))) { Anchor = "sec1" });

            var sdtBlock = new SdtBlock(
                new SdtContentBlock(
                    new Paragraph(new Run(new Text("InsideSDT")))));

            mainPart.Document = new Document(new Body(inner, emptyTable, jaggedTable, trackedPara, sdtBlock));
            mainPart.Document.Save();
        }

        byte[] bytes = ms.ToArray();
        Assert.True(_converter.ValidateDocx(bytes, out string? err), err);

        string plain = _converter.ExportToPlainText(bytes);
        string md = _converter.ExportToMarkdown(bytes);
        string html = _converter.ExportToHtml(bytes, "Complex Doc");

        foreach (string output in new[] { plain, md, html })
        {
            Assert.Contains("LeafCell", output);
            Assert.Contains("C3", output);
            Assert.Contains("Added", output);
            Assert.Contains("InsideSDT", output);
            Assert.DoesNotContain("SecretDeleted", output);
        }

        Assert.Contains("href=\"#sec1\"", html);
    }

    [Fact]
    public void OpenXmlConverter_ValidateDocx_RejectsCorruptRelationshipsPart()
    {
        byte[] mdDocx = _converter.ImportBytesToDocx("[link](https://example.com)"u8.ToArray(), ".md");
        byte[] corrupted;
        using (var ms = new MemoryStream())
        {
            ms.Write(mdDocx);
            ms.Position = 0;
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
            {
                zip.GetEntry("word/_rels/document.xml.rels")?.Delete();
                var entry = zip.CreateEntry("word/_rels/document.xml.rels");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write("<Relationships><broken");
            }
            corrupted = ms.ToArray();
        }

        Assert.False(_converter.ValidateDocx(corrupted, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void OpenXmlConverter_XmlInvalidControlCharsInTxtMdRtf_SanitizeCleanlyWithoutThrowing()
    {
        byte[] txtBytes = Encoding.UTF8.GetBytes("Hello\0World\u0001Test\u0007Bell\u000CFF\u001FUS");
        byte[] txtDocx = _converter.ImportBytesToDocx(txtBytes, ".txt");
        Assert.True(_converter.ValidateDocx(txtDocx, out string? txtErr), txtErr);
        string txtPlain = _converter.ExportToPlainText(txtDocx);
        Assert.Equal("HelloWorldTestBellFFUS", txtPlain);

        byte[] mdBytes = Encoding.UTF8.GetBytes("# Heading\u0007\n\nBody\0Text");
        byte[] mdDocx = _converter.ImportBytesToDocx(mdBytes, ".md");
        Assert.True(_converter.ValidateDocx(mdDocx, out string? mdErr), mdErr);
        string mdPlain = _converter.ExportToPlainText(mdDocx);
        Assert.Contains("Heading", mdPlain);
        Assert.Contains("BodyText", mdPlain);

        byte[] rtfBytes = Encoding.Latin1.GetBytes(@"{\rtf1 Hello\'00\'07 \u7?World}");
        byte[] rtfDocx = _converter.ImportBytesToDocx(rtfBytes, ".rtf");
        Assert.True(_converter.ValidateDocx(rtfDocx, out string? rtfErr), rtfErr);
        Assert.Equal("Hello World", _converter.ExportToPlainText(rtfDocx));
    }

    [Fact]
    public void OpenXmlConverter_RtfSupplementaryUnicode_PreservesSurrogatePairEmoji()
    {
        byte[] rtfBytes = Encoding.Latin1.GetBytes(@"{\rtf1 Emoji: \u128512? done}");
        byte[] docx = _converter.ImportBytesToDocx(rtfBytes, ".rtf");
        Assert.True(_converter.ValidateDocx(docx, out string? err), err);

        string plain = _converter.ExportToPlainText(docx);
        Assert.Equal("Emoji: \U0001F600 done", plain);
    }

    [Fact]
    public void OpenXmlConverter_ValidateDocx_RejectsCorruptNumberingXmlPart()
    {
        byte[] listDocx = _converter.ImportBytesToDocx("- Item 1\n- Item 2"u8.ToArray(), ".md");
        byte[] corrupted;
        using (var ms = new MemoryStream())
        {
            ms.Write(listDocx);
            ms.Position = 0;
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
            {
                zip.GetEntry("word/numbering.xml")?.Delete();
                ZipArchiveEntry entry = zip.CreateEntry("word/numbering.xml");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write("<w:numbering><broken");
            }
            corrupted = ms.ToArray();
        }

        Assert.False(_converter.ValidateDocx(corrupted, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void GdocFileParser_FallbackFieldsAndInvalidInputs_BehaveCorrectly()
    {
        Assert.True(GdocFileParser.TryParse("{\"resource_id\":\"document:xyz_99\"}", out GdocMetadata? m1, out _));
        Assert.Equal("xyz_99", m1!.DocId);

        Assert.True(GdocFileParser.TryParse("{\"url\":\"https://docs.google.com/document/d/doc_ABC-1/edit\"}", out GdocMetadata? m2, out _));
        Assert.Equal("doc_ABC-1", m2!.DocId);

        Assert.True(GdocFileParser.TryParse("\uFEFF{\"doc_id\":\"bomInline1\"}", out GdocMetadata? mBom, out string? bomErr), bomErr);
        Assert.Equal("bomInline1", mBom!.DocId);

        Assert.False(GdocFileParser.TryParse("{\"doc_id\":12345}", out _, out _));
        Assert.False(GdocFileParser.TryParse("{\"resource_id\":\"document:   \"}", out _, out _));
        Assert.False(GdocFileParser.TryParse("null", out _, out _));

        // UTF-8 BOM on disk is handled cleanly by ParseFile
        string bomGdoc = Path.Combine(_tempRoot, "bom.gdoc");
        File.WriteAllBytes(bomGdoc, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("{\"doc_id\":\"bomDoc1\"}")]);
        GdocMetadata fromBomFile = GdocFileParser.ParseFile(bomGdoc);
        Assert.Equal("bomDoc1", fromBomFile.DocId);
    }

    [Fact]
    public async Task RecoveryStore_ConcurrentSaveGetReadClear_AndMalformedTabIdGuards_WorkSafely()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "recovery"));
        paths.EnsureDirectoriesExist();
        var store = new RecoveryStore(paths);

        // 1. High-concurrency Save + GetPendingRecoveries + Read + Clear across 10 tabs
        IEnumerable<Task> concurrentTasks = Enumerable.Range(0, 10).Select(async tabIdx =>
        {
            string tabId = $"tab-{tabIdx}";
            for (int iter = 0; iter < 15; iter++)
            {
                await store.SaveRecoveryAsync(tabId, null, $"Doc {tabIdx}", Encoding.UTF8.GetBytes($"data-{tabIdx}-{iter}"));
                _ = store.GetPendingRecoveries();
                _ = await store.ReadRecoveryBytesAsync(tabId);
            }
            await store.ClearRecoveryAsync(tabId);
        });
        await Task.WhenAll(concurrentTasks);
        Assert.Empty(store.GetPendingRecoveries());

        // 2. Malformed/traversal/escaping .meta.json files must be ignored by GetPendingRecoveries
        string insideFile = Path.Combine(paths.RecoveryDirectory, "dummy.recovery.docx");
        await File.WriteAllBytesAsync(insideFile, [1, 2, 3]);
        string outsideFile = Path.Combine(_tempRoot, "outside.docx");
        await File.WriteAllBytesAsync(outsideFile, [4, 5, 6]);

        string escapedInside = insideFile.Replace("\\", "\\\\", StringComparison.Ordinal);
        string escapedOutside = outsideFile.Replace("\\", "\\\\", StringComparison.Ordinal);

        await File.WriteAllTextAsync(
            Path.Combine(paths.RecoveryDirectory, "traversal.meta.json"),
            $"{{\"TabId\":\"../evil\",\"OriginalPath\":null,\"DisplayName\":\"Evil\",\"SavedUtc\":\"2026-12-06T00:00:00Z\",\"RecoveryFilePath\":\"{escapedInside}\",\"Sha256\":\"00\"}}");
        await File.WriteAllTextAsync(
            Path.Combine(paths.RecoveryDirectory, "nulltab.meta.json"),
            $"{{\"TabId\":null,\"OriginalPath\":null,\"DisplayName\":\"NullTab\",\"SavedUtc\":\"2026-12-06T00:00:00Z\",\"RecoveryFilePath\":\"{escapedInside}\",\"Sha256\":\"00\"}}");
        await File.WriteAllTextAsync(
            Path.Combine(paths.RecoveryDirectory, "escape.meta.json"),
            $"{{\"TabId\":\"valid-tab-id\",\"OriginalPath\":null,\"DisplayName\":\"Escape\",\"SavedUtc\":\"2026-12-06T00:00:00Z\",\"RecoveryFilePath\":\"{escapedOutside}\",\"Sha256\":\"00\"}}");
        await File.WriteAllTextAsync(
            Path.Combine(paths.RecoveryDirectory, "null.meta.json"),
            "null");

        Assert.Empty(store.GetPendingRecoveries());
    }

    [Fact]
    public async Task VersionHistoryStore_ConcurrentSavesPathCasingUnicodeAndCorruptSidecar_Maintain20Limit()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "vh"));
        paths.EnsureDirectoriesExist();
        var store = new VersionHistoryStore(paths);

        string pathUpper = Path.Combine(_tempRoot, "Docs", "日本語_café_🚀.docx");
        string pathLower = Path.Combine(_tempRoot, "docs", "日本語_café_🚀.docx");

        IEnumerable<Task<DocumentVersionInfo>> tasks = Enumerable.Range(0, 30).Select(i =>
            store.SaveVersionAsync(
                i % 2 == 0 ? pathUpper : pathLower,
                Encoding.UTF8.GetBytes($"payload-{i:D2}"),
                $"Save-{i}"));
        DocumentVersionInfo[] all = await Task.WhenAll(tasks);

        IReadOnlyList<DocumentVersionInfo> retained = store.GetVersions(pathUpper);
        Assert.Equal(VersionHistoryStore.MaxVersionsPerDocument, retained.Count);
        Assert.Equal(retained.Select(v => v.VersionId), store.GetVersions(pathLower).Select(v => v.VersionId));

        // Corrupt sidecar in the same directory must not break listing or restoring
        string docVersionDir = Directory.GetDirectories(paths.VersionsDirectory).Single();
        await File.WriteAllTextAsync(Path.Combine(docVersionDir, "corrupt_sidecar.json"), "{ not-json");
        await File.WriteAllBytesAsync(Path.Combine(docVersionDir, "corrupt_sidecar.docx"), [1, 2, 3]);

        Assert.Equal(20, store.GetVersions(pathUpper).Count);
        Assert.Empty(Directory.GetFiles(paths.VersionsDirectory, "*.tmp", SearchOption.AllDirectories));

        // Restore oldest retained version when already at 20 versions
        DocumentVersionInfo oldestRetained = retained[^1];
        Directory.CreateDirectory(Path.GetDirectoryName(pathUpper)!);
        await File.WriteAllBytesAsync(pathUpper, "on-disk-before-restore"u8.ToArray());

        await store.RestoreVersionAsync(pathUpper, oldestRetained.VersionId);
        IReadOnlyList<DocumentVersionInfo> afterRestore = store.GetVersions(pathUpper);
        Assert.Equal(20, afterRestore.Count);
        Assert.Equal("PreRestore", afterRestore[0].Reason);

        // Path traversal guard
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadVersionAsync(pathUpper, "../evil"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.RestoreVersionAsync(pathUpper, @"sub\id"));
        Assert.Contains(all, v => v.VersionId == retained[0].VersionId);
    }

    [Fact]
    public async Task SqliteDocumentIndex_MultiInstanceConcurrentReadsAndWrites_SucceedWithoutLockErrors()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "sqlite"));
        paths.EnsureDirectoriesExist();

        var index1 = new SqliteDocumentIndex(paths);
        var index2 = new SqliteDocumentIndex(paths);
        index1.Initialize();
        index2.Initialize();

        IEnumerable<Task> workers = Enumerable.Range(0, 16).Select(workerId => Task.Run(() =>
        {
            SqliteDocumentIndex idx = workerId % 2 == 0 ? index1 : index2;
            for (int i = 0; i < 40; i++)
            {
                string docPath = $@"C:\Shared\Worker_{i % 4}_日本語.docx";
                idx.Upsert(new DocumentRecord
                {
                    LocalPath = docPath,
                    SyncState = FileSyncState.Pending,
                    IsFavorite = i % 2 == 0
                });
                idx.MarkOpened(docPath);
                idx.SetFavorite(docPath, i % 3 == 0);
                _ = idx.GetByLocalPath(docPath);
                _ = idx.GetRecent(10);
                _ = idx.GetFavorites();
                _ = idx.Search("日本語");
            }
        }));

        await Task.WhenAll(workers);
        Assert.Equal(4, index1.GetRecent(25).Count);
    }

    [Fact]
    public void TrialService_ClockRollbackAndExactSecondBoundaries_BehaveSafely()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "trial"));
        paths.EnsureDirectoriesExist();
        var settingsStore = new JsonSettingsStore(paths);
        var service = new TrialService(settingsStore);

        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        _ = service.GetStatus(t0);

        // Clock rolled back 5 days before FirstLaunchUtc clamps to 7 remaining days and remains active
        TrialStatus rolledBack = service.GetStatus(t0.AddDays(-5));
        Assert.Equal(TrialState.ActiveTrial, rolledBack.State);
        Assert.Equal(7, rolledBack.DaysRemaining);
        Assert.True(rolledBack.CanEdit);
        Assert.True(rolledBack.CanExport);

        // 1 second before expiry: still active with 1 day remaining
        TrialStatus justBeforeExpiry = service.GetStatus(t0.AddDays(7).AddSeconds(-1));
        Assert.Equal(TrialState.ActiveTrial, justBeforeExpiry.State);
        Assert.Equal(1, justBeforeExpiry.DaysRemaining);
        Assert.True(justBeforeExpiry.CanEdit);

        // Exact expiry instant: read-only + export allowed
        TrialStatus expired = service.GetStatus(t0.AddDays(7));
        Assert.Equal(TrialState.ExpiredReadOnly, expired.State);
        Assert.Equal(0, expired.DaysRemaining);
        Assert.False(expired.CanEdit);
        Assert.True(expired.CanExport);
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
