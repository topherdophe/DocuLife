using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ShellSpike.WpfWebView2;

public partial class MainWindow : Window
{
    private readonly bool _verifyMode;
    private readonly string _distDir;
    private readonly string? _sampleDocx;
    private readonly string? _outJson;

    private bool _splitEnabled = true;
    private bool _miniMode = false;
    private bool _focusMode = false;
    private Rect _savedBounds;
    private WindowStyle _savedStyle;

    private int _localRequestsServed = 0;
    private int _blockedExternalRequests = 0;

    private readonly TaskCompletionSource<bool> _leftReady = new();
    private readonly TaskCompletionSource<bool> _rightReady = new();

    public MainWindow(bool verifyMode, string? distDir, string? sampleDocx, string? outJson)
    {
        InitializeComponent();
        _verifyMode = verifyMode;
        _distDir = distDir ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "EngineBakeoff.Eigenpal", "dist"));
        _sampleDocx = sampleDocx;
        _outJson = outJson;

        Loaded += OnLoadedAsync;
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            var userDataDir = Path.Combine(Path.GetTempPath(), "OfflineDocsPhase0ShellWv2");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);

            await InitializeWebViewAsync(LeftEditor, env, _leftReady);
            await InitializeWebViewAsync(RightEditor, env, _rightReady);

            if (_verifyMode)
            {
                await RunAutomatedVerificationAsync();
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error: {ex.Message}";
            if (_verifyMode)
            {
                WriteResult(new { Passed = false, Error = ex.ToString() });
                Application.Current.Shutdown(1);
            }
        }
    }

    private async Task InitializeWebViewAsync(WebView2 webView, CoreWebView2Environment env, TaskCompletionSource<bool> readyTcs)
    {
        await webView.EnsureCoreWebView2Async(env);
        var core = webView.CoreWebView2;

        core.SetVirtualHostNameToFolderMapping("app.local", _distDir, CoreWebView2HostResourceAccessKind.Allow);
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
        long pdfBytes = 0;
        string? pdfOutPath = null;

        if (editorsLoaded && !string.IsNullOrWhiteSpace(_sampleDocx) && File.Exists(_sampleDocx))
        {
            var b64 = Convert.ToBase64String(await File.ReadAllBytesAsync(_sampleDocx));
            var safeName = JsonSerializer.Serialize(Path.GetFileName(_sampleDocx));
            await LeftEditor.CoreWebView2.ExecuteScriptAsync($"window.DocxBridge.loadBase64('{b64}', {safeName});");
            await Task.Delay(1200);
            var statusJson = await LeftEditor.CoreWebView2.ExecuteScriptAsync("JSON.stringify(window.DocxBridge.getStatus())");
            docxLoaded = statusJson.Contains(Path.GetFileName(_sampleDocx));

            if (!string.IsNullOrWhiteSpace(_outJson))
            {
                pdfOutPath = Path.Combine(Path.GetDirectoryName(_outJson)!, "webview2-print-test.pdf");
                pdfPrinted = await LeftEditor.CoreWebView2.PrintToPdfAsync(pdfOutPath, null);
                if (pdfPrinted && File.Exists(pdfOutPath))
                    pdfBytes = new FileInfo(pdfOutPath).Length;
            }
        }

        // Verify Mini Window (always-on-top compact overlay) + return
        EnterMiniWindow();
        await Task.Delay(250);
        bool enteredMini = _miniMode && Topmost && Width <= 460 && Height <= 560;

        ExitMiniWindow();
        await Task.Delay(250);
        bool exitedMini = !_miniMode && !Topmost && Width >= 1000;

        // Verify Split View toggle
        ToggleSplitView();
        bool splitCollapsed = RightPaneCol.Width.Value == 0;
        ToggleSplitView();
        bool splitRestored = RightPaneCol.Width.IsStar;

        // Verify Focus Mode toggle
        ToggleFocusMode();
        bool focusHidChrome = TopChrome.Visibility == Visibility.Collapsed;
        ToggleFocusMode();
        bool focusRestored = TopChrome.Visibility == Visibility.Visible;

        var report = new
        {
            Passed = editorsLoaded && docxLoaded && pdfPrinted && enteredMini && exitedMini && splitCollapsed && splitRestored && focusHidChrome && focusRestored && _blockedExternalRequests == 0,
            Framework = "WPF (.NET 10, Fluent ThemeMode=System) + Microsoft.Web.WebView2",
            EditorsLoadedOffline = editorsLoaded,
            TabCount = MainTabs.Items.Count,
            DocxLoadedInEditor = docxLoaded,
            WebView2PrintToPdfSucceeded = pdfPrinted,
            WebView2PdfBytes = pdfBytes,
            EnteredMiniWindowAlwaysOnTop = enteredMini,
            ExitedMiniWindowRestoredBounds = exitedMini,
            SplitViewToggleVerified = splitCollapsed && splitRestored,
            FocusModeToggleVerified = focusHidChrome && focusRestored,
            LocalRequestsServed = _localRequestsServed,
            BlockedExternalRequests = _blockedExternalRequests,
            DistDirectory = _distDir
        };

        WriteResult(report);
        Application.Current.Shutdown(report.Passed ? 0 : 1);
    }

    private void WriteResult(object report)
    {
        if (!string.IsNullOrWhiteSpace(_outJson))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_outJson)!);
            File.WriteAllText(_outJson, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private void EnterMiniWindow()
    {
        if (_miniMode) return;
        _savedBounds = new Rect(Left, Top, Width, Height);
        _savedStyle = WindowStyle;
        _miniMode = true;
        Topmost = true;
        WindowStyle = WindowStyle.ToolWindow;
        Width = 420;
        Height = 520;
    }

    private void ExitMiniWindow()
    {
        if (!_miniMode) return;
        _miniMode = false;
        Topmost = false;
        WindowStyle = _savedStyle;
        Left = _savedBounds.Left;
        Top = _savedBounds.Top;
        Width = _savedBounds.Width;
        Height = _savedBounds.Height;
    }

    private void ToggleSplitView()
    {
        _splitEnabled = !_splitEnabled;
        SplitterCol.Width = _splitEnabled ? new GridLength(6) : new GridLength(0);
        RightPaneCol.Width = _splitEnabled ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void ToggleFocusMode()
    {
        _focusMode = !_focusMode;
        TopChrome.Visibility = _focusMode ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnToggleSplitView(object sender, RoutedEventArgs e) => ToggleSplitView();
    private void OnToggleMiniWindow(object sender, RoutedEventArgs e) { if (_miniMode) ExitMiniWindow(); else EnterMiniWindow(); }
    private void OnToggleAlwaysOnTop(object sender, RoutedEventArgs e) => Topmost = !Topmost;
    private void OnToggleFocusMode(object sender, RoutedEventArgs e) => ToggleFocusMode();
}
