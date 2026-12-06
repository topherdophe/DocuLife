using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using DocuLife.Core;
using DocuLife.Core.Export;
using DocuLife.Core.Formats;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace DocuLife.Core.Tests;

public sealed class ExportGoldenTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public ExportGoldenTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_ExportGolden_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
    }

    [Fact]
    public async Task ExportAsync_DocxTxtMarkdownHtml_MatchCheckedInGoldenFiles_AndRecordHistory()
    {
        var converter = new OpenXmlDocumentConverter();
        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();
        var exporter = new DocumentExporter(converter, history);

        byte[] sampleDocx = CreateGoldenSampleDocx();
        string sourcePath = Path.Combine(_tempRoot, "Source", "GoldenSample.docx");
        string outDir = Path.Combine(_tempRoot, "Out");

        string docxOut = Path.Combine(outDir, "golden_export.docx");
        string txtOut = Path.Combine(outDir, "golden_export.txt");
        string mdOut = Path.Combine(outDir, "golden_export.md");
        string htmlOut = Path.Combine(outDir, "golden_export.html");

        ExportRecord docxRecord = await exporter.ExportAsync(
            new ExportRequest(sampleDocx, sourcePath, docxOut, ExportFormat.Docx, KnownPageCount: 2));
        ExportRecord txtRecord = await exporter.ExportAsync(
            new ExportRequest(sampleDocx, sourcePath, txtOut, ExportFormat.Txt, KnownPageCount: 2));
        ExportRecord mdRecord = await exporter.ExportAsync(
            new ExportRequest(sampleDocx, sourcePath, mdOut, ExportFormat.Markdown, KnownPageCount: 2));
        ExportRecord htmlRecord = await exporter.ExportAsync(
            new ExportRequest(sampleDocx, sourcePath, htmlOut, ExportFormat.Html, KnownPageCount: 2));

        // 1. Exact byte-for-byte DOCX output & paragraph text match against golden expected_docx_text.txt
        byte[] writtenDocxBytes = await File.ReadAllBytesAsync(docxOut);
        Assert.Equal(sampleDocx, writtenDocxBytes);
        Assert.True(converter.ValidateDocx(writtenDocxBytes, out string? docxErr), docxErr);
        string actualDocxParagraphText = ExtractOrderedParagraphText(writtenDocxBytes);
        Assert.Equal(ReadGoldenNormalized("expected_docx_text.txt"), NormalizeLineEndings(actualDocxParagraphText));

        // 2. TXT, Markdown, HTML golden comparisons
        Assert.Equal(ReadGoldenNormalized("expected.txt"), NormalizeLineEndings(await File.ReadAllTextAsync(txtOut, Encoding.UTF8)));
        Assert.Equal(ReadGoldenNormalized("expected.md"), NormalizeLineEndings(await File.ReadAllTextAsync(mdOut, Encoding.UTF8)));
        Assert.Equal(ReadGoldenNormalized("expected.html"), NormalizeLineEndings(await File.ReadAllTextAsync(htmlOut, Encoding.UTF8)));

        // 3. No leftover .tmp files
        Assert.Empty(Directory.GetFiles(outDir, "*.tmp", SearchOption.AllDirectories));

        // 4. Verify export history store persisted all 4 records newest-first with exact metadata
        IReadOnlyList<ExportRecord> recent = history.GetRecent();
        Assert.Equal(4, recent.Count);

        ExportRecord[] expectedOrder = [htmlRecord, mdRecord, txtRecord, docxRecord];
        for (int i = 0; i < expectedOrder.Length; i++)
        {
            ExportRecord actual = recent[i];
            ExportRecord returned = expectedOrder[i];
            Assert.Equal(returned.Id, actual.Id);
            Assert.Equal(sourcePath, actual.SourcePath);
            Assert.Equal(returned.OutputPath, actual.OutputPath);
            Assert.Equal(returned.FileName, actual.FileName);
            Assert.Equal(returned.Format, actual.Format);
            Assert.Equal(new FileInfo(actual.OutputPath).Length, actual.ByteCount);
            Assert.Equal(2, actual.PageCount);
            Assert.Equal("Succeeded", actual.Status);
            Assert.Null(actual.ErrorMessage);
        }
    }

    [Fact]
    public async Task ExportAsync_PdfSuccessAndFailureModes_RecordHistoryAndCleanTmpFiles()
    {
        var converter = new OpenXmlDocumentConverter();
        var history = new SqliteExportHistoryStore(_paths);
        history.Initialize();
        var exporter = new DocumentExporter(converter, history);

        byte[] sampleDocx = CreateGoldenSampleDocx();
        string outDir = Path.Combine(_tempRoot, "PdfOut");

        // 1. Successful PDF callback
        string okPdf = Path.Combine(outDir, "ok.pdf");
        ExportRecord okRecord = await exporter.ExportAsync(new ExportRequest(
            sampleDocx,
            SourcePath: @"C:\Docs\Sample.docx",
            OutputPath: okPdf,
            Format: ExportFormat.Pdf,
            KnownPageCount: 3,
            PdfExportCallback: async (tempTarget, ct) =>
            {
                await File.WriteAllBytesAsync(tempTarget, "%PDF-1.4\n%MockPdf\n%%EOF\n"u8.ToArray(), ct);
            }));

        Assert.True(File.Exists(okPdf));
        Assert.Equal("Succeeded", okRecord.Status);
        Assert.Equal(3, okRecord.PageCount);
        Assert.True(okRecord.ByteCount > 0);
        Assert.Null(okRecord.ErrorMessage);

        // 2. Invalid .docx bytes -> throws InvalidDataException, records Failed
        string badDocxTarget = Path.Combine(outDir, "bad_input.txt");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            exporter.ExportAsync(new ExportRequest("not-a-docx"u8.ToArray(), null, badDocxTarget, ExportFormat.Txt)));
        Assert.False(File.Exists(badDocxTarget));

        // 3. Failing PDF callback -> throws IOException, records Failed
        string failedPdfTarget = Path.Combine(outDir, "failed_cb.pdf");
        await Assert.ThrowsAsync<IOException>(() =>
            exporter.ExportAsync(new ExportRequest(
                sampleDocx,
                null,
                failedPdfTarget,
                ExportFormat.Pdf,
                KnownPageCount: 1,
                PdfExportCallback: (tempTarget, _) =>
                {
                    File.WriteAllText(tempTarget, "partial");
                    throw new IOException("Simulated WebView2 PrintToPdfAsync failure.");
                })));
        Assert.False(File.Exists(failedPdfTarget));

        // 4. Null PDF callback -> throws InvalidOperationException, records Failed
        string nullCbTarget = Path.Combine(outDir, "null_cb.pdf");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            exporter.ExportAsync(new ExportRequest(sampleDocx, null, nullCbTarget, ExportFormat.Pdf)));

        // No leftover .tmp files anywhere under outDir
        Assert.Empty(Directory.GetFiles(outDir, "*.tmp", SearchOption.AllDirectories));

        IReadOnlyList<ExportRecord> records = history.GetRecent();
        Assert.Equal(4, records.Count);
        Assert.Equal("Failed", records[0].Status);
        Assert.Contains("PdfExportCallback", records[0].ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal(0, records[0].ByteCount);

        Assert.Equal("Failed", records[1].Status);
        Assert.Contains("Simulated WebView2 PrintToPdfAsync failure.", records[1].ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal(0, records[1].ByteCount);

        Assert.Equal("Failed", records[2].Status);
        Assert.False(string.IsNullOrWhiteSpace(records[2].ErrorMessage));
        Assert.Equal(0, records[2].ByteCount);

        Assert.Equal("Succeeded", records[3].Status);
        Assert.Equal(okRecord.Id, records[3].Id);

        // Verify Remove and Clear on IExportHistoryStore
        history.Remove(records[0].Id);
        Assert.Equal(3, history.GetRecent().Count);
        history.Clear();
        Assert.Empty(history.GetRecent());
    }

    [Fact]
    public void DependencyInjection_RegistersExportServices()
    {
        var sc = new ServiceCollection();
        sc.AddDocuLifeCore(_paths);
        using ServiceProvider provider = sc.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IExportHistoryStore>());
        Assert.NotNull(provider.GetRequiredService<IDocumentExporter>());
    }

    internal static byte[] CreateGoldenSampleDocx()
    {
        byte[] tinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            MainDocumentPart mainPart = doc.AddMainDocumentPart();

            StyleDefinitionsPart stylesPart = mainPart.AddNewPart<StyleDefinitionsPart>();
            stylesPart.Styles = new Styles(
                new Style(new StyleName { Val = "Normal" }, new PrimaryStyle())
                {
                    Type = StyleValues.Paragraph,
                    StyleId = "Normal",
                    Default = true
                },
                new Style(new StyleName { Val = "heading 1" }, new BasedOn { Val = "Normal" }, new PrimaryStyle())
                {
                    Type = StyleValues.Paragraph,
                    StyleId = "Heading1"
                },
                new Style(new StyleName { Val = "heading 2" }, new BasedOn { Val = "Normal" }, new PrimaryStyle())
                {
                    Type = StyleValues.Paragraph,
                    StyleId = "Heading2"
                },
                new Style(new StyleName { Val = "Quote" }, new BasedOn { Val = "Normal" }, new PrimaryStyle())
                {
                    Type = StyleValues.Paragraph,
                    StyleId = "Quote"
                });
            stylesPart.Styles.Save();

            NumberingDefinitionsPart numberingPart = mainPart.AddNewPart<NumberingDefinitionsPart>();
            numberingPart.Numbering = new Numbering(
                new AbstractNum(
                    new Level(
                        new StartNumberingValue { Val = 1 },
                        new NumberingFormat { Val = NumberFormatValues.Bullet },
                        new LevelText { Val = "\u2022" })
                    { LevelIndex = 0 })
                { AbstractNumberId = 1 },
                new AbstractNum(
                    new Level(
                        new StartNumberingValue { Val = 1 },
                        new NumberingFormat { Val = NumberFormatValues.Decimal },
                        new LevelText { Val = "%1." })
                    { LevelIndex = 0 })
                { AbstractNumberId = 2 },
                new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
                new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 2 });
            numberingPart.Numbering.Save();

            ImagePart imagePart = mainPart.AddImagePart(ImagePartType.Png);
            using (var imgStream = new MemoryStream(tinyPng))
            {
                imagePart.FeedData(imgStream);
            }

            string imageRelId = mainPart.GetIdOfPart(imagePart);
            HyperlinkRelationship linkRel = mainPart.AddHyperlinkRelationship(new Uri("https://doculife.app/docs"), true);

            var drawing = new Drawing(
                new DW.Inline(
                    new DW.Extent { Cx = 95250L, Cy = 95250L },
                    new DW.DocProperties { Id = 1U, Name = "Badge", Description = "Golden Pixel" },
                    new A.Graphic(
                        new A.GraphicData(
                            new PIC.Picture(
                                new PIC.NonVisualPictureProperties(
                                    new PIC.NonVisualDrawingProperties { Id = 0U, Name = "pixel.png" },
                                    new PIC.NonVisualPictureDrawingProperties()),
                                new PIC.BlipFill(
                                    new A.Blip { Embed = imageRelId },
                                    new A.Stretch(new A.FillRectangle())),
                                new PIC.ShapeProperties()))
                        { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));

            var body = new Body(
                new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                    new Run(CreateText("DocuLife Q4 Specification"))),
                new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = "Heading2" }),
                    new Run(CreateText("Formatting & Security"))),
                new Paragraph(
                    new Run(CreateText("Status: ")),
                    new Run(new RunProperties(new Bold()), CreateText("Approved")),
                    new Run(CreateText(", ")),
                    new Run(new RunProperties(new Italic()), CreateText("Review")),
                    new Run(CreateText(", ")),
                    new Run(new RunProperties(new RunFonts { Ascii = "Consolas" }), CreateText("ExportAsync()")),
                    new Run(CreateText(" — 100% <safe> & \"offline\" ")),
                    new Hyperlink(
                        new Run(
                            new RunProperties(new Underline { Val = UnderlineValues.Single }, new Color { Val = "0563C1" }),
                            CreateText("DocuLife Docs")))
                    { Id = linkRel.Id }),
                new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = "Quote" }),
                    new Run(CreateText("Local files remain strictly offline."))),
                new Paragraph(
                    new ParagraphProperties(
                        new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 })),
                    new Run(CreateText("Zero external requests"))),
                new Paragraph(
                    new ParagraphProperties(
                        new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 })),
                    new Run(CreateText("Atomic temp-file writes"))),
                new Paragraph(
                    new ParagraphProperties(
                        new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 2 })),
                    new Run(CreateText("Validate OpenXML package"))),
                new Paragraph(
                    new ParagraphProperties(
                        new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 2 })),
                    new Run(CreateText("Persist export record"))),
                new Paragraph(new Run(drawing)),
                new Table(
                    new TableRow(
                        new TableCell(new Paragraph(new Run(CreateText("Metric")))),
                        new TableCell(new Paragraph(new Run(CreateText("Target"))))),
                    new TableRow(
                        new TableCell(new Paragraph(new Run(CreateText("Cold Start")))),
                        new TableCell(new Paragraph(new Run(CreateText("< 1500 ms")))))),
                new SectionProperties(
                    new PageSize { Width = 12240U, Height = 15840U },
                    new PageMargin { Top = 1440, Right = 1440U, Bottom = 1440, Left = 1440U, Header = 720U, Footer = 720U, Gutter = 0U }));

            mainPart.Document = new Document(body);
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private static Text CreateText(string value) =>
        new(value) { Space = SpaceProcessingModeValues.Preserve };

    private static string ExtractOrderedParagraphText(byte[] docxBytes)
    {
        using var ms = new MemoryStream(docxBytes, writable: false);
        using var doc = WordprocessingDocument.Open(ms, false);
        Body body = doc.MainDocumentPart!.Document!.Body!;
        var lines = new List<string>();
        foreach (Paragraph p in body.Descendants<Paragraph>())
        {
            var sb = new StringBuilder();
            foreach (Text t in p.Descendants<Text>())
            {
                sb.Append(t.Text);
            }

            lines.Add(sb.ToString());
        }

        return string.Join('\n', lines);
    }

    private static string ReadGoldenNormalized(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Golden", fileName);
        Assert.True(File.Exists(path), $"Golden fixture '{path}' was not copied to output directory.");
        return NormalizeLineEndings(File.ReadAllText(path, Encoding.UTF8));
    }

    private static string NormalizeLineEndings(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
