using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using DocuLife.Core;
using DocuLife.Editor;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Serilog;

namespace DocuLife.App.Editor;

public sealed class WebView2DocumentEngine : UserControl, IDocumentEngine, IDisposable
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EnvironmentLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, CoreWebView2Environment> CachedEnvironments = new(StringComparer.OrdinalIgnoreCase);

    private readonly AppPaths _appPaths;
    private readonly WebView2 _webView;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRequests = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource<bool> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool _initialized;
    private bool _disposed;
    private bool _isDirty;
    private bool _isReadOnly;
    private string _colorMode = "system";
    private int _localRequestsServed;
    private int _blockedExternalRequests;

    public WebView2DocumentEngine(AppPaths appPaths)
    {
        _appPaths = appPaths ?? throw new ArgumentNullException(nameof(appPaths));

        _webView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            DefaultBackgroundColor = System.Drawing.Color.Transparent,
            AllowExternalDrop = false
        };

        Content = _webView;
    }

    public EditorCapabilities Capabilities { get; } = new(
        EngineName: "DocuLife WebView2 Editor",
        EngineVersion: "2.43.0",
        SupportsHeadersAndFooters: true,
        SupportsNativePdfExport: true);

    public bool IsDirty => _isDirty;
    public DocumentMetrics CurrentMetrics { get; private set; } = new(1, 1, 100.0, 0);
    public int LocalRequestsServed => Volatile.Read(ref _localRequestsServed);
    public int BlockedExternalRequests => Volatile.Read(ref _blockedExternalRequests);

    public event EventHandler<bool>? DirtyChanged;
    public event EventHandler<DocumentMetrics>? MetricsChanged;
    public event EventHandler<HostShortcutEventArgs>? HostShortcutRequested;
    public event EventHandler<string>? OpenFailed;

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            await _readyTcs.Task.WaitAsync(ct).ConfigureAwait(true);
            return;
        }

        await _initLock.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (_initialized)
            {
                await _readyTcs.Task.WaitAsync(ct).ConfigureAwait(true);
                return;
            }

            await RunOnUiThreadAsync(async () =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                string userDataDir = Path.Combine(_appPaths.RootDirectory, "webview2");
                Directory.CreateDirectory(userDataDir);

                CoreWebView2Environment env = await GetOrCreateEnvironmentAsync(userDataDir).ConfigureAwait(true);
                await _webView.EnsureCoreWebView2Async(env).ConfigureAwait(true);

                CoreWebView2 core = _webView.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = true;
#if DEBUG
                core.Settings.AreDevToolsEnabled = true;
#else
                core.Settings.AreDevToolsEnabled = false;
#endif

                string webAssetsDir = ResolveWebAssetsDirectory();
                core.SetVirtualHostNameToFolderMapping(
                    "app.local",
                    webAssetsDir,
                    CoreWebView2HostResourceAccessKind.Allow);

                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += OnWebResourceRequested;
                core.WebMessageReceived += OnWebMessageReceived;
                core.NavigationStarting += OnNavigationStarting;
                core.NavigationCompleted += OnNavigationCompleted;
                core.NewWindowRequested += OnNewWindowRequested;

                core.Navigate("https://app.local/index.html");
            }).ConfigureAwait(true);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            await _readyTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(true);

            _initialized = true;

            if (!string.Equals(_colorMode, "system", StringComparison.OrdinalIgnoreCase))
            {
                await DispatchSyncAsync("setTheme", _colorMode, ct).ConfigureAwait(true);
            }

            if (_isReadOnly)
            {
                await DispatchSyncAsync("setReadOnly", true, ct).ConfigureAwait(true);
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    public void MarkClean()
    {
        SetDirtyInternal(false);
        if (_initialized && !_disposed)
        {
            _ = DispatchSyncAsync("markClean", null, CancellationToken.None);
        }
    }

    public async Task LoadAsync(ReadOnlyMemory<byte> docxBytes, string fileName, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);

        string base64 = docxBytes.IsEmpty ? string.Empty : Convert.ToBase64String(docxBytes.Span);
        JsonElement data = await SendAsyncRequestAsync(
            "load-request",
            new
            {
                base64,
                fileName = string.IsNullOrWhiteSpace(fileName) ? "Untitled.docx" : fileName,
                readOnly = _isReadOnly
            },
            ct).ConfigureAwait(true);

        CurrentMetrics = ParseMetrics(data);
        SetDirtyInternal(false);
        MetricsChanged?.Invoke(this, CurrentMetrics);
    }

    public async Task<byte[]> SaveAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync("save-request", new { }, ct).ConfigureAwait(true);
        string base64 = data.GetProperty("base64").GetString() ?? string.Empty;
        return string.IsNullOrEmpty(base64) ? [] : Convert.FromBase64String(base64);
    }

    public async Task ExportPdfAsync(string outputPdfPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPdfPath);
        await EnsureInitializedAsync(ct).ConfigureAwait(true);

        string? dir = Path.GetDirectoryName(outputPdfPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await DispatchSyncAsync("prepareForPrint", null, ct).ConfigureAwait(true);
        try
        {
            await Task.Delay(80, ct).ConfigureAwait(true);
            bool printed = await RunOnUiThreadAsync(async () =>
            {
                CoreWebView2 core = _webView.CoreWebView2;
                CoreWebView2PrintSettings printSettings = core.Environment.CreatePrintSettings();
                printSettings.ShouldPrintBackgrounds = true;
                printSettings.ShouldPrintHeaderAndFooter = false;
                printSettings.MarginTop = 0;
                printSettings.MarginBottom = 0;
                printSettings.MarginLeft = 0;
                printSettings.MarginRight = 0;
                printSettings.ScaleFactor = 1.0;

                return await core.PrintToPdfAsync(outputPdfPath, printSettings).ConfigureAwait(true);
            }).ConfigureAwait(true);

            if (!printed || !File.Exists(outputPdfPath))
            {
                throw new IOException($"WebView2 PrintToPdfAsync failed for '{outputPdfPath}'.");
            }
        }
        finally
        {
            try
            {
                await DispatchSyncAsync("restoreAfterPrint", null, CancellationToken.None).ConfigureAwait(true);
            }
            catch
            {
                // Best effort restore after print.
            }
        }
    }

    public async Task PrintAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        await RunOnUiThreadAsync(() =>
        {
            _webView.CoreWebView2.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
            return Task.CompletedTask;
        }).ConfigureAwait(true);
    }

    public async Task FindReplaceAsync(string findText, string? replaceText = null, CancellationToken ct = default)
    {
        if (replaceText is null)
        {
            await FindAsync(findText, ct: ct).ConfigureAwait(true);
        }
        else
        {
            await ReplaceAllAsync(findText, replaceText, ct: ct).ConfigureAwait(true);
        }
    }

    public async Task SetZoomAsync(double zoomPercent, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        await DispatchSyncAsync("setZoom", zoomPercent, ct).ConfigureAwait(true);
    }

    public async Task<DocumentMetrics> GetMetricsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync("get-metrics-request", new { }, ct).ConfigureAwait(true);
        DocumentMetrics metrics = ParseMetrics(data);
        CurrentMetrics = metrics;
        return metrics;
    }

    public async Task SetReadOnlyAsync(bool readOnly, CancellationToken ct = default)
    {
        _isReadOnly = readOnly;
        if (_initialized)
        {
            await DispatchSyncAsync("setReadOnly", readOnly, ct).ConfigureAwait(true);
        }
    }

    public async Task SetThemeAsync(string colorMode, CancellationToken ct = default)
    {
        string normalized = string.Equals(colorMode, "light", StringComparison.OrdinalIgnoreCase)
            ? "light"
            : string.Equals(colorMode, "dark", StringComparison.OrdinalIgnoreCase)
                ? "dark"
                : "system";
        _colorMode = normalized;

        if (_initialized)
        {
            await DispatchSyncAsync("setTheme", normalized, ct).ConfigureAwait(true);
        }
    }

    public async Task<FindResult> FindAsync(string query, bool matchCase = false, bool wholeWord = false, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync(
            "find-request",
            new { query, matchCase, wholeWord },
            ct).ConfigureAwait(true);
        return ParseFindResult(data);
    }

    public async Task<int> NavigateMatchAsync(int index, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync(
            "navigate-match-request",
            new { index },
            ct).ConfigureAwait(true);
        return data.TryGetProperty("activeIndex", out JsonElement idx) ? idx.GetInt32() : -1;
    }

    public async Task<FindResult> ReplaceCurrentAsync(
        string findText,
        string replaceText,
        int matchIndex,
        bool matchCase = false,
        bool wholeWord = false,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync(
            "replace-current-request",
            new { findText, replaceText, matchIndex, matchCase, wholeWord },
            ct).ConfigureAwait(true);
        return ParseFindResult(data);
    }

    public async Task<int> ReplaceAllAsync(
        string findText,
        string replaceText,
        bool matchCase = false,
        bool wholeWord = false,
        CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync(
            "replace-all-request",
            new { findText, replaceText, matchCase, wholeWord },
            ct).ConfigureAwait(true);
        return data.TryGetProperty("replacedCount", out JsonElement count) ? count.GetInt32() : 0;
    }

    public async Task SetZoomModeAutoAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        await DispatchSyncAsync("setZoomModeAuto", null, ct).ConfigureAwait(true);
    }

    public async Task UndoAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        await DispatchSyncAsync("undo", null, ct).ConfigureAwait(true);
    }

    public async Task RedoAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        await DispatchSyncAsync("redo", null, ct).ConfigureAwait(true);
    }

    public async Task FocusAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        await RunOnUiThreadAsync(async () =>
        {
            _webView.Focus();
            string script = "window.DocuLifeBridge?.focus();";
            await _webView.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    public async Task<string> ExtractPlainTextAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync("extract-text-request", new { }, ct).ConfigureAwait(true);
        return data.TryGetProperty("text", out JsonElement el) ? el.GetString() ?? string.Empty : string.Empty;
    }

    public async Task<string> ExtractMarkdownAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct).ConfigureAwait(true);
        JsonElement data = await SendAsyncRequestAsync("extract-markdown-request", new { }, ct).ConfigureAwait(true);
        return data.TryGetProperty("markdown", out JsonElement el) ? el.GetString() ?? string.Empty : string.Empty;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (KeyValuePair<string, TaskCompletionSource<JsonElement>> pending in _pendingRequests)
        {
            pending.Value.TrySetCanceled();
        }
        _pendingRequests.Clear();

        if (_webView.CoreWebView2 is { } core)
        {
            core.WebResourceRequested -= OnWebResourceRequested;
            core.WebMessageReceived -= OnWebMessageReceived;
            core.NavigationStarting -= OnNavigationStarting;
            core.NavigationCompleted -= OnNavigationCompleted;
            core.NewWindowRequested -= OnNewWindowRequested;
        }

        _webView.Dispose();
        _initLock.Dispose();
    }

    private async Task<JsonElement> SendAsyncRequestAsync(string type, object payload, CancellationToken ct)
    {
        string requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = tcs;

        using CancellationTokenRegistration ctr = ct.Register(() =>
        {
            if (_pendingRequests.TryRemove(requestId, out var pending))
            {
                pending.TrySetCanceled(ct);
            }
        });

        try
        {
            string json = JsonSerializer.Serialize(new { type, requestId, payload });
            await RunOnUiThreadAsync(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _webView.CoreWebView2.PostWebMessageAsJson(json);
                return Task.CompletedTask;
            }).ConfigureAwait(true);

            return await tcs.Task.ConfigureAwait(true);
        }
        catch
        {
            _pendingRequests.TryRemove(requestId, out _);
            throw;
        }
    }

    private async Task DispatchSyncAsync(string command, object? arg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string cmdLiteral = JsonSerializer.Serialize(command);
        string script = arg is null
            ? $"window.DocuLifeBridge?.dispatch({cmdLiteral});"
            : $"window.DocuLifeBridge?.dispatch({cmdLiteral}, {JsonSerializer.Serialize(arg)});";

        await RunOnUiThreadAsync(async () =>
        {
            if (_disposed || _webView.CoreWebView2 is null)
            {
                return;
            }

            await _webView.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out Uri? uri))
        {
            bool isLocalHost = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                               uri.Host.Equals("app.local", StringComparison.OrdinalIgnoreCase);
            bool isInlineScheme = uri.Scheme.Equals("data", StringComparison.OrdinalIgnoreCase) ||
                                  uri.Scheme.Equals("blob", StringComparison.OrdinalIgnoreCase);
            if (isLocalHost || isInlineScheme)
            {
                Interlocked.Increment(ref _localRequestsServed);
                return;
            }
        }

        Interlocked.Increment(ref _blockedExternalRequests);
        Log.Warning("Blocked external WebView2 request: {Uri}", e.Request.Uri);
        if (_webView.CoreWebView2 is { } core)
        {
            e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Offline Blocked", "");
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!e.Uri.StartsWith("https://app.local/", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            Log.Warning("Cancelled non-local WebView2 top-level navigation: {Uri}", e.Uri);
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !uri.Host.Equals("app.local", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to open external link in system browser: {Uri}", e.Uri);
            }
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess && !_readyTcs.Task.IsCompleted)
        {
            _readyTcs.TrySetException(new InvalidOperationException($"WebView2 navigation failed with status {e.WebErrorStatus}."));
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("type", out JsonElement typeProp))
            {
                return;
            }

            string? type = typeProp.GetString();
            if (string.IsNullOrWhiteSpace(type))
            {
                return;
            }

            if (root.TryGetProperty("requestId", out JsonElement reqProp) &&
                reqProp.ValueKind == JsonValueKind.String &&
                reqProp.GetString() is { } requestId &&
                _pendingRequests.TryRemove(requestId, out var tcs))
            {
                bool ok = root.TryGetProperty("ok", out JsonElement okProp) && okProp.GetBoolean();
                if (ok)
                {
                    JsonElement data = root.TryGetProperty("data", out JsonElement dataProp)
                        ? dataProp.Clone()
                        : default;
                    tcs.TrySetResult(data);
                }
                else
                {
                    string err = root.TryGetProperty("error", out JsonElement errProp)
                        ? errProp.GetString() ?? "Bridge command failed."
                        : "Bridge command failed.";
                    tcs.TrySetException(new InvalidOperationException(err));
                }

                return;
            }

            switch (type)
            {
                case "editor-ready":
                    _readyTcs.TrySetResult(true);
                    break;

                case "dirty-changed":
                    bool isDirty = root.TryGetProperty("isDirty", out JsonElement dirtyProp) && dirtyProp.GetBoolean();
                    SetDirtyInternal(isDirty);
                    break;

                case "metrics-changed":
                    DocumentMetrics metrics = ParseMetrics(root);
                    CurrentMetrics = metrics;
                    MetricsChanged?.Invoke(this, metrics);
                    break;

                case "open-failure":
                    string message = root.TryGetProperty("message", out JsonElement msgProp)
                        ? msgProp.GetString() ?? "Failed to open document."
                        : "Failed to open document.";
                    OpenFailed?.Invoke(this, message);
                    break;

                case "shortcut-pressed":
                    string key = root.TryGetProperty("key", out JsonElement keyProp) ? keyProp.GetString() ?? string.Empty : string.Empty;
                    bool ctrl = root.TryGetProperty("ctrl", out JsonElement ctrlProp) && ctrlProp.GetBoolean();
                    bool shift = root.TryGetProperty("shift", out JsonElement shiftProp) && shiftProp.GetBoolean();
                    bool alt = root.TryGetProperty("alt", out JsonElement altProp) && altProp.GetBoolean();
                    if (!string.IsNullOrEmpty(key))
                    {
                        HostShortcutRequested?.Invoke(this, new HostShortcutEventArgs(key, ctrl, shift, alt));
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error processing WebView2 message: {Raw}", e.WebMessageAsJson);
        }
    }

    private void SetDirtyInternal(bool dirty)
    {
        if (_isDirty == dirty)
        {
            return;
        }

        _isDirty = dirty;
        DirtyChanged?.Invoke(this, dirty);
    }

    private static DocumentMetrics ParseMetrics(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new DocumentMetrics(1, 1, 100.0, 0);
        }

        int pageCount = element.TryGetProperty("pageCount", out JsonElement pc) ? Math.Max(1, pc.GetInt32()) : 1;
        int currentPage = element.TryGetProperty("currentPage", out JsonElement cp) ? Math.Clamp(cp.GetInt32(), 1, pageCount) : 1;
        double zoom = element.TryGetProperty("zoom", out JsonElement z) ? z.GetDouble() : 100.0;
        int wordCount = element.TryGetProperty("wordCount", out JsonElement wc) ? Math.Max(0, wc.GetInt32()) : 0;
        return new DocumentMetrics(pageCount, currentPage, zoom, wordCount);
    }

    private static FindResult ParseFindResult(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new FindResult(0, -1);
        }

        int matchCount = element.TryGetProperty("matchCount", out JsonElement mc) ? mc.GetInt32() : 0;
        int activeIndex = element.TryGetProperty("activeIndex", out JsonElement ai) ? ai.GetInt32() : -1;
        return new FindResult(matchCount, activeIndex);
    }

    private static async Task<CoreWebView2Environment> GetOrCreateEnvironmentAsync(string userDataDir)
    {
        if (CachedEnvironments.TryGetValue(userDataDir, out CoreWebView2Environment? existing))
        {
            return existing;
        }

        SemaphoreSlim gate = EnvironmentLocks.GetOrAdd(userDataDir, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (CachedEnvironments.TryGetValue(userDataDir, out existing))
            {
                return existing;
            }

            CoreWebView2Environment created = await CoreWebView2Environment.CreateAsync(null, userDataDir).ConfigureAwait(true);
            CachedEnvironments[userDataDir] = created;
            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    private static string ResolveWebAssetsDirectory()
    {
        string packaged = Path.Combine(AppContext.BaseDirectory, "WebAssets");
        if (File.Exists(Path.Combine(packaged, "index.html")))
        {
            return packaged;
        }

        string devFallback = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Editor.Web", "dist"));
        if (File.Exists(Path.Combine(devFallback, "index.html")))
        {
            return devFallback;
        }

        throw new DirectoryNotFoundException($"WebAssets directory containing index.html was not found at '{packaged}'.");
    }

    private Task RunOnUiThreadAsync(Func<Task> action)
    {
        if (Dispatcher.CheckAccess())
        {
            return action();
        }

        return Dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    private Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action)
    {
        if (Dispatcher.CheckAccess())
        {
            return action();
        }

        return Dispatcher.InvokeAsync(action).Task.Unwrap();
    }
}
