using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace DocuLife.Core.Formats;

public interface IDocumentFormatConverter
{
    byte[] CreateBlankDocx();
    byte[] ImportToDocx(string filePath);
    byte[] ImportBytesToDocx(ReadOnlyMemory<byte> bytes, string extension);
    bool ValidateDocx(ReadOnlyMemory<byte> docxBytes, out string? error);
    string ExportToPlainText(ReadOnlyMemory<byte> docxBytes);
    string ExportToMarkdown(ReadOnlyMemory<byte> docxBytes);
    string ExportToHtml(ReadOnlyMemory<byte> docxBytes, string? title = null);
}

public sealed partial class OpenXmlDocumentConverter : IDocumentFormatConverter
{
    private static readonly HashSet<string> MonospaceFonts = new(StringComparer.OrdinalIgnoreCase)
    {
        "Consolas",
        "Courier New",
        "Courier",
        "Liberation Mono",
        "DejaVu Sans Mono",
        "Cascadia Mono",
        "Cascadia Code",
        "Menlo",
        "Monaco",
        "monospace"
    };

    private static readonly char[] Windows1252Upper =
    [
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178'
    ];

    public byte[] CreateBlankDocx()
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            AddDefaultStyles(mainPart);

            var body = new Body(
                new Paragraph(),
                CreateUsLetterSectionProperties());

            mainPart.Document = new Document(body);
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    public byte[] ImportToDocx(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        byte[] bytes = File.ReadAllBytes(filePath);
        string ext = Path.GetExtension(filePath);
        return ImportBytesToDocx(bytes, ext);
    }

    public byte[] ImportBytesToDocx(ReadOnlyMemory<byte> bytes, string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extension);
        string normalized = extension.StartsWith('.')
            ? extension.Trim().ToLowerInvariant()
            : "." + extension.Trim().ToLowerInvariant();

