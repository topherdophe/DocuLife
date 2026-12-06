namespace DocuLife.Editor;

public sealed record EditorCapabilities(
    string EngineName,
    string EngineVersion,
    bool SupportsHeadersAndFooters,
    bool SupportsNativePdfExport);

public sealed record DocumentMetrics(
    int PageCount,
    int CurrentPage,
    double ZoomPercent,
    int WordCount);

public sealed record FindResult(
    int MatchCount,
    int ActiveIndex);

public sealed record HostShortcutEventArgs(
    string Key,
    bool Ctrl,
    bool Shift,
    bool Alt);

public interface IDocumentEngine
{
    EditorCapabilities Capabilities { get; }
    bool IsDirty { get; }

    event EventHandler<bool>? DirtyChanged;
    event EventHandler<DocumentMetrics>? MetricsChanged;
    event EventHandler<HostShortcutEventArgs>? HostShortcutRequested;

    void MarkClean();

    Task LoadAsync(ReadOnlyMemory<byte> docxBytes, string fileName, CancellationToken ct = default);
    Task<byte[]> SaveAsync(CancellationToken ct = default);
    Task ExportPdfAsync(string outputPdfPath, CancellationToken ct = default);
    Task PrintAsync(CancellationToken ct = default);
    Task FindReplaceAsync(string findText, string? replaceText = null, CancellationToken ct = default);
    Task SetZoomAsync(double zoomPercent, CancellationToken ct = default);

    Task<DocumentMetrics> GetMetricsAsync(CancellationToken ct = default);
    Task SetReadOnlyAsync(bool readOnly, CancellationToken ct = default);
    Task SetThemeAsync(string colorMode, CancellationToken ct = default);
    Task<FindResult> FindAsync(string query, bool matchCase = false, bool wholeWord = false, CancellationToken ct = default);
    Task<int> NavigateMatchAsync(int index, CancellationToken ct = default);
    Task<FindResult> ReplaceCurrentAsync(string findText, string replaceText, int matchIndex, bool matchCase = false, bool wholeWord = false, CancellationToken ct = default);
    Task<int> ReplaceAllAsync(string findText, string replaceText, bool matchCase = false, bool wholeWord = false, CancellationToken ct = default);
    Task SetZoomModeAutoAsync(CancellationToken ct = default);
    Task UndoAsync(CancellationToken ct = default);
    Task RedoAsync(CancellationToken ct = default);
    Task FocusAsync(CancellationToken ct = default);
    Task<string> ExtractPlainTextAsync(CancellationToken ct = default);
    Task<string> ExtractMarkdownAsync(CancellationToken ct = default);
}
