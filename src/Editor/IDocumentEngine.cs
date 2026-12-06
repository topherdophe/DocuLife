namespace DocuLife.Editor;

public sealed record EditorCapabilities(
    string EngineName,
    string EngineVersion,
    bool SupportsHeadersAndFooters,
    bool SupportsNativePdfExport);

public interface IDocumentEngine
{
    EditorCapabilities Capabilities { get; }
    bool IsDirty { get; }

    event EventHandler<bool>? DirtyChanged;

    Task LoadAsync(ReadOnlyMemory<byte> docxBytes, string fileName, CancellationToken ct = default);
    Task<byte[]> SaveAsync(CancellationToken ct = default);
    Task ExportPdfAsync(string outputPdfPath, CancellationToken ct = default);
    Task PrintAsync(CancellationToken ct = default);
    Task FindReplaceAsync(string findText, string? replaceText = null, CancellationToken ct = default);
    Task SetZoomAsync(double zoomPercent, CancellationToken ct = default);
}
