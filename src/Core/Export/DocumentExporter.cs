using System.Text;
using DocuLife.Core.Formats;

namespace DocuLife.Core.Export;

public interface IDocumentExporter
{
    Task<ExportRecord> ExportAsync(ExportRequest request, CancellationToken ct = default);
}

public sealed class DocumentExporter : IDocumentExporter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IDocumentFormatConverter _converter;
    private readonly IExportHistoryStore _historyStore;

    public DocumentExporter(IDocumentFormatConverter converter, IExportHistoryStore historyStore)
    {
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(historyStore);
        _converter = converter;
        _historyStore = historyStore;
    }

    public async Task<ExportRecord> ExportAsync(ExportRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OutputPath);

        string id = Guid.NewGuid().ToString("N");
        string outputPath = Path.GetFullPath(request.OutputPath);
        string fileName = Path.GetFileName(outputPath);
        DateTimeOffset createdUtc = DateTimeOffset.UtcNow;

        string tempPath = $"{outputPath}.{id}.tmp";
        try
        {
            ct.ThrowIfCancellationRequested();

            string? outputDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                Directory.CreateDirectory(outputDir);
            }

            if (request.DocxBytes.IsEmpty)
            {
                throw new InvalidDataException("Document bytes cannot be empty.");
            }

            if (!_converter.ValidateDocx(request.DocxBytes, out string? validationError))
            {
                throw new InvalidDataException(validationError ?? "The document bytes do not form a valid .docx package.");
            }

            try
            {
                switch (request.Format)
                {
                    case ExportFormat.Docx:
                        await WriteAllBytesAsync(tempPath, request.DocxBytes, ct).ConfigureAwait(false);
                        File.Move(tempPath, outputPath, overwrite: true);
                        break;

                    case ExportFormat.Txt:
                        string plainText = _converter.ExportToPlainText(request.DocxBytes);
                        await File.WriteAllTextAsync(tempPath, plainText, Utf8NoBom, ct).ConfigureAwait(false);
                        File.Move(tempPath, outputPath, overwrite: true);
                        break;

                    case ExportFormat.Markdown:
                        string markdown = _converter.ExportToMarkdown(request.DocxBytes);
                        await File.WriteAllTextAsync(tempPath, markdown, Utf8NoBom, ct).ConfigureAwait(false);
                        File.Move(tempPath, outputPath, overwrite: true);
                        break;

                    case ExportFormat.Html:
                        string title = Path.GetFileNameWithoutExtension(outputPath);
                        string html = _converter.ExportToHtml(request.DocxBytes, title);
                        await File.WriteAllTextAsync(tempPath, html, Utf8NoBom, ct).ConfigureAwait(false);
                        File.Move(tempPath, outputPath, overwrite: true);
                        break;

                    case ExportFormat.Pdf:
                        if (request.PdfExportCallback is null)
                        {
                            throw new InvalidOperationException("PDF export requires a PdfExportCallback.");
                        }

                        await request.PdfExportCallback(tempPath, ct).ConfigureAwait(false);
                        if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                        {
                            throw new InvalidOperationException("PDF export did not produce a non-empty output file.");
                        }

                        File.Move(tempPath, outputPath, overwrite: true);
                        break;

                    default:
                        throw new ArgumentOutOfRangeException(nameof(request), request.Format, "Unsupported export format.");
                }
            }
            finally
            {
                DeleteIfExists(tempPath);
            }

            long byteCount = new FileInfo(outputPath).Length;
            var record = new ExportRecord(
                Id: id,
                SourcePath: request.SourcePath,
                OutputPath: outputPath,
                FileName: fileName,
                Format: request.Format,
                ByteCount: byteCount,
                PageCount: request.KnownPageCount,
                CreatedUtc: createdUtc,
                Status: "Succeeded",
                ErrorMessage: null);
            _historyStore.Record(record);
            return record;
        }
        catch (Exception ex)
        {
            try
            {
                var failedRecord = new ExportRecord(
                    Id: id,
                    SourcePath: request.SourcePath,
                    OutputPath: outputPath,
                    FileName: fileName,
                    Format: request.Format,
                    ByteCount: 0,
                    PageCount: request.KnownPageCount,
                    CreatedUtc: createdUtc,
                    Status: "Failed",
                    ErrorMessage: ex.Message);
                _historyStore.Record(failedRecord);
            }
            catch
            {
                // Do not obscure the original export failure if history recording fails.
            }

            throw;
        }
    }

    private static async Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