        return normalized switch
        {
            ".docx" => ValidateAndPassthroughDocx(bytes),
            ".txt" => ImportPlainTextToDocx(DecodeUtf8Text(bytes.Span)),
            ".md" => ImportMarkdownToDocx(DecodeUtf8Text(bytes.Span)),
            ".rtf" => ImportRtfToDocx(bytes.Span),
            _ => throw new NotSupportedException($"Unsupported document format '{extension}'.")
        };
    }

    public bool ValidateDocx(ReadOnlyMemory<byte> docxBytes, out string? error)
    {
        error = null;
        if (docxBytes.IsEmpty)
        {
            error = "Document is empty.";
            return false;
        }

        try
        {
            using var ms = new MemoryStream(docxBytes.ToArray(), writable: false);
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: true))
            {
                if (zip.Entries.Count == 0)
                {
                    error = "DOCX archive contains no entries.";
                    return false;
                }
            }

            ms.Position = 0;
            using var doc = WordprocessingDocument.Open(ms, false);
            MainDocumentPart? mainPart = doc.MainDocumentPart;
            if (mainPart is null)
            {
                error = "DOCX package does not contain a main document part.";
                return false;
            }

            Document? document = mainPart.Document;
            if (document?.Body is null)
            {
                error = "DOCX main document does not contain a body.";
                return false;
            }

            // Force XML traversal of body and core parts if present to catch truncated/malformed XML.
            _ = document.Body.ChildElements.Count;
            if (mainPart.StyleDefinitionsPart is { } stylesPart)
            {
                _ = stylesPart.Styles?.ChildElements.Count;
            }
            if (mainPart.NumberingDefinitionsPart is { } numberingPart)
            {
                _ = numberingPart.Numbering?.ChildElements.Count;
            }
            if (mainPart.FootnotesPart is { } footnotesPart)
            {
                _ = footnotesPart.Footnotes?.ChildElements.Count;
            }
            if (mainPart.EndnotesPart is { } endnotesPart)
            {
                _ = endnotesPart.Endnotes?.ChildElements.Count;
            }
            foreach (HeaderPart headerPart in mainPart.HeaderParts)
            {
                _ = headerPart.Header?.ChildElements.Count;
            }
            foreach (FooterPart footerPart in mainPart.FooterParts)
            {
                _ = footerPart.Footer?.ChildElements.Count;
            }

            return true;
        }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or XmlException or IOException or FormatException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    public string ExportToPlainText(ReadOnlyMemory<byte> docxBytes)
    {
        using var ms = OpenValidatedStream(docxBytes);
        using var doc = WordprocessingDocument.Open(ms, false);
        Body body = doc.MainDocumentPart!.Document!.Body!;

        var lines = new List<string>();
        foreach (OpenXmlElement element in body.ChildElements)
        {
            AppendPlainTextElement(element, lines);
        }

        return string.Join('\n', lines);
    }

    public string ExportToMarkdown(ReadOnlyMemory<byte> docxBytes)
    {
        using var ms = OpenValidatedStream(docxBytes);
        using var doc = WordprocessingDocument.Open(ms, false);
        MainDocumentPart mainPart = doc.MainDocumentPart!;
        Body body = mainPart.Document!.Body!;
        var context = new ExportContext(mainPart);

        var blocks = new List<string>();
        var listLines = new List<string>();

        void FlushList()
        {
            if (listLines.Count > 0)
            {
                blocks.Add(string.Join('\n', listLines));
                listLines.Clear();
            }
        }

        foreach (OpenXmlElement element in body.ChildElements)
        {
            foreach (OpenXmlElement block in UnwrapBlockContainers(element))
            {
                if (block is Paragraph p)
                {
                    if (TryFormatMarkdownListItem(p, context, out string listItem))
                    {
                        listLines.Add(listItem);
                        continue;
                    }

                    FlushList();
                    string formatted = FormatMarkdownParagraph(p, context);
                    if (!string.IsNullOrEmpty(formatted))
                    {
                        blocks.Add(formatted);
                    }
                }
                else if (block is Table table)
                {
                    FlushList();
                    string gfm = FormatMarkdownTable(table, context);
                    if (!string.IsNullOrEmpty(gfm))
                    {
                        blocks.Add(gfm);
                    }
                }
            }
        }

        FlushList();
        return string.Join("\n\n", blocks);
    }

    public string ExportToHtml(ReadOnlyMemory<byte> docxBytes, string? title = null)
    {
        using var ms = OpenValidatedStream(docxBytes);
        using var doc = WordprocessingDocument.Open(ms, false);
        MainDocumentPart mainPart = doc.MainDocumentPart!;
        Body body = mainPart.Document!.Body!;
        var context = new ExportContext(mainPart);

        string safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Document" : title.Trim());
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />");
        sb.Append("  <title>").Append(safeTitle).AppendLine("</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    body { font-family: Calibri, \"Segoe UI\", system-ui, sans-serif; line-height: 1.5; color: #1f2328; background: #ffffff; margin: 2rem auto; max-width: 816px; padding: 0 1.5rem; }");
        sb.AppendLine("    h1, h2, h3, h4, h5, h6 { margin-top: 1.25em; margin-bottom: 0.5em; font-weight: 600; line-height: 1.25; }");
        sb.AppendLine("    p { margin: 0 0 0.75em 0; }");
        sb.AppendLine("    blockquote { margin: 0.75em 0; padding: 0.25em 1em; border-left: 3px solid #d0d7de; color: #57606a; }");
        sb.AppendLine("    code { font-family: Consolas, \"Courier New\", monospace; background: #f6f8fa; padding: 0.1em 0.35em; border-radius: 3px; font-size: 0.92em; }");
        sb.AppendLine("    table { border-collapse: collapse; width: 100%; margin: 1em 0; }");
        sb.AppendLine("    th, td { border: 1px solid #d0d7de; padding: 0.45em 0.7em; text-align: left; vertical-align: top; }");
        sb.AppendLine("    th { background: #f6f8fa; font-weight: 600; }");
        sb.AppendLine("    ul, ol { margin: 0.5em 0 0.75em 0; padding-left: 1.75em; }");
        sb.AppendLine("    img { max-width: 100%; height: auto; }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");

        bool inList = false;
        bool inOrderedList = false;

        void CloseList()
        {
            if (inList)
            {
                sb.AppendLine(inOrderedList ? "  </ol>" : "  </ul>");
                inList = false;
            }
        }

        foreach (OpenXmlElement element in body.ChildElements)
        {
            foreach (OpenXmlElement block in UnwrapBlockContainers(element))
            {
                if (block is Paragraph p)
                {
                    if (TryGetListInfo(p, context, out bool ordered, out _))
                    {
                        if (!inList || inOrderedList != ordered)
                        {
                            CloseList();
                            sb.AppendLine(ordered ? "  <ol>" : "  <ul>");
                            inList = true;
                            inOrderedList = ordered;
                        }

                        string inner = FormatHtmlParagraphInlines(p, context);
                        sb.Append("    <li>").Append(inner).AppendLine("</li>");
                        continue;
                    }

                    CloseList();
                    AppendHtmlParagraph(p, context, sb);
                }
                else if (block is Table table)
                {
                    CloseList();
                    AppendHtmlTable(table, context, sb);
                }
            }
        }

        CloseList();
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private byte[] ValidateAndPassthroughDocx(ReadOnlyMemory<byte> bytes)
    {
        if (!ValidateDocx(bytes, out string? error))
        {
            throw new InvalidDataException(error ?? "Invalid .docx document.");
        }

        return bytes.ToArray();
    }

    private MemoryStream OpenValidatedStream(ReadOnlyMemory<byte> docxBytes)
    {
        if (!ValidateDocx(docxBytes, out string? error))
        {
            throw new InvalidDataException(error ?? "Invalid .docx document.");
        }

        return new MemoryStream(docxBytes.ToArray(), writable: false);
    }

    private static string DecodeUtf8Text(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        return Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static byte[] ImportPlainTextToDocx(string text)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            AddDefaultStyles(mainPart);

            var body = new Body();
            string[] lines = text.Split('\n');
            foreach (string line in lines)
            {
                var p = new Paragraph();
                if (line.Length > 0)
                {
                    p.AppendChild(new Run(CreatePreservedText(line)));
                }

                body.AppendChild(p);
            }

            if (lines.Length == 0)
            {
                body.AppendChild(new Paragraph());
            }

            body.AppendChild(CreateUsLetterSectionProperties());
            mainPart.Document = new Document(body);
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private static byte[] ImportMarkdownToDocx(string markdown)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            AddDefaultStyles(mainPart);
            AddDefaultNumbering(mainPart);

            var body = new Body();
            string[] lines = markdown.Split('\n');
            int i = 0;

            while (i < lines.Length)
            {
                string line = lines[i];

                if (string.IsNullOrWhiteSpace(line))
                {
                    i++;
                    continue;
                }

                string trimmedStart = line.TrimStart();

                // Fenced code block
                if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
                {
                    i++;
                    while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                    {
                        var codePara = new Paragraph(
                            new ParagraphProperties(
                                new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = "F6F8FA" },
                                new SpacingBetweenLines { Before = "0", After = "40" }));
                        var run = new Run(
                            new RunProperties(
                                new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas", ComplexScript = "Consolas" },
                                new FontSize { Val = "20" }),
                            CreatePreservedText(lines[i]));
                        codePara.AppendChild(run);
                        body.AppendChild(codePara);
                        i++;
                    }

                    if (i < lines.Length)
                    {
                        i++;
                    }
                    continue;
                }

                // ATX Heading (# .. ######)
                Match headingMatch = HeadingRegex().Match(trimmedStart);
                if (headingMatch.Success)
                {
                    int level = headingMatch.Groups[1].Value.Length;
                    string content = headingMatch.Groups[2].Value.Trim();
                    string sizeHalfPts = level switch
                    {
                        1 => "40",
                        2 => "32",
                        3 => "28",
                        4 => "24",
                        5 => "22",
                        _ => "20"
                    };

                    var p = new Paragraph(
                        new ParagraphProperties(
                            new ParagraphStyleId { Val = $"Heading{level}" },
                            new SpacingBetweenLines { Before = "200", After = "80" }));
                    AppendMarkdownInlines(
                        p,
                        content,
                        mainPart,
                        new InlineFormatState(Bold: true, FontSizeHalfPoints: sizeHalfPts));
                    body.AppendChild(p);
                    i++;
                    continue;
                }

                // Horizontal rule
                if (HorizontalRuleRegex().IsMatch(trimmedStart))
                {
                    var hr = new Paragraph(
                        new ParagraphProperties(
                            new ParagraphBorders(
                                new BottomBorder { Val = BorderValues.Single, Size = 6, Space = 1, Color = "D0D7DE" })));
                    body.AppendChild(hr);
                    i++;
                    continue;
                }

                // Blockquote
                if (trimmedStart.StartsWith('>'))
                {
                    var quoteParts = new List<string>();
                    while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                    {
                        string q = lines[i].TrimStart()[1..].TrimStart();
                        quoteParts.Add(q);
                        i++;
                    }

                    var p = new Paragraph(
                        new ParagraphProperties(
                            new ParagraphStyleId { Val = "Quote" },
                            new Indentation { Left = "720" },
                            new ParagraphBorders(
                                new LeftBorder { Val = BorderValues.Single, Size = 12, Space = 8, Color = "D0D7DE" })));
                    AppendMarkdownInlines(
                        p,
                        string.Join(" ", quoteParts),
                        mainPart,
                        new InlineFormatState(Italic: true, ColorHex: "57606A"));
                    body.AppendChild(p);
                    continue;
                }

                // Unordered list item
                Match bulletMatch = BulletListRegex().Match(line);
                if (bulletMatch.Success)
                {
                    int level = Math.Min(8, bulletMatch.Groups[1].Value.Length / 2);
                    var p = new Paragraph(
                        new ParagraphProperties(
                            new NumberingProperties(
                                new NumberingLevelReference { Val = level },
                                new NumberingId { Val = 1 })));
                    AppendMarkdownInlines(p, bulletMatch.Groups[2].Value, mainPart, default);
                    body.AppendChild(p);
                    i++;
                    continue;
                }

                // Ordered list item
                Match orderedMatch = OrderedListRegex().Match(line);
                if (orderedMatch.Success)
                {
                    int level = Math.Min(8, orderedMatch.Groups[1].Value.Length / 2);
                    var p = new Paragraph(
                        new ParagraphProperties(
                            new NumberingProperties(
                                new NumberingLevelReference { Val = level },
                                new NumberingId { Val = 2 })));
                    AppendMarkdownInlines(p, orderedMatch.Groups[2].Value, mainPart, default);
                    body.AppendChild(p);
                    i++;
                    continue;
                }

                // Normal paragraph (consume consecutive plain lines)
                var paraParts = new List<string>();
                while (i < lines.Length)
                {
                    string cur = lines[i];
                    if (string.IsNullOrWhiteSpace(cur))
                    {
                        break;
                    }

                    string curTrim = cur.TrimStart();
                    if (curTrim.StartsWith("```", StringComparison.Ordinal) ||
                        curTrim.StartsWith('>') ||
                        HeadingRegex().IsMatch(curTrim) ||
                        HorizontalRuleRegex().IsMatch(curTrim) ||
                        BulletListRegex().IsMatch(cur) ||
                        OrderedListRegex().IsMatch(cur))
                    {
                        break;
                    }

                    paraParts.Add(cur.TrimEnd());
                    i++;
                }

                var normalPara = new Paragraph();
                AppendMarkdownInlines(normalPara, string.Join(" ", paraParts), mainPart, default);
                body.AppendChild(normalPara);
            }

            if (body.ChildElements.Count == 0)
            {
                body.AppendChild(new Paragraph());
            }

            body.AppendChild(CreateUsLetterSectionProperties());
            mainPart.Document = new Document(body);
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private static byte[] ImportRtfToDocx(ReadOnlySpan<byte> bytes)
    {
        string rtf = Encoding.Latin1.GetString(bytes);
        int start = 0;
        while (start < rtf.Length && char.IsWhiteSpace(rtf[start]))
        {
            start++;
        }

        if (start >= rtf.Length || !rtf.AsSpan(start).StartsWith("{\\rtf", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Document is not a valid RTF file.");
        }

        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
        {
            var mainPart = doc.AddMainDocumentPart();
            AddDefaultStyles(mainPart);

            var body = new Body();
            var paragraphs = ParseRtfParagraphs(rtf[start..]);
            foreach (List<RtfSegment> paraSegments in paragraphs)
            {
                var p = new Paragraph();
                foreach (RtfSegment seg in paraSegments)
                {
                    if (seg.IsTab)
                    {
                        p.AppendChild(new Run(CreateRtfRunProperties(seg.Format), new TabChar()));
                    }
                    else if (seg.IsLineBreak)
                    {
                        p.AppendChild(new Run(CreateRtfRunProperties(seg.Format), new Break()));
                    }
                    else if (!string.IsNullOrEmpty(seg.Text))
                    {
                        p.AppendChild(new Run(CreateRtfRunProperties(seg.Format), CreatePreservedText(seg.Text)));
                    }
                }

                body.AppendChild(p);
            }

            if (body.ChildElements.Count == 0)
            {
                body.AppendChild(new Paragraph());
            }

            body.AppendChild(CreateUsLetterSectionProperties());
            mainPart.Document = new Document(body);
            mainPart.Document.Save();
        }

        return ms.ToArray();
    }

    private static List<List<RtfSegment>> ParseRtfParagraphs(string rtf)
    {
        var skipDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fonttbl", "colortbl", "stylesheet", "info", "pict", "object",
            "header", "footer", "headerl", "headerr", "headerf",
            "footerl", "footerr", "footerf", "footnote",
            "listtable", "listoverridetable", "revtbl", "rsidtbl",
            "themedata", "colorschememapping", "latentstyles",
            "datastore", "xmlnstbl", "fldinst", "mmathPr", "shppict", "nonshppict"
        };

        var stack = new Stack<RtfState>();
        var current = new RtfState();
        var paragraphs = new List<List<RtfSegment>>();
        var currentPara = new List<RtfSegment>();
        var textBuffer = new StringBuilder();

        void FlushText()
        {
            if (textBuffer.Length > 0)
            {
                currentPara.Add(new RtfSegment(textBuffer.ToString(), current.ToFormat(), false, false));
                textBuffer.Clear();
            }
        }

        int i = 0;
        int len = rtf.Length;
        int skipAnsiChars = 0;

        while (i < len)
        {
            char ch = rtf[i];

            if (ch == '{')
            {
                FlushText();
                stack.Push(current.Clone());
                i++;
                continue;
            }

            if (ch == '}')
            {
                FlushText();
                if (stack.Count > 0)
                {
                    current = stack.Pop();
                }

                skipAnsiChars = 0;
                i++;
                if (stack.Count == 0)
                {
                    break;
                }
                continue;
            }

            if (ch == '\r' || ch == '\n')
            {
                i++;
                continue;
            }

            if (ch == '\\')
            {
                i++;
                if (i >= len)
                {
                    break;
                }

                char next = rtf[i];
                if (next == '*')
                {
                    current.SkipGroup = true;
                    i++;
                    continue;
                }

                if (next == '\\' || next == '{' || next == '}')
                {
                    i++;
                    if (!current.SkipGroup)
                    {
                        if (skipAnsiChars > 0)
                        {
                            skipAnsiChars--;
                        }
                        else
                        {
                            textBuffer.Append(next);
                        }
                    }
                    continue;
                }

                if (next == '~')
                {
                    i++;
                    if (!current.SkipGroup && skipAnsiChars == 0)
                    {
                        textBuffer.Append('\u00A0');
                    }
                    else if (skipAnsiChars > 0)
                    {
                        skipAnsiChars--;
                    }
                    continue;
                }

                if (next == '_')
                {
                    i++;
                    if (!current.SkipGroup && skipAnsiChars == 0)
                    {
                        textBuffer.Append('-');
                    }
                    else if (skipAnsiChars > 0)
                    {
                        skipAnsiChars--;
                    }
                    continue;
                }

                if (next == '-')
                {
                    i++;
                    continue;
                }

                if (next == '\'')
                {
                    i++;
                    if (i + 1 < len && TryParseHexByte(rtf[i], rtf[i + 1], out byte b))
                    {
                        i += 2;
                        if (skipAnsiChars > 0)
                        {
                            skipAnsiChars--;
                        }
                        else if (!current.SkipGroup)
                        {
                            textBuffer.Append(DecodeWindows1252Byte(b));
                        }
                    }
                    continue;
                }

                if (next == '\r' || next == '\n')
                {
                    // \<newline> in RTF is equivalent to \par
                    i++;
                    if (!current.SkipGroup)
                    {
                        FlushText();
                        paragraphs.Add(currentPara);
                        currentPara = [];
                    }
                    continue;
                }

                // Control word
                int wordStart = i;
                while (i < len && char.IsAsciiLetter(rtf[i]))
                {
                    i++;
                }

                if (i == wordStart)
                {
                    // Non-letter control symbol, skip
                    i++;
                    continue;
                }

                string word = rtf[wordStart..i];
                int? param = null;
                if (i < len && (rtf[i] == '-' || char.IsAsciiDigit(rtf[i])))
                {
                    int numStart = i;
                    if (rtf[i] == '-')
                    {
                        i++;
                    }
                    while (i < len && char.IsAsciiDigit(rtf[i]))
                    {
                        i++;
                    }
                    if (int.TryParse(rtf.AsSpan(numStart, i - numStart), out int parsed))
                    {
                        param = parsed;
                    }
                }

                // Single optional delimiter space after control word
                if (i < len && rtf[i] == ' ')
                {
                    i++;
                }

                if (skipDestinations.Contains(word))
                {
                    current.SkipGroup = true;
                    continue;
                }

                if (current.SkipGroup)
                {
                    continue;
                }

                switch (word)
                {
                    case "par":
                        FlushText();
                        paragraphs.Add(currentPara);
                        currentPara = [];
                        break;
                    case "line":
                        FlushText();
                        currentPara.Add(new RtfSegment(string.Empty, current.ToFormat(), false, true));
                        break;
                    case "tab":
                        FlushText();
                        currentPara.Add(new RtfSegment(string.Empty, current.ToFormat(), true, false));
                        break;
                    case "b":
                        FlushText();
                        current.Bold = param != 0;
                        break;
                    case "i":
                        FlushText();
                        current.Italic = param != 0;
                        break;
                    case "ul":
                        FlushText();
                        current.Underline = param != 0;
                        break;
                    case "ulnone":
                        FlushText();
                        current.Underline = false;
                        break;
                    case "strike":
                        FlushText();
                        current.Strike = param != 0;
                        break;
                    case "plain":
                        FlushText();
                        current.Bold = false;
                        current.Italic = false;
                        current.Underline = false;
                        current.Strike = false;
                        current.FontSizeHalfPoints = null;
                        break;
                    case "fs":
                        if (param is > 0)
                        {
                            FlushText();
                            current.FontSizeHalfPoints = param;
                        }
                        break;
                    case "uc":
                        current.UnicodeSkipCount = Math.Max(0, param ?? 1);
                        break;
                    case "u":
                        if (param.HasValue)
                        {
                            int codePoint = param.Value < 0 ? param.Value + 65536 : param.Value;
                            if (codePoint is >= 0 and <= 0x10FFFF && codePoint is not (>= 0xD800 and <= 0xDFFF))
                            {
                                textBuffer.Append(char.ConvertFromUtf32(codePoint));
                            }
                            else if (codePoint is >= 0xD800 and <= 0xDFFF)
                            {
                                textBuffer.Append((char)codePoint);
                            }
                            skipAnsiChars = current.UnicodeSkipCount;
                        }
                        break;
                    case "emdash":
                        textBuffer.Append('\u2014');
                        break;
                    case "endash":
                        textBuffer.Append('\u2013');
                        break;
                    case "lquote":
                        textBuffer.Append('\u2018');
                        break;
                    case "rquote":
                        textBuffer.Append('\u2019');
                        break;
                    case "ldblquote":
                        textBuffer.Append('\u201C');
                        break;
                    case "rdblquote":
                        textBuffer.Append('\u201D');
                        break;
                    case "bullet":
                        textBuffer.Append('\u2022');
                        break;
                }

                continue;
            }

            i++;
            if (current.SkipGroup)
            {
                continue;
            }

            if (skipAnsiChars > 0)
            {
                skipAnsiChars--;
                continue;
            }

            textBuffer.Append(ch);
        }

        FlushText();
        if (currentPara.Count > 0 || paragraphs.Count == 0)
        {
            paragraphs.Add(currentPara);
        }

        return paragraphs;
    }

    private static bool TryParseHexByte(char hi, char lo, out byte value)
    {
        int h = HexVal(hi);
        int l = HexVal(lo);
        if (h < 0 || l < 0)
        {
            value = 0;
            return false;
        }

        value = (byte)((h << 4) | l);
        return true;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };

    private static char DecodeWindows1252Byte(byte b)
    {
        if (b is >= 0x80 and <= 0x9F)
        {
            return Windows1252Upper[b - 0x80];
        }

        return (char)b;
    }

    private static RunProperties CreateRtfRunProperties(InlineFormatState format)
    {
        var rp = new RunProperties();
        if (format.Bold) rp.AppendChild(new Bold());
        if (format.Italic) rp.AppendChild(new Italic());
        if (format.Underline) rp.AppendChild(new Underline { Val = UnderlineValues.Single });
        if (format.Strike) rp.AppendChild(new Strike());
        if (!string.IsNullOrEmpty(format.FontSizeHalfPoints))
        {
            rp.AppendChild(new FontSize { Val = format.FontSizeHalfPoints });
            rp.AppendChild(new FontSizeComplexScript { Val = format.FontSizeHalfPoints });
        }

        return rp;
    }

    private static void AppendMarkdownInlines(
        Paragraph paragraph,
        string text,
        MainDocumentPart mainPart,
        InlineFormatState baseFormat)
    {
        int i = 0;
        var buffer = new StringBuilder();

        void FlushBuffer(InlineFormatState fmt)
        {
            if (buffer.Length == 0) return;
            paragraph.AppendChild(CreateFormattedRun(buffer.ToString(), fmt));
            buffer.Clear();
        }

        while (i < text.Length)
        {
            // Escaped character
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                buffer.Append(text[i + 1]);
                i += 2;
                continue;
            }

            // Link [label](url)
            if (text[i] == '[')
            {
                int closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < text.Length && text[closeBracket + 1] == '(')
                {
                    int closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 2)
                    {
                        string linkText = text[(i + 1)..closeBracket];
                        string url = text[(closeBracket + 2)..closeParen].Trim();
                        FlushBuffer(baseFormat);

                        var linkRun = CreateFormattedRun(
                            linkText,
                            baseFormat with { Underline = true, ColorHex = "0563C1" });

                        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                        {
                            var rel = mainPart.AddHyperlinkRelationship(uri, true);
                            paragraph.AppendChild(new Hyperlink(linkRun) { Id = rel.Id });
                        }
                        else
                        {
                            paragraph.AppendChild(linkRun);
                        }

                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            // Inline code `...`
            if (text[i] == '`')
            {
                int end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushBuffer(baseFormat);
                    string code = text[(i + 1)..end];
                    paragraph.AppendChild(CreateFormattedRun(code, baseFormat with { Code = true }));
                    i = end + 1;
                    continue;
                }
            }

            // Bold **...** or __...__
            if (i + 1 < text.Length && ((text[i] == '*' && text[i + 1] == '*') || (text[i] == '_' && text[i + 1] == '_')))
            {
                string marker = text.Substring(i, 2);
                int end = text.IndexOf(marker, i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushBuffer(baseFormat);
                    string inner = text[(i + 2)..end];
                    AppendMarkdownInlines(paragraph, inner, mainPart, baseFormat with { Bold = true });
                    i = end + 2;
                    continue;
                }
            }

            // Strikethrough ~~...~~
            if (i + 1 < text.Length && text[i] == '~' && text[i + 1] == '~')
            {
                int end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushBuffer(baseFormat);
                    string inner = text[(i + 2)..end];
                    AppendMarkdownInlines(paragraph, inner, mainPart, baseFormat with { Strike = true });
                    i = end + 2;
                    continue;
                }
            }

            // Italic *...* or _..._
            if ((text[i] == '*' || text[i] == '_') &&
                !(text[i] == '_' && i > 0 && char.IsLetterOrDigit(text[i - 1])))
            {
                char marker = text[i];
                int end = text.IndexOf(marker, i + 1);
                if (end > i + 1 && !(marker == '_' && end + 1 < text.Length && char.IsLetterOrDigit(text[end + 1])))
                {
                    FlushBuffer(baseFormat);
                    string inner = text[(i + 1)..end];
                    AppendMarkdownInlines(paragraph, inner, mainPart, baseFormat with { Italic = true });
                    i = end + 1;
                    continue;
                }
            }

            buffer.Append(text[i]);
            i++;
        }

        FlushBuffer(baseFormat);
    }

    private static Run CreateFormattedRun(string text, InlineFormatState format)
    {
        var rp = new RunProperties();
        if (format.Bold) rp.AppendChild(new Bold());
        if (format.Italic) rp.AppendChild(new Italic());
        if (format.Underline) rp.AppendChild(new Underline { Val = UnderlineValues.Single });
        if (format.Strike) rp.AppendChild(new Strike());
        if (format.Code)
        {
            rp.AppendChild(new RunFonts { Ascii = "Consolas", HighAnsi = "Consolas", ComplexScript = "Consolas" });
            rp.AppendChild(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = "F6F8FA" });
        }
        if (!string.IsNullOrEmpty(format.ColorHex))
        {
            rp.AppendChild(new Color { Val = format.ColorHex });
        }
        if (!string.IsNullOrEmpty(format.FontSizeHalfPoints))
        {
            rp.AppendChild(new FontSize { Val = format.FontSizeHalfPoints });
            rp.AppendChild(new FontSizeComplexScript { Val = format.FontSizeHalfPoints });
        }

        return new Run(rp, CreatePreservedText(text));
    }

    private static Text CreatePreservedText(string value) =>
        new(SanitizeXmlText(value)) { Space = SpaceProcessingModeValues.Preserve };

    private static string SanitizeXmlText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        bool needsSanitize = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }
                needsSanitize = true;
                break;
            }

            if (char.IsLowSurrogate(c) || !XmlConvert.IsXmlChar(c))
            {
                needsSanitize = true;
                break;
            }
        }

        if (!needsSanitize)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(value[i + 1]);
                    i++;
                }
                continue;
            }

            if (!char.IsLowSurrogate(c) && XmlConvert.IsXmlChar(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static void AddDefaultStyles(MainDocumentPart mainPart)
    {
        var stylesPart = mainPart.AddNewPart<StyleDefinitionsPart>();
        var styles = new Styles(
            new DocDefaults(
                new RunPropertiesDefault(
                    new RunPropertiesBaseStyle(
                        new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", ComplexScript = "Calibri" },
                        new FontSize { Val = "22" },
                        new FontSizeComplexScript { Val = "22" })),
                new ParagraphPropertiesDefault(
                    new ParagraphPropertiesBaseStyle(
                        new SpacingBetweenLines { After = "160", Line = "259", LineRule = LineSpacingRuleValues.Auto }))),
            new Style(
                new StyleName { Val = "Normal" },
                new PrimaryStyle())
            {
                Type = StyleValues.Paragraph,
                StyleId = "Normal",
                Default = true
            });

        for (int level = 1; level <= 6; level++)
        {
            styles.AppendChild(new Style(
                new StyleName { Val = $"heading {level}" },
                new BasedOn { Val = "Normal" },
                new NextParagraphStyle { Val = "Normal" },
                new PrimaryStyle())
            {
                Type = StyleValues.Paragraph,
                StyleId = $"Heading{level}"
            });
        }

        styles.AppendChild(new Style(
            new StyleName { Val = "Quote" },
            new BasedOn { Val = "Normal" },
            new PrimaryStyle())
        {
            Type = StyleValues.Paragraph,
            StyleId = "Quote"
        });

        stylesPart.Styles = styles;
        stylesPart.Styles.Save();
    }

    private static void AddDefaultNumbering(MainDocumentPart mainPart)
    {
        var numberingPart = mainPart.AddNewPart<NumberingDefinitionsPart>();
        var bulletLevels = Enumerable.Range(0, 9).Select(lvl =>
            new Level(
                new StartNumberingValue { Val = 1 },
                new NumberingFormat { Val = NumberFormatValues.Bullet },
                new LevelText { Val = "\u2022" },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(
                    new Indentation { Left = ((lvl + 1) * 720).ToString(), Hanging = "360" }))
            {
                LevelIndex = lvl
            });

        var decimalLevels = Enumerable.Range(0, 9).Select(lvl =>
            new Level(
                new StartNumberingValue { Val = 1 },
                new NumberingFormat { Val = NumberFormatValues.Decimal },
                new LevelText { Val = $"%{lvl + 1}." },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(
                    new Indentation { Left = ((lvl + 1) * 720).ToString(), Hanging = "360" }))
            {
                LevelIndex = lvl
            });

        numberingPart.Numbering = new Numbering(
            new AbstractNum(bulletLevels) { AbstractNumberId = 1 },
            new AbstractNum(decimalLevels) { AbstractNumberId = 2 },
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = 1 },
            new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = 2 });
        numberingPart.Numbering.Save();
    }

    private static SectionProperties CreateUsLetterSectionProperties() =>
        new(
            new PageSize { Width = 12240U, Height = 15840U },
            new PageMargin { Top = 1440, Right = 1440U, Bottom = 1440, Left = 1440U, Header = 720U, Footer = 720U, Gutter = 0U });

    private static IEnumerable<OpenXmlElement> UnwrapBlockContainers(OpenXmlElement element)
    {
        if (element is SdtBlock sdt && sdt.SdtContentBlock is { } content)
        {
            foreach (OpenXmlElement child in content.ChildElements)
            {
                foreach (OpenXmlElement nested in UnwrapBlockContainers(child))
                {
                    yield return nested;
                }
            }
            yield break;
        }

        if (element is CustomXmlBlock customXml)
        {
            foreach (OpenXmlElement child in customXml.ChildElements)
            {
                foreach (OpenXmlElement nested in UnwrapBlockContainers(child))
                {
                    yield return nested;
                }
            }
            yield break;
        }

        yield return element;
    }

    private static void AppendPlainTextElement(OpenXmlElement element, List<string> lines)
    {
        foreach (OpenXmlElement block in UnwrapBlockContainers(element))
        {
            if (block is Paragraph p)
            {
                lines.Add(ExtractParagraphPlainText(p));
            }
            else if (block is Table table)
            {
                foreach (TableRow row in table.Elements<TableRow>())
                {
                    var cells = new List<string>();
                    foreach (TableCell cell in row.Elements<TableCell>())
                    {
                        var cellLines = new List<string>();
                        AppendPlainTextCell(cell, cellLines);
                        cells.Add(string.Join(" ", cellLines));
                    }
                    lines.Add(string.Join('\t', cells));
                }
            }
        }
    }

    private static void AppendPlainTextCell(TableCell cell, List<string> cellLines)
    {
        foreach (OpenXmlElement child in cell.ChildElements)
        {
            foreach (OpenXmlElement block in UnwrapBlockContainers(child))
            {
                if (block is Paragraph cp)
                {
                    cellLines.Add(ExtractParagraphPlainText(cp));
                }
                else if (block is Table nestedTable)
                {
                    AppendPlainTextElement(nestedTable, cellLines);
                }
            }
        }
    }

    private static string ExtractParagraphPlainText(Paragraph paragraph)
    {
        var sb = new StringBuilder();
        AppendPlainTextInlines(paragraph, sb);
        return sb.ToString();
    }

    private static void AppendPlainTextInlines(OpenXmlElement container, StringBuilder sb)
    {
        foreach (OpenXmlElement child in container.ChildElements)
        {
            switch (child)
            {
                case Deleted:
                case DeletedRun:
                    break;
                case Run r:
                    foreach (OpenXmlElement rc in r.ChildElements)
                    {
                        switch (rc)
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
                    break;
                case Hyperlink link:
                    AppendPlainTextInlines(link, sb);
                    break;
                case InsertedRun ins:
                    AppendPlainTextInlines(ins, sb);
                    break;
                case SdtRun sdt:
                    if (sdt.SdtContentRun is not null)
                    {
                        AppendPlainTextInlines(sdt.SdtContentRun, sb);
                    }
                    break;
                case SimpleField field:
                    AppendPlainTextInlines(field, sb);
                    break;
            }
        }
    }

    private static string FormatMarkdownParagraph(Paragraph paragraph, ExportContext context)
    {
        int headingLevel = GetHeadingLevel(paragraph, context);
        string inlineText = FormatMarkdownInlines(paragraph, context, suppressUnderline: headingLevel > 0);
        if (string.IsNullOrWhiteSpace(inlineText))
        {
            return string.Empty;
        }

        if (headingLevel > 0)
        {
            return $"{new string('#', headingLevel)} {inlineText.Trim()}";
        }

        if (IsQuoteParagraph(paragraph, context))
        {
            return $"> {inlineText.Trim()}";
        }

        return inlineText;
    }

    private static bool TryFormatMarkdownListItem(Paragraph paragraph, ExportContext context, out string line)
    {
        if (!TryGetListInfo(paragraph, context, out bool ordered, out int level))
        {
            line = string.Empty;
            return false;
        }

        string text = FormatMarkdownInlines(paragraph, context, suppressUnderline: false).Trim();
        string indent = new(' ', level * 2);
        string marker = ordered ? "1. " : "- ";
        line = $"{indent}{marker}{text}";
        return true;
    }

    private static string FormatMarkdownTable(Table table, ExportContext context)
    {
        var rows = table.Elements<TableRow>().ToList();
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var parsedRows = new List<List<string>>();
        int maxCols = 0;
        foreach (TableRow row in rows)
        {
            var cells = new List<string>();
            foreach (TableCell cell in row.Elements<TableCell>())
            {
                var cellParts = new List<string>();
                AppendMarkdownCellParts(cell, context, cellParts);
                string cellText = string.Join("<br>", cellParts).Replace("|", "\\|");
                cells.Add(cellText);
            }

            maxCols = Math.Max(maxCols, cells.Count);
            parsedRows.Add(cells);
        }

        if (maxCols == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (int r = 0; r < parsedRows.Count; r++)
        {
            var cells = parsedRows[r];
            while (cells.Count < maxCols)
            {
                cells.Add(string.Empty);
            }

            sb.Append("| ").Append(string.Join(" | ", cells)).Append(" |");
            if (r == 0)
            {
                sb.AppendLine();
                sb.Append("| ").Append(string.Join(" | ", Enumerable.Repeat("---", maxCols))).Append(" |");
            }

            if (r + 1 < parsedRows.Count)
            {
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static void AppendMarkdownCellParts(TableCell cell, ExportContext context, List<string> cellParts)
    {
        foreach (OpenXmlElement child in cell.ChildElements)
        {
            foreach (OpenXmlElement block in UnwrapBlockContainers(child))
            {
                if (block is Paragraph p)
                {
                    string md = FormatMarkdownInlines(p, context, suppressUnderline: false).Trim();
                    if (!string.IsNullOrEmpty(md))
                    {
                        cellParts.Add(md);
                    }
                }
                else if (block is Table nestedTable)
                {
                    foreach (TableRow nestedRow in nestedTable.Elements<TableRow>())
                    {
                        var rowCells = new List<string>();
                        foreach (TableCell nestedCell in nestedRow.Elements<TableCell>())
                        {
                            var nestedParts = new List<string>();
                            AppendMarkdownCellParts(nestedCell, context, nestedParts);
                            string text = string.Join(" ", nestedParts);
                            if (!string.IsNullOrEmpty(text))
                            {
                                rowCells.Add(text);
                            }
                        }

                        if (rowCells.Count > 0)
                        {
                            cellParts.Add(string.Join(" ; ", rowCells));
                        }
                    }
                }
            }
        }
    }

    private static string FormatMarkdownInlines(
        OpenXmlElement container,
        ExportContext context,
        bool suppressUnderline)
    {
        var sb = new StringBuilder();
        foreach (OpenXmlElement child in container.ChildElements)
        {
            switch (child)
            {
                case Deleted:
                case DeletedRun:
                    break;
                case Hyperlink link:
                    {
                        string linkText = FormatMarkdownInlines(link, context, suppressUnderline: true).Trim();
                        string? href = ResolveHyperlinkTarget(link, context);
                        if (!string.IsNullOrEmpty(linkText) && !string.IsNullOrEmpty(href))
                        {
                            sb.Append('[').Append(linkText).Append("](").Append(href).Append(')');
                        }
                        else
                        {
                            sb.Append(linkText);
                        }
                        break;
                    }
                case InsertedRun ins:
                    sb.Append(FormatMarkdownInlines(ins, context, suppressUnderline));
                    break;
                case SimpleField field:
                    sb.Append(FormatMarkdownInlines(field, context, suppressUnderline));
                    break;
                case SdtRun sdt when sdt.SdtContentRun is not null:
                    sb.Append(FormatMarkdownInlines(sdt.SdtContentRun, context, suppressUnderline));
                    break;
                case Run r:
                    sb.Append(FormatMarkdownRun(r, suppressUnderline));
                    break;
            }
        }

        return sb.ToString();
    }

    private static string FormatMarkdownRun(Run run, bool suppressUnderline)
    {
        var textSb = new StringBuilder();
        foreach (OpenXmlElement rc in run.ChildElements)
        {
            switch (rc)
            {
                case Text t:
                    textSb.Append(t.Text);
                    break;
                case TabChar:
                    textSb.Append('\t');
                    break;
                case Break:
                case CarriageReturn:
                    textSb.Append("  \n");
                    break;
            }
        }

        string raw = textSb.ToString();
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return raw;
        }

        RunProperties? rp = run.RunProperties;
        bool isCode = IsMonospaceRun(rp);
        bool isBold = IsFlagOn(rp?.Bold);
        bool isItalic = IsFlagOn(rp?.Italic);
        bool isStrike = IsFlagOn(rp?.Strike) || IsFlagOn(rp?.DoubleStrike);
        bool isUnderline = !suppressUnderline && rp?.Underline is { Val.Value: var u } && u != UnderlineValues.None;

        string leading = raw[..^raw.TrimStart().Length];
        string trailing = raw[raw.TrimEnd().Length..];
        string core = raw.Trim();

        if (isCode)
        {
            string wrapped = core.Contains('`') ? $"`` {core} ``" : $"`{core}`";
            return leading + wrapped + trailing;
        }

        if (isBold && isItalic)
        {
            core = $"***{core}***";
        }
        else if (isBold)
        {
            core = $"**{core}**";
        }
        else if (isItalic)
        {
            core = $"*{core}*";
        }

        if (isStrike)
        {
            core = $"~~{core}~~";
        }

        if (isUnderline)
        {
            core = $"<u>{core}</u>";
        }

        return leading + core + trailing;
    }

    private static void AppendHtmlParagraph(Paragraph paragraph, ExportContext context, StringBuilder sb)
    {
        int headingLevel = GetHeadingLevel(paragraph, context);
        string inner = FormatHtmlParagraphInlines(paragraph, context);
        if (string.IsNullOrEmpty(inner))
        {
            inner = "&nbsp;";
        }

        string alignAttr = GetHtmlAlignmentAttr(paragraph);

        if (headingLevel > 0)
        {
            sb.Append("  <h").Append(headingLevel).Append(alignAttr).Append('>')
              .Append(inner)
              .Append("</h").Append(headingLevel).AppendLine(">");
            return;
        }

        if (IsQuoteParagraph(paragraph, context))
        {
            sb.Append("  <blockquote").Append(alignAttr).Append('>')
              .Append(inner)
              .AppendLine("</blockquote>");
            return;
        }

        sb.Append("  <p").Append(alignAttr).Append('>')
          .Append(inner)
          .AppendLine("</p>");
    }

    private static string FormatHtmlParagraphInlines(OpenXmlElement container, ExportContext context)
    {
        var sb = new StringBuilder();
        foreach (OpenXmlElement child in container.ChildElements)
        {
            switch (child)
            {
                case Deleted:
                case DeletedRun:
                    break;
                case Hyperlink link:
                    {
                        string inner = FormatHtmlParagraphInlines(link, context);
                        string? href = ResolveHyperlinkTarget(link, context);
                        if (!string.IsNullOrEmpty(href) && IsSafeHtmlHref(href))
                        {
                            sb.Append("<a href=\"").Append(WebUtility.HtmlEncode(href)).Append("\">")
                              .Append(inner)
                              .Append("</a>");
                        }
                        else
                        {
                            sb.Append(inner);
                        }
                        break;
                    }
                case InsertedRun ins:
                    sb.Append(FormatHtmlParagraphInlines(ins, context));
                    break;
                case SimpleField field:
                    sb.Append(FormatHtmlParagraphInlines(field, context));
                    break;
                case SdtRun sdt when sdt.SdtContentRun is not null:
                    sb.Append(FormatHtmlParagraphInlines(sdt.SdtContentRun, context));
                    break;
                case Run r:
                    sb.Append(FormatHtmlRun(r, context));
                    break;
            }
        }

        return sb.ToString();
    }

    private static string FormatHtmlRun(Run run, ExportContext context)
    {
        var sb = new StringBuilder();
        RunProperties? rp = run.RunProperties;
        bool isCode = IsMonospaceRun(rp);
        bool isBold = IsFlagOn(rp?.Bold);
        bool isItalic = IsFlagOn(rp?.Italic);
        bool isStrike = IsFlagOn(rp?.Strike) || IsFlagOn(rp?.DoubleStrike);
        bool isUnderline = rp?.Underline is { Val.Value: var u } && u != UnderlineValues.None;
        string? colorHex = rp?.Color?.Val?.Value;
        bool hasColor = !string.IsNullOrWhiteSpace(colorHex) &&
                        !string.Equals(colorHex, "auto", StringComparison.OrdinalIgnoreCase) &&
                        IsHexColor(colorHex);

        foreach (OpenXmlElement rc in run.ChildElements)
        {
            switch (rc)
            {
                case Text t:
                    sb.Append(WrapHtmlText(WebUtility.HtmlEncode(t.Text), isCode, isBold, isItalic, isUnderline, isStrike, hasColor ? colorHex : null));
                    break;
                case TabChar:
                    sb.Append("&emsp;");
                    break;
                case Break:
                case CarriageReturn:
                    sb.Append("<br />");
                    break;
                case Drawing drawing:
                    AppendHtmlDrawing(drawing, context, sb);
                    break;
            }
        }

        return sb.ToString();
    }

    private static string WrapHtmlText(
        string encoded,
        bool isCode,
        bool isBold,
        bool isItalic,
        bool isUnderline,
        bool isStrike,
        string? colorHex)
    {
        if (encoded.Length == 0)
        {
            return string.Empty;
        }

        string result = encoded;
        if (isCode) result = $"<code>{result}</code>";
        if (isBold) result = $"<strong>{result}</strong>";
        if (isItalic) result = $"<em>{result}</em>";
        if (isUnderline) result = $"<u>{result}</u>";
        if (isStrike) result = $"<s>{result}</s>";
        if (!string.IsNullOrEmpty(colorHex))
        {
            result = $"<span style=\"color:#{colorHex}\">{result}</span>";
        }

        return result;
    }

    private static void AppendHtmlDrawing(Drawing drawing, ExportContext context, StringBuilder sb)
    {
        var blip = drawing.Descendants<A.Blip>().FirstOrDefault();
        string? embedId = blip?.Embed?.Value;
        if (string.IsNullOrEmpty(embedId))
        {
            return;
        }

        if (!context.TryGetEmbeddedImageDataUri(embedId, out string? dataUri) || string.IsNullOrEmpty(dataUri))
        {
            return;
        }

        string alt = drawing.Descendants<DW.DocProperties>().FirstOrDefault()?.Description?.Value
            ?? drawing.Descendants<DW.DocProperties>().FirstOrDefault()?.Name?.Value
            ?? string.Empty;

        var extent = drawing.Descendants<DW.Extent>().FirstOrDefault();
        string sizeAttrs = string.Empty;
        if (extent?.Cx is { HasValue: true } cx && extent.Cy is { HasValue: true } cy && cx.Value > 0 && cy.Value > 0)
        {
            long widthPx = Math.Max(1, cx.Value / 9525L);
            long heightPx = Math.Max(1, cy.Value / 9525L);
            sizeAttrs = $" width=\"{widthPx}\" height=\"{heightPx}\"";
        }

        sb.Append("<img src=\"")
          .Append(dataUri)
          .Append("\" alt=\"")
          .Append(WebUtility.HtmlEncode(alt))
          .Append('"')
          .Append(sizeAttrs)
          .Append(" />");
    }

    private static void AppendHtmlTable(Table table, ExportContext context, StringBuilder sb)
    {
        var rows = table.Elements<TableRow>().ToList();
        if (rows.Count == 0)
        {
            return;
        }

        sb.AppendLine("  <table>");
        for (int r = 0; r < rows.Count; r++)
        {
            if (r == 0)
            {
                sb.AppendLine("    <thead>");
            }
            else if (r == 1)
            {
                sb.AppendLine("    <tbody>");
            }

            sb.AppendLine("      <tr>");
            string tag = r == 0 ? "th" : "td";
            foreach (TableCell cell in rows[r].Elements<TableCell>())
            {
                string cellHtml = FormatHtmlTableCell(cell, context);
                sb.Append("        <").Append(tag).Append('>').Append(cellHtml).Append("</").Append(tag).AppendLine(">");
            }
            sb.AppendLine("      </tr>");

            if (r == 0)
            {
                sb.AppendLine("    </thead>");
            }
        }

        if (rows.Count > 1)
        {
            sb.AppendLine("    </tbody>");
        }
        sb.AppendLine("  </table>");
    }

    private static string FormatHtmlTableCell(TableCell cell, ExportContext context)
    {
        var result = new StringBuilder();
        var inlineParts = new List<string>();

        void FlushInlines()
        {
            if (inlineParts.Count > 0)
            {
                if (result.Length > 0)
                {
                    result.Append("<br />");
                }
                result.Append(string.Join("<br />", inlineParts));
                inlineParts.Clear();
            }
        }

        foreach (OpenXmlElement child in cell.ChildElements)
        {
            foreach (OpenXmlElement block in UnwrapBlockContainers(child))
            {
                if (block is Paragraph p)
                {
                    string inline = FormatHtmlParagraphInlines(p, context);
                    if (!string.IsNullOrEmpty(inline))
                    {
                        inlineParts.Add(inline);
                    }
                }
                else if (block is Table nestedTable)
                {
                    FlushInlines();
                    AppendHtmlTable(nestedTable, context, result);
                }
            }
        }

        FlushInlines();
        return result.Length == 0 ? "&nbsp;" : result.ToString();
    }

    private static string GetHtmlAlignmentAttr(Paragraph paragraph)
    {
        var jc = paragraph.ParagraphProperties?.Justification?.Val?.Value;
        if (jc is null)
        {
            return string.Empty;
        }

        if (jc == JustificationValues.Center) return " style=\"text-align:center\"";
        if (jc == JustificationValues.Right || jc == JustificationValues.End) return " style=\"text-align:right\"";
        if (jc == JustificationValues.Both) return " style=\"text-align:justify\"";
        return string.Empty;
    }

    private static int GetHeadingLevel(Paragraph paragraph, ExportContext context)
    {
        string? styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (!string.IsNullOrWhiteSpace(styleId))
        {
            if (styleId.Equals("Title", StringComparison.OrdinalIgnoreCase)) return 1;
            if (styleId.Equals("Subtitle", StringComparison.OrdinalIgnoreCase)) return 2;

            Match m = HeadingStyleIdRegex().Match(styleId);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int lvl) && lvl is >= 1 and <= 6)
            {
                return lvl;
            }

            if (context.TryGetStyleName(styleId, out string? styleName))
            {
                Match nameMatch = HeadingStyleNameRegex().Match(styleName);
                if (nameMatch.Success && int.TryParse(nameMatch.Groups[1].Value, out int nLvl) && nLvl is >= 1 and <= 6)
                {
                    return nLvl;
                }
            }
        }

        var outline = paragraph.ParagraphProperties?.OutlineLevel?.Val;
        if (outline is not null && outline.Value is >= 0 and <= 5)
        {
            return outline.Value + 1;
        }

        return 0;
    }

    private static bool IsQuoteParagraph(Paragraph paragraph, ExportContext context)
    {
        string? styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (string.IsNullOrWhiteSpace(styleId))
        {
            return false;
        }

        if (styleId.Contains("Quote", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return context.TryGetStyleName(styleId, out string? styleName) &&
               styleName.Contains("Quote", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetListInfo(
        Paragraph paragraph,
        ExportContext context,
        out bool ordered,
        out int level)
    {
        ordered = false;
        level = 0;

        NumberingProperties? numPr = paragraph.ParagraphProperties?.NumberingProperties;
        if (numPr?.NumberingId?.Val is null || numPr.NumberingId.Val.Value <= 0)
        {
            return false;
        }

        level = Math.Max(0, numPr.NumberingLevelReference?.Val?.Value ?? 0);
        ordered = context.IsOrderedList(numPr.NumberingId.Val.Value, level);
        return true;
    }

    private static string? ResolveHyperlinkTarget(Hyperlink link, ExportContext context)
    {
        string? relId = link.Id?.Value;
        if (!string.IsNullOrEmpty(relId) && context.TryGetHyperlinkUri(relId, out string? url))
        {
            return url;
        }

        string? anchor = link.Anchor?.Value;
        return string.IsNullOrWhiteSpace(anchor) ? null : $"#{anchor}";
    }

    private static bool IsSafeHtmlHref(string href)
    {
        if (href.StartsWith('#'))
        {
            return true;
        }

        if (!Uri.TryCreate(href, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals(Uri.UriSchemeMailto, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMonospaceRun(RunProperties? rp)
    {
        string? font = rp?.RunFonts?.Ascii?.Value
            ?? rp?.RunFonts?.HighAnsi?.Value
            ?? rp?.RunFonts?.ComplexScript?.Value;
        return !string.IsNullOrWhiteSpace(font) && MonospaceFonts.Contains(font);
    }

    private static bool IsFlagOn(OnOffType? flag) =>
        flag is not null && (flag.Val is null || flag.Val.Value);

    private static bool IsHexColor(string value)
    {
        if (value.Length is not (3 or 6))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (HexVal(c) < 0)
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(?:---+|\*\*\*+|___+)\s*$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^(\s*)[-*+]\s+(.+)$")]
    private static partial Regex BulletListRegex();

    [GeneratedRegex(@"^(\s*)\d+\.\s+(.+)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"^Heading([1-6])$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingStyleIdRegex();

    [GeneratedRegex(@"^heading\s+([1-6])$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingStyleNameRegex();

    private sealed class ExportContext
    {
        private readonly MainDocumentPart _mainPart;
        private readonly Dictionary<string, string> _styleNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _hyperlinks = new(StringComparer.Ordinal);
        private readonly Dictionary<int, int> _numIdToAbstractId = [];
        private readonly Dictionary<(int AbstractId, int Level), bool> _orderedLevels = [];

        public ExportContext(MainDocumentPart mainPart)
        {
            _mainPart = mainPart;

            if (mainPart.StyleDefinitionsPart?.Styles is { } styles)
            {
                foreach (Style s in styles.Elements<Style>())
                {
                    string? id = s.StyleId?.Value;
                    string? name = s.StyleName?.Val?.Value;
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                    {
                        _styleNames[id] = name;
                    }
                }
            }

            foreach (HyperlinkRelationship rel in mainPart.HyperlinkRelationships)
            {
                if (!string.IsNullOrEmpty(rel.Id))
                {
                    _hyperlinks[rel.Id] = rel.Uri.ToString();
                }
            }

            if (mainPart.NumberingDefinitionsPart?.Numbering is { } numbering)
            {
                foreach (NumberingInstance inst in numbering.Elements<NumberingInstance>())
                {
                    if (inst.NumberID?.Value is { } numId && inst.AbstractNumId?.Val?.Value is { } absId)
                    {
                        _numIdToAbstractId[numId] = absId;
                    }
                }

                foreach (AbstractNum abs in numbering.Elements<AbstractNum>())
                {
                    if (abs.AbstractNumberId?.Value is not { } absId)
                    {
                        continue;
                    }

                    foreach (Level lvl in abs.Elements<Level>())
                    {
                        if (lvl.LevelIndex?.Value is not { } lvlIdx)
                        {
                            continue;
                        }

                        NumberFormatValues? fmt = lvl.NumberingFormat?.Val?.Value;
                        bool isOrdered = fmt is not null && fmt != NumberFormatValues.Bullet && fmt != NumberFormatValues.None;
                        _orderedLevels[(absId, lvlIdx)] = isOrdered;
                    }
                }
            }
        }

        public bool TryGetStyleName(string styleId, out string name) =>
            _styleNames.TryGetValue(styleId, out name!);

        public bool TryGetHyperlinkUri(string relId, out string uri) =>
            _hyperlinks.TryGetValue(relId, out uri!);

        public bool IsOrderedList(int numId, int level)
        {
            if (_numIdToAbstractId.TryGetValue(numId, out int absId) &&
                _orderedLevels.TryGetValue((absId, level), out bool ordered))
            {
                return ordered;
            }

            return false;
        }

        public bool TryGetEmbeddedImageDataUri(string relId, out string? dataUri)
        {
            dataUri = null;
            if (!_mainPart.TryGetPartById(relId, out OpenXmlPart? part) || part is not ImagePart imagePart)
            {
                return false;
            }

            using Stream stream = imagePart.GetStream(FileMode.Open, FileAccess.Read);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            string base64 = Convert.ToBase64String(ms.ToArray());
            string mime = string.IsNullOrWhiteSpace(imagePart.ContentType) ? "image/png" : imagePart.ContentType;
            dataUri = $"data:{mime};base64,{base64}";
            return true;
        }
    }

    private readonly record struct InlineFormatState(
        bool Bold = false,
        bool Italic = false,
        bool Underline = false,
        bool Strike = false,
        bool Code = false,
        string? ColorHex = null,
        string? FontSizeHalfPoints = null);

    private readonly record struct RtfSegment(
        string Text,
        InlineFormatState Format,
        bool IsTab,
        bool IsLineBreak);

    private sealed class RtfState
    {
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strike { get; set; }
        public int? FontSizeHalfPoints { get; set; }
        public int UnicodeSkipCount { get; set; } = 1;
        public bool SkipGroup { get; set; }

        public RtfState Clone() => new()
        {
            Bold = Bold,
            Italic = Italic,
            Underline = Underline,
            Strike = Strike,
            FontSizeHalfPoints = FontSizeHalfPoints,
            UnicodeSkipCount = UnicodeSkipCount,
            SkipGroup = SkipGroup
        };

        public InlineFormatState ToFormat() => new(
            Bold: Bold,
            Italic: Italic,
            Underline: Underline,
            Strike: Strike,
            FontSizeHalfPoints: FontSizeHalfPoints?.ToString());
    }
}
