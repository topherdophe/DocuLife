using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using DocuLife.Core.Formats;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace DocuLife.Core.Tests;

public sealed class FormatConverterTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly OpenXmlDocumentConverter _converter = new();

    public FormatConverterTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_FmtTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void CreateBlankDocx_ProducesValidDocx_AndValidateDocxRejectsCorruptInputs()
    {
        byte[] blank = _converter.CreateBlankDocx();

        Assert.NotEmpty(blank);
        Assert.True(_converter.ValidateDocx(blank, out string? okError));
        Assert.Null(okError);

        // Empty bytes
        Assert.False(_converter.ValidateDocx(ReadOnlyMemory<byte>.Empty, out string? emptyErr));
        Assert.False(string.IsNullOrWhiteSpace(emptyErr));

        // Non-zip garbage bytes
        Assert.False(_converter.ValidateDocx("not-a-zip-file"u8.ToArray(), out string? garbageErr));
        Assert.False(string.IsNullOrWhiteSpace(garbageErr));

        // Empty zip archive (0 entries)
        using (var emptyZipStream = new MemoryStream())
        {
            using (new ZipArchive(emptyZipStream, ZipArchiveMode.Create, leaveOpen: true))
            {
            }

            Assert.False(_converter.ValidateDocx(emptyZipStream.ToArray(), out string? zeroEntryErr));
            Assert.False(string.IsNullOrWhiteSpace(zeroEntryErr));
        }

        // Zip missing word/document.xml
        using (var noMainPartStream = new MemoryStream())
        {
            using (var zip = new ZipArchive(noMainPartStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("readme.txt");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("hello");
            }

            Assert.False(_converter.ValidateDocx(noMainPartStream.ToArray(), out string? missingMainErr));
            Assert.False(string.IsNullOrWhiteSpace(missingMainErr));
        }

        // Corrupt XML inside word/document.xml
        byte[] corruptXmlDocx = CorruptEntryInZip(blank, "word/document.xml", "<w:document><unclosed");
        Assert.False(_converter.ValidateDocx(corruptXmlDocx, out string? xmlErr));
        Assert.False(string.IsNullOrWhiteSpace(xmlErr));
    }

    [Fact]
    public void ImportTxtToDocx_PreservesLinesAndUtf8Bom()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] content = Encoding.UTF8.GetBytes("Line One\r\n  Indented Line  \r\n\r\nFinal Line — UTF8");
        byte[] txtBytes = [.. bom, .. content];

        byte[] docx = _converter.ImportBytesToDocx(txtBytes, ".txt");
        Assert.True(_converter.ValidateDocx(docx, out string? err), err);

        string exportedText = _converter.ExportToPlainText(docx);
        Assert.Equal("Line One\n  Indented Line  \n\nFinal Line — UTF8", exportedText);

        // Also test ImportToDocx from file on disk
        string filePath = Path.Combine(_tempRoot, "notes.txt");
        File.WriteAllBytes(filePath, txtBytes);
        byte[] fromFile = _converter.ImportToDocx(filePath);
        Assert.True(_converter.ValidateDocx(fromFile, out _));
        Assert.Equal(exportedText, _converter.ExportToPlainText(fromFile));
    }

    [Fact]
    public void ImportMarkdownToDocx_PreservesHeadingsFormattingLinksListsBlockquotesAndCode()
    {
        string markdown = """
            # Main Heading

            ## Sub Heading

            Paragraph with **bold text**, *italic text*, `inline_code`, and [Example Link](https://example.com/docs).

            - Bullet item one
            - Bullet item two

            1. Ordered step one
            2. Ordered step two

            > Quoted wisdom line

            ```
            var x = 42;
            ```
            """;

        byte[] docx = _converter.ImportBytesToDocx(Encoding.UTF8.GetBytes(markdown), ".md");
        Assert.True(_converter.ValidateDocx(docx, out string? err), err);

        string plain = _converter.ExportToPlainText(docx);
        Assert.Contains("Main Heading", plain);
        Assert.Contains("Sub Heading", plain);
        Assert.Contains("bold text", plain);
        Assert.Contains("italic text", plain);
        Assert.Contains("inline_code", plain);
        Assert.Contains("Example Link", plain);
        Assert.Contains("Bullet item one", plain);
        Assert.Contains("Ordered step one", plain);
        Assert.Contains("Quoted wisdom line", plain);
        Assert.Contains("var x = 42;", plain);

        string exportedMd = _converter.ExportToMarkdown(docx);
        Assert.Contains("# ", exportedMd);
        Assert.Contains("Main Heading", exportedMd);
        Assert.Contains("## ", exportedMd);
        Assert.Contains("Sub Heading", exportedMd);
        Assert.Contains("**bold text**", exportedMd);
        Assert.Contains("*italic text*", exportedMd);
        Assert.Contains("`inline_code`", exportedMd);
        Assert.Contains("[Example Link](https://example.com/docs)", exportedMd);
        Assert.Contains("- Bullet item one", exportedMd);
        Assert.Contains("1. Ordered step one", exportedMd);
        Assert.Contains("> ", exportedMd);
        Assert.Contains("Quoted wisdom line", exportedMd);

        string exportedHtml = _converter.ExportToHtml(docx, "Markdown Test");
        Assert.Contains("<h1>", exportedHtml);
        Assert.Contains("Main Heading</h1>", exportedHtml.Replace("<strong>", "").Replace("</strong>", ""));
        Assert.Contains("<h2>", exportedHtml);
        Assert.Contains("Sub Heading</h2>", exportedHtml.Replace("<strong>", "").Replace("</strong>", ""));
        Assert.Contains("<strong>bold text</strong>", exportedHtml);
        Assert.Contains("<em>italic text</em>", exportedHtml);
        Assert.Contains("<code>inline_code</code>", exportedHtml);
        Assert.Contains("<a href=\"https://example.com/docs\">", exportedHtml);
        Assert.Contains("Example Link", exportedHtml);
        Assert.Contains("<ul>", exportedHtml);
        Assert.Contains("<ol>", exportedHtml);
        Assert.Contains("<blockquote>", exportedHtml);
    }

    [Fact]
    public void ImportRtfToDocx_PreservesParagraphsFormattingUnicodeHexEscapes_AndSkipsDestinationGroups()
    {
        const string rtf = """
            {\rtf1\ansi\deff0
            {\fonttbl{\f0 Calibri;}{\f1 Consolas;}}
            {\colortbl;\red0\green0\blue0;\red255\green0\blue0;}
            {\stylesheet{\s0 Normal;}}
            {\info{\title SecretInfoTitle}{\author HiddenAuthor}}
            {\*\generator DocuLifeTestGenerator}
            \pard First paragraph with \b bold\b0 , \i italic\i0 , and \ul underlined\ulnone  text.\par
            Second paragraph with caf\'e9 and Unicode \u8364? and \u26085?.\par
            }
            """;

        byte[] docx = _converter.ImportBytesToDocx(Encoding.Latin1.GetBytes(rtf), ".rtf");
        Assert.True(_converter.ValidateDocx(docx, out string? err), err);

        string plain = _converter.ExportToPlainText(docx);
        Assert.Contains("First paragraph with bold, italic, and underlined text.", plain);
        Assert.Contains("Second paragraph with caf\u00E9 and Unicode \u20AC and \u65E5.", plain);

        // Destination groups must not leak into document text
        Assert.DoesNotContain("Calibri", plain);
        Assert.DoesNotContain("Consolas", plain);
        Assert.DoesNotContain("SecretInfoTitle", plain);
        Assert.DoesNotContain("HiddenAuthor", plain);
        Assert.DoesNotContain("DocuLifeTestGenerator", plain);

        string html = _converter.ExportToHtml(docx);
        Assert.Contains("<strong>bold</strong>", html);
        Assert.Contains("<em>italic</em>", html);
        Assert.Contains("<u>underlined</u>", html);

        string md = _converter.ExportToMarkdown(docx);
        Assert.Contains("**bold**", md);
        Assert.Contains("*italic*", md);
        Assert.Contains("<u>underlined</u>", md);
    }

    [Fact]
    public void ImportBytesToDocx_RejectsUnsupportedExtension_AndInvalidRtf()
    {
        Assert.Throws<NotSupportedException>(() =>
            _converter.ImportBytesToDocx("abc"u8.ToArray(), ".odt"));

        Assert.Throws<InvalidDataException>(() =>
            _converter.ImportBytesToDocx("not-rtf-header"u8.ToArray(), ".rtf"));
    }

    [Fact]
    public void ExportToHtml_EscapesHtmlContentAndTitle_EmitsSemanticTags_AndEmbedsInlineImageBase64()
    {
        byte[] tinyPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

        byte[] docxBytes = BuildRichDocxWithImage(tinyPng);

        string html = _converter.ExportToHtml(docxBytes, title: "Report <2026> & \"Q4\"");

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<title>Report &lt;2026&gt; &amp; &quot;Q4&quot;</title>", html);
        Assert.Contains("&lt;script&gt;alert(&quot;xss&quot;)&lt;/script&gt; &amp; 1 &lt; 2", html);
        Assert.DoesNotContain("<script>alert", html);

        Assert.Contains("<h1>Executive Summary</h1>", html);
        Assert.Contains("<strong>Important</strong>", html);
        Assert.Contains("<em>Note</em>", html);
        Assert.Contains("<code>code()</code>", html);
        Assert.Contains("<blockquote>", html);
        Assert.Contains("<table>", html);
        Assert.Contains("<thead>", html);
        Assert.Contains("<tbody>", html);
        Assert.Contains($"data:image/png;base64,{Convert.ToBase64String(tinyPng)}", html);
        Assert.Contains("alt=\"Pixel Logo\"", html);

        string md = _converter.ExportToMarkdown(docxBytes);
        Assert.Contains("# Executive Summary", md);
        Assert.Contains("| Column A | Column B |", md);
    }

    [Fact]
    public void Export_NestedTables_PreservesInnerTableTextAcrossAllFormats()
    {
        byte[] docxBytes = BuildDocxWithNestedTable();

        string plain = _converter.ExportToPlainText(docxBytes);
        Assert.Contains("Outer Cell", plain);
        Assert.Contains("Inner Cell A1", plain);
        Assert.Contains("Inner Cell B2", plain);

        string md = _converter.ExportToMarkdown(docxBytes);
        Assert.Contains("Outer Cell", md);
        Assert.Contains("Inner Cell A1", md);
        Assert.Contains("Inner Cell B2", md);

        string html = _converter.ExportToHtml(docxBytes, "Nested Table");
        Assert.Contains("Outer Cell", html);
        Assert.Contains("Inner Cell A1", html);
        Assert.Contains("Inner Cell B2", html);
    }

    [Fact]
    public void GdocFileParser_ValidMissingDocIdAndMalformedJson_BehaveAsSpecified()
    {
        const string validJson = """
            {
              "doc_id": "1AbCdEfGhIjKlMnOpQrStUvWxYz",
              "email": "user@example.com",
              "url": "https://docs.google.com/open?id=1AbCdEfGhIjKlMnOpQrStUvWxYz",
              "resource_id": "document:1AbCdEfGhIjKlMnOpQrStUvWxYz"
            }
            """;

        Assert.True(GdocFileParser.TryParse(validJson, out GdocMetadata? meta, out string? error));
        Assert.Null(error);
        Assert.NotNull(meta);
        Assert.Equal("1AbCdEfGhIjKlMnOpQrStUvWxYz", meta!.DocId);
        Assert.Equal("user@example.com", meta.Email);
        Assert.Equal("https://docs.google.com/open?id=1AbCdEfGhIjKlMnOpQrStUvWxYz", meta.Url);
        Assert.Equal("document:1AbCdEfGhIjKlMnOpQrStUvWxYz", meta.ResourceId);

        // ParseFile round-trip
        string gdocPath = Path.Combine(_tempRoot, "drive_doc.gdoc");
        File.WriteAllText(gdocPath, validJson);
        GdocMetadata fromFile = GdocFileParser.ParseFile(gdocPath);
        Assert.Equal(meta, fromFile);

        // Missing doc_id (and no resource_id or url fallback)
        const string missingDocIdJson = """{ "email": "user@example.com" }""";
        Assert.False(GdocFileParser.TryParse(missingDocIdJson, out GdocMetadata? missingMeta, out string? missingErr));
        Assert.Null(missingMeta);
        Assert.Contains("doc_id", missingErr!, StringComparison.OrdinalIgnoreCase);

        string badGdocPath = Path.Combine(_tempRoot, "missing_id.gdoc");
        File.WriteAllText(badGdocPath, missingDocIdJson);
        Assert.Throws<FormatException>(() => GdocFileParser.ParseFile(badGdocPath));

        // Malformed JSON
        Assert.False(GdocFileParser.TryParse("{ broken json", out GdocMetadata? badMeta, out string? badErr));
        Assert.Null(badMeta);
        Assert.False(string.IsNullOrWhiteSpace(badErr));

        // Empty and non-object JSON
        Assert.False(GdocFileParser.TryParse("   ", out _, out _));
        Assert.False(GdocFileParser.TryParse("[1, 2, 3]", out _, out _));
    }

    [Fact]
    public void SupportedDocumentFormats_ChecksExtensionsAndSaveAsDocxGuidance()
    {
        Assert.True(SupportedDocumentFormats.IsSupportedOpenExtension(".docx", includeGdoc: false));
        Assert.True(SupportedDocumentFormats.IsSupportedOpenExtension(".rtf", includeGdoc: false));
        Assert.True(SupportedDocumentFormats.IsSupportedOpenExtension(".txt", includeGdoc: false));
        Assert.True(SupportedDocumentFormats.IsSupportedOpenExtension(".MD", includeGdoc: false));
        Assert.False(SupportedDocumentFormats.IsSupportedOpenExtension(".gdoc", includeGdoc: false));
        Assert.True(SupportedDocumentFormats.IsSupportedOpenExtension(".gdoc", includeGdoc: true));
        Assert.False(SupportedDocumentFormats.IsSupportedOpenExtension(".pdf", includeGdoc: true));
        Assert.False(SupportedDocumentFormats.IsSupportedOpenExtension("", includeGdoc: true));

        Assert.True(SupportedDocumentFormats.RequiresSaveAsDocx(@"C:\Docs\letter.rtf"));
        Assert.True(SupportedDocumentFormats.RequiresSaveAsDocx(@"C:\Docs\readme.txt"));
        Assert.True(SupportedDocumentFormats.RequiresSaveAsDocx(@"C:\Docs\notes.MD"));
        Assert.False(SupportedDocumentFormats.RequiresSaveAsDocx(@"C:\Docs\report.docx"));
        Assert.False(SupportedDocumentFormats.RequiresSaveAsDocx(@"C:\Docs\cloud.gdoc"));
        Assert.False(SupportedDocumentFormats.RequiresSaveAsDocx(null));

        Assert.Equal(@"C:\Docs\letter.docx", SupportedDocumentFormats.GetSuggestedDocxSavePath(@"C:\Docs\letter.rtf"));
        Assert.Equal(@"C:\Docs\notes.docx", SupportedDocumentFormats.GetSuggestedDocxSavePath(@"C:\Docs\notes.md"));
        Assert.Equal(@"C:\Docs\readme.docx", SupportedDocumentFormats.GetSuggestedDocxSavePath(@"C:\Docs\readme.txt"));
    }

    [Fact]
    public void FidelityCorpus40Files_ValidateImportRoundTripAndExports_HaveZeroTextLoss()
    {
        string corpusDir = LocateCorpusDirectory();
        string[] corpusFiles = Directory.GetFiles(corpusDir, "*.docx", SearchOption.TopDirectoryOnly)
            .OrderBy(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(40, corpusFiles.Length);

        var failures = new List<string>();
        foreach (string filePath in corpusFiles)
        {
            string fileName = Path.GetFileName(filePath);
            byte[] originalBytes = File.ReadAllBytes(filePath);

            if (!_converter.ValidateDocx(originalBytes, out string? validateErr))
            {
                failures.Add($"{fileName}: ValidateDocx failed: {validateErr}");
                continue;
            }

            byte[] importedBytes = _converter.ImportBytesToDocx(originalBytes, ".docx");
            if (!_converter.ValidateDocx(importedBytes, out string? importedErr))
            {
                failures.Add($"{fileName}: ValidateDocx after ImportBytesToDocx failed: {importedErr}");
                continue;
            }

            List<string> expectedParagraphs = ExtractParagraphTexts(originalBytes);
            List<string> importedParagraphs = ExtractParagraphTexts(importedBytes);
            if (!expectedParagraphs.SequenceEqual(importedParagraphs))
            {
                failures.Add($"{fileName}: ImportBytesToDocx paragraph count/text mismatch ({expectedParagraphs.Count} vs {importedParagraphs.Count})");
            }

            string plainText = _converter.ExportToPlainText(importedBytes);
            foreach (string paraText in expectedParagraphs)
            {
                if (!string.IsNullOrWhiteSpace(paraText) && !plainText.Contains(paraText, StringComparison.Ordinal))
                {
                    failures.Add($"{fileName}: ExportToPlainText missing paragraph text '{paraText}'");
                    break;
                }
            }

            string markdown = _converter.ExportToMarkdown(importedBytes);
            if (markdown is null)
            {
                failures.Add($"{fileName}: ExportToMarkdown returned null");
            }

            string html = _converter.ExportToHtml(importedBytes, Path.GetFileNameWithoutExtension(fileName));
            if (!html.StartsWith("<!DOCTYPE html>", StringComparison.Ordinal) || !html.Contains("</html>", StringComparison.Ordinal))
            {
                failures.Add($"{fileName}: ExportToHtml malformed HTML envelope");
            }

            if (!fileName.StartsWith("25_empty_minimal", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(plainText))
                {
                    failures.Add($"{fileName}: ExportToPlainText produced empty text");
                }

                if (string.IsNullOrWhiteSpace(markdown))
                {
                    failures.Add($"{fileName}: ExportToMarkdown produced empty text");
                }
            }
        }

        Assert.Empty(failures);
    }

    private static string LocateCorpusDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "tests", "Fidelity", "corpus");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate 'tests/Fidelity/corpus' walking up from '{AppContext.BaseDirectory}'.");
    }

    private static List<string> ExtractParagraphTexts(byte[] docxBytes)
    {
        using var ms = new MemoryStream(docxBytes, writable: false);
        using var doc = WordprocessingDocument.Open(ms, false);
        Body body = doc.MainDocumentPart!.Document!.Body!;

        var result = new List<string>();
        foreach (Paragraph p in body.Descendants<Paragraph>())
        {
            var sb = new StringBuilder();
            foreach (OpenXmlElement node in p.Descendants())
            {
                if (node.Ancestors<Deleted>().Any() || node.Ancestors<DeletedRun>().Any())
                {
                    continue;
                }

                switch (node)
                {
                    case Text t:
                        sb.Append(t.Text);
                        break;
                    case TabChar:
                        sb.Append('\t');
                        break;
                    case Break:
                    case CarriageReturn:
                        sb.Append('\n');
                        break;
                }
            }

            result.Add(sb.ToString());
        }

        return result;
    }

    private static byte[] CorruptEntryInZip(byte[] zipBytes, string entryPath, string replacementContent)
    {
        using var ms = new MemoryStream();
        ms.Write(zipBytes, 0, zipBytes.Length);
        ms.Position = 0;

        using (var zip = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            zip.GetEntry(entryPath)?.Delete();
            ZipArchiveEntry entry = zip.CreateEntry(entryPath);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(replacementContent);
        }

        return ms.ToArray();
    }

    private static byte[] BuildRichDocxWithImage(byte[] pngBytes)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            MainDocumentPart mainPart = doc.AddMainDocumentPart();
            ImagePart imagePart = mainPart.AddImagePart(ImagePartType.Png);
            using (var imgStream = new MemoryStream(pngBytes))
            {
                imagePart.FeedData(imgStream);
            }

            string relId = mainPart.GetIdOfPart(imagePart);

            var stylesPart = mainPart.AddNewPart<StyleDefinitionsPart>();
            stylesPart.Styles = new Styles(
                new Style(new StyleName { Val = "heading 1" }) { Type = StyleValues.Paragraph, StyleId = "Heading1" },
                new Style(new StyleName { Val = "Quote" }) { Type = StyleValues.Paragraph, StyleId = "Quote" });
            stylesPart.Styles.Save();

            var drawing = new Drawing(
                new DW.Inline(
                    new DW.Extent { Cx = 95250L, Cy = 95250L },
                    new DW.DocProperties { Id = 1U, Name = "Logo", Description = "Pixel Logo" },
                    new A.Graphic(
                        new A.GraphicData(
                            new PIC.Picture(
                                new PIC.NonVisualPictureProperties(
                                    new PIC.NonVisualDrawingProperties { Id = 0U, Name = "pixel.png" },
                                    new PIC.NonVisualPictureDrawingProperties()),
                                new PIC.BlipFill(
                                    new A.Blip { Embed = relId },
                                    new A.Stretch(new A.FillRectangle())),
                                new PIC.ShapeProperties()))
                        { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })));

            var body = new Body(
                new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = "Heading1" }),
                    new Run(new Text("Executive Summary"))),
                new Paragraph(
                    new Run(new Text("<script>alert(\"xss\")</script> & 1 < 2 ")),
                    new Run(new RunProperties(new Bold()), new Text("Important")),
                    new Run(new Text(" ")),
                    new Run(new RunProperties(new Italic()), new Text("Note")),
                    new Run(new Text(" ")),
                    new Run(new RunProperties(new RunFonts { Ascii = "Consolas" }), new Text("code()"))),
                new Paragraph(
                    new ParagraphProperties(new ParagraphStyleId { Val = "Quote" }),
                    new Run(new Text("A quote block"))),
                new Paragraph(new Run(drawing)),
                new Table(
                    new TableRow(
                        new TableCell(new Paragraph(new Run(new Text("Column A")))),
                        new TableCell(new Paragraph(new Run(new Text("Column B"))))),
                    new TableRow(
                        new TableCell(new Paragraph(new Run(new Text("Cell 1")))),
                        new TableCell(new Paragraph(new Run(new Text("Cell 2")))))));

            mainPart.Document = new Document(body);
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private static byte[] BuildDocxWithNestedTable()
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            MainDocumentPart mainPart = doc.AddMainDocumentPart();
            var innerTable = new Table(
                new TableRow(
                    new TableCell(new Paragraph(new Run(new Text("Inner Cell A1")))),
                    new TableCell(new Paragraph(new Run(new Text("Inner Cell B1"))))),
                new TableRow(
                    new TableCell(new Paragraph(new Run(new Text("Inner Cell A2")))),
                    new TableCell(new Paragraph(new Run(new Text("Inner Cell B2"))))));

            var outerTable = new Table(
                new TableRow(
                    new TableCell(new Paragraph(new Run(new Text("Outer Header")))),
                    new TableCell(new Paragraph(new Run(new Text("Nested Container"))))),
                new TableRow(
                    new TableCell(new Paragraph(new Run(new Text("Outer Cell")))),
                    new TableCell(innerTable, new Paragraph())));

            mainPart.Document = new Document(new Body(outerTable));
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
