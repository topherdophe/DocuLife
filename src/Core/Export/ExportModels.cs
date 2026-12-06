namespace DocuLife.Core.Export;

public enum ExportFormat
{
    Docx,
    Pdf,
    Txt,
    Markdown,
    Html
}

public sealed record ExportRequest(
    ReadOnlyMemory<byte> DocxBytes,
    string? SourcePath,
    string OutputPath,
    ExportFormat Format,
    int KnownPageCount = 0,
    Func<string, CancellationToken, Task>? PdfExportCallback = null);

public sealed record ExportRecord(
    string Id,
    string? SourcePath,
    string OutputPath,
    string FileName,
    ExportFormat Format,
    long ByteCount,
    int PageCount,
    DateTimeOffset CreatedUtc,
    string Status,
    string? ErrorMessage);

public static class ExportFormatExtensions
{
    public static string GetDefaultExtension(this ExportFormat format) => format switch
    {
        ExportFormat.Docx => ".docx",
        ExportFormat.Pdf => ".pdf",
        ExportFormat.Txt => ".txt",
        ExportFormat.Markdown => ".md",
        ExportFormat.Html => ".html",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported export format.")
    };
}
