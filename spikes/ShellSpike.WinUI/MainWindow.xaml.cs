using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace ShellSpike.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly bool _verifyMode;
    private readonly string _distDir;
    private readonly string? _sampleDocx;
    private readonly string? _outJson;

    private bool _splitEnabled = true;
    private bool _focusMode = false;
    private int _blockedExternalRequests = 0;
    private int _localRequestsServed = 0;

    private readonly TaskCompletionSource<bool> _leftReady = new();
    private readonly TaskCompletionSource<bool> _rightReady = new();

    public MainWindow(bool verifyMode, string? distDir, string? sampleDocx, string? outJson)
    {
        InitializeComponent();
        _verifyMode = verifyMode;
        _distDir = distDir ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "EngineBakeoff.Eigenpal", "dist"));
        _sampleDocx = sampleDocx;
        _outJson = outJson;

        try { SystemBackdrop = new MicaBackdrop(); } catch { /* fallback on Win10 */ }

        Activated += OnFirstActivated;
    }

    private bool _initialized;
    private async void OnFirstActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            await InitializeWebViewAsync(LeftEditor, _leftReady);
            await InitializeWebViewAsync(RightEditor, _rightReady);

            if (_verifyMode)
            {
                await RunAutomatedVerificationAsync();
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Init error: {ex.Message}";
            if (_verifyMode && !string.IsNullOrWhiteSpace(_outJson))
            {
                WriteResult(new { Passed = false, Error = ex.ToString() });
                Application.Current.Exit();
            }
        }
    }

    private async Task InitializeWebViewAsync(WebView2 webView, TaskCompletionSource<bool> readyTcs)
    {
        await webView.EnsureCoreWebView2Async();
        var core = webView.CoreWebView2;

        // Map local bundled Vite dist folder to virtual offline host
        core.SetVirtualHostNameToFolderMapping("app.local", _distDir, CoreWebView2HostResourceAccessKind.Allow);

        // Enforce strict offline mode: block any non-app.local network request
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (s, e) =>
        {
            if (Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri))
            {
                if (uri.Host.Equals("app.local", StringComparison.OrdinalIgnoreCase) || uri.Scheme == "data" || uri.Scheme == "blob")
                {
                    Interlocked.Increment(ref _localRequestsServed);
                }
                else
                {
                    Interlocked.Increment(ref _blockedExternalRequests);
                    e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Offline Blocked", "");
                }
            }
        };

        core.WebMessageReceived += (s, e) =>
        {
            if (e.WebMessageAsJson.Contains("editor-ready"))
            {
                readyTcs.TrySetResult(true);
            }
        };

        core.Navigate("https://app.local/index.html");
    }

    private async Task RunAutomatedVerificationAsync()
    {
        var timeout = Task.Delay(TimeSpan.FromSeconds(25));
        var bothReady = Task.WhenAll(_leftReady.Task, _rightReady.Task);
        bool editorsLoaded = await Task.WhenAny(bothReady, timeout) == bothReady;

        bool docxLoaded = false;
        bool pdfPrinted = false;
        string? pdfOutPath = null;

        if (editorsLoaded && !string.IsNullOrWhiteSpace(_sampleDocx) && File.Exists(_sampleDocx))
        {
            var b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(_sampleDocx));
            var safeName = JsonSerializer.Serialize(Path.GetFileName(_sampleDocx));
            await LeftEditor.CoreWebView2.ExecuteScriptAsync($"window.DocxBridge.loadBase64('{b64}', {safeName});");
            await Task.Delay(1200);
            var statusJson = await LeftEditor.CoreWebView2.ExecuteScriptAsync("JSON.stringify(window.DocxBridge.getStatus())");
            docxLoaded = statusJson.Contains(Path.GetFileName(_sampleDocx));

            // Prove $0 native PDF export via CoreWebView2.PrintToPdfAsync
            if (!string.IsNullOrWhiteSpace(_outJson))
            {
                pdfOutPath = Path.Combine(Path.GetDirectoryName(_outJson)!, "webview2-print-test.pdf");
                pdfPrinted = await LeftEditor.CoreWebView2.PrintToPdfAsync(pdfOutPath, null);
            }
        }

        // Verify CompactOverlay (always-on-top Mini Window) transition and return
        AppWindow.SetPresenter(AppWindowPresenterKind.CompactOverlay);
        await Task.Delay(300);
        bool enteredCompactOverlay = AppWindow.Presenter.Kind == AppWindowPresenterKind.CompactOverlay;

        AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        await Task.Delay(300);
        bool returnedToOverlapped = AppWindow.Presenter.Kind == AppWindowPresenterKind.Overlapped;

        // Verify Keep Window On Top toggle
        bool alwaysOnTopSupported = false;
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.IsAlwaysOnTop = true;
            alwaysOnTopSupported = op.IsAlwaysOnTop;
            op.IsAlwaysOnTop = false;
        }

        // Verify Split View + Focus Mode toggles
        ToggleSplitView();
        bool splitHidRightPane = RightPaneCol.Width.Value == 0;
        ToggleSplitView();
        bool splitRestored = RightPaneCol.Width.IsStar;

        var report = new
        {
            Passed = editorsLoaded && enteredCompactOverlay && returnedToOverlapped && alwaysOnTopSupported && splitHidRightPane && splitRestored && _blockedExternalRequests == 0,
            EditorsLoadedOffline = editorsLoaded,
            TabCount = MainTabs.TabItems.Count,
            DocxLoadedInEditor = docxLoaded,
            WebView2PrintToPdfSucceeded = pdfPrinted,
            PdfPath = pdfOutPath,
            EnteredCompactOverlayMiniWindow = enteredCompactOverlay,
            ReturnedToOverlapped = returnedToOverlapped,
            AlwaysOnTopSupported = alwaysOnTopSupported,
            SplitViewToggleVerified = splitHidRightPane && splitRestored,
            LocalRequestsServed = _localRequestsServed,
            BlockedExternalRequests = _blockedExternalRequests,
            DistDirectory = _distDir
        };

        WriteResult(report);
        Application.Current.Exit();
    }

    private void WriteResult(object report)
    {
        if (!string.IsNullOrWhiteSpace(_outJson))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_outJson)!);
            File.WriteAllText(_outJson, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private void ToggleSplitView()
    {
        _splitEnabled = !_splitEnabled;
        SplitterCol.Width = _splitEnabled ? new GridLength(6) : new GridLength(0);
        RightPaneCol.Width = _splitEnabled ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void OnToggleSplitView(object sender, RoutedEventArgs e) => ToggleSplitView();

    private void OnToggleMiniWindow(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter.Kind == AppWindowPresenterKind.CompactOverlay)
            AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        else
            AppWindow.SetPresenter(AppWindowPresenterKind.CompactOverlay);
    }

    private void OnToggleAlwaysOnTop(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter op)
            op.IsAlwaysOnTop = !op.IsAlwaysOnTop;
    }

    private void OnToggleFocusMode(object sender, RoutedEventArgs e)
    {
        _focusMode = !_focusMode;
        TopChrome.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnAddTab(TabView sender, object args)
    {
        sender.TabItems.Add(new TabViewItem
        {
            Header = $"Document {sender.TabItems.Count + 1}",
            Content = new TextBlock { Margin = new Thickness(24), Text = "New document tab" }
        });
    }
}
