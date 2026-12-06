using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using DocuLife.Core.Formats;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

namespace DocuLife.Ui.Tests;

[CollectionDefinition("UiTests", DisableParallelization = true)]
public sealed class UiTestsCollectionDefinition
{
}

internal sealed class UiTestSession : IDisposable
{
    private const int GwlExStyle = -20;
    private const int WsExTopmost = 0x00000008;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;

    private readonly string _tempRoot;
    private bool _disposed;

    private UiTestSession(string tempRoot, Application application, UIA3Automation automation, Window mainWindow)
    {
        _tempRoot = tempRoot;
        Application = application;
        Automation = automation;
        MainWindow = mainWindow;
    }

    public string DataDir => Path.Combine(_tempRoot, "data");
    public string FixturesDir => Path.Combine(_tempRoot, "fixtures");
    public Application Application { get; }
    public UIA3Automation Automation { get; }
    public Window MainWindow { get; }

    public static string CreateTempFixtureDocx(string directory, string fileName, string markdownBody)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, fileName);
        var converter = new OpenXmlDocumentConverter();
        byte[] bytes = converter.ImportBytesToDocx(System.Text.Encoding.UTF8.GetBytes(markdownBody), ".md");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static UiTestSession Launch(string? initialFilePath = null, Action<string>? prepareDataDir = null)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_UiTest_{Guid.NewGuid():N}");
        string dataDir = Path.Combine(tempRoot, "data");
        Directory.CreateDirectory(dataDir);
        prepareDataDir?.Invoke(dataDir);

        string exePath = LocateAppExe();
        string args = string.IsNullOrWhiteSpace(initialFilePath)
            ? $"--data-dir \"{dataDir}\""
            : $"--data-dir \"{dataDir}\" \"{initialFilePath}\"";

        var psi = new ProcessStartInfo(exePath, args)
        {
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false
        };

        Application app = Application.Launch(psi);
        var automation = new UIA3Automation();
        try
        {
            Window? mainWindow = Retry.WhileNull(
                () =>
                {
                    if (app.HasExited)
                    {
                        throw new InvalidOperationException($"DocuLife.App.exe exited prematurely with code {app.ExitCode}.");
                    }

                    AutomationElement? winEl = automation.GetDesktop().FindFirstChild(cf =>
                        cf.ByProcessId(app.ProcessId)
                          .And(cf.ByControlType(ControlType.Window))
                          .And(cf.ByAutomationId("DocuLifeMainWindow")));
                    return winEl?.AsWindow();
                },
                TimeSpan.FromSeconds(20),
                TimeSpan.FromMilliseconds(150)).Result;

            if (mainWindow is null)
            {
                throw new TimeoutException("DocuLife MainWindow (DocuLifeMainWindow) did not appear within 20 seconds.");
            }

            AutomationElement? ready = Retry.WhileNull(
                () => mainWindow.FindFirstDescendant(cf => cf.ByAutomationId("SettingsButton")),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromMilliseconds(100)).Result;
            if (ready is null)
            {
                throw new TimeoutException($"DocuLifeMainWindow appeared (Title='{mainWindow.Title}'), but SettingsButton was not found within 15s.");
            }

            Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(250));
            return new UiTestSession(tempRoot, app, automation, mainWindow);
        }
        catch
        {
            automation.Dispose();
            try
            {
                if (!app.HasExited)
                {
                    app.Kill();
                }
            }
            catch
            {
                // Ignore cleanup failure on launch error.
            }

            app.Dispose();
            throw;
        }
    }

    public AutomationElement? TryFindById(string automationId, AutomationElement? root = null) =>
        (root ?? MainWindow).FindFirstDescendant(cf => cf.ByAutomationId(automationId));

    public AutomationElement WaitForById(string automationId, TimeSpan? timeout = null, AutomationElement? root = null)
    {
        AutomationElement? found = Retry.WhileNull(
            () => TryFindById(automationId, root),
            timeout ?? TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100)).Result;

        return found ?? throw new TimeoutException($"Timed out waiting for element '{automationId}'.");
    }

    public AutomationElement WaitForVisibleById(string automationId, TimeSpan? timeout = null, AutomationElement? root = null)
    {
        AutomationElement? lastFound = null;
        AutomationElement? found = Retry.WhileNull(
            () =>
            {
                AutomationElement? el = TryFindById(automationId, root);
                lastFound = el;
                return el is not null && IsElementVisible(el) ? el : null;
            },
            timeout ?? TimeSpan.FromSeconds(12),
            TimeSpan.FromMilliseconds(100)).Result;

        if (found is not null)
        {
            return found;
        }

        string details = lastFound is null
            ? "element was not found in UIA tree"
            : $"element found but not visible (IsOffscreen={lastFound.Properties.IsOffscreen.ValueOrDefault}, Rect={lastFound.BoundingRectangle})";
        throw new TimeoutException($"Timed out waiting for visible element '{automationId}' ({details}).");
    }

    public void WaitUntilCollapsedOrMissing(string automationId, TimeSpan? timeout = null, AutomationElement? root = null)
    {
        bool ok = Retry.WhileFalse(
            () =>
            {
                AutomationElement? el = TryFindById(automationId, root);
                return el is null || !IsElementVisible(el);
            },
            timeout ?? TimeSpan.FromSeconds(8),
            TimeSpan.FromMilliseconds(100)).Success;

        if (!ok)
        {
            throw new TimeoutException($"Element '{automationId}' remained visible past timeout.");
        }
    }

    public void WaitUntil(Func<bool> predicate, string description, TimeSpan? timeout = null)
    {
        bool ok = Retry.WhileFalse(
            predicate,
            timeout ?? TimeSpan.FromSeconds(15),
            TimeSpan.FromMilliseconds(100)).Success;

        if (!ok)
        {
            throw new TimeoutException($"Timed out waiting for condition: {description}");
        }
    }

    public Window WaitForChildWindow(string automationId, TimeSpan? timeout = null)
    {
        Window? win = Retry.WhileNull(
            () =>
            {
                Window[] modals = MainWindow.ModalWindows;
                Window? modalMatch = modals.FirstOrDefault(w =>
                    string.Equals(w.Properties.AutomationId.ValueOrDefault, automationId, StringComparison.Ordinal));
                if (modalMatch is not null)
                {
                    return modalMatch;
                }

                AutomationElement[] topWindows = Automation.GetDesktop().FindAllChildren(cf =>
                    cf.ByControlType(ControlType.Window).And(cf.ByProcessId(Application.ProcessId)));
                foreach (AutomationElement candidate in topWindows)
                {
                    if (string.Equals(candidate.Properties.AutomationId.ValueOrDefault, automationId, StringComparison.Ordinal))
                    {
                        return candidate.AsWindow();
                    }
                }

                return null;
            },
            timeout ?? TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100)).Result;

        return win ?? throw new TimeoutException($"Timed out waiting for child window '{automationId}'.");
    }

    public IReadOnlyList<AutomationElement> GetOpenDocumentTabButtons()
    {
        return MainWindow.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
            .Where(b =>
            {
                string id = b.Properties.AutomationId.ValueOrDefault ?? string.Empty;
                return id.StartsWith("TabButton_", StringComparison.Ordinal);
            })
            .ToList();
    }

    public void FocusMainShellControl(string automationId = "HomeTabButton")
    {
        try
        {
            MainWindow.SetForeground();
        }
        catch
        {
            // Foreground activation may be restricted on a locked desktop; UIA Focus still works.
        }

        AutomationElement el = WaitForVisibleById(automationId);
        el.Focus();
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(100));
    }

    public static void InvokeButton(AutomationElement element) => element.AsButton().Invoke();

    public static void ToggleControl(AutomationElement element) => element.AsToggleButton().Toggle();

    public void SendShortcut(params VirtualKeyShort[] keys)
    {
        try
        {
            MainWindow.SetForeground();
        }
        catch
        {
            // Ignore foreground restriction.
        }

        Keyboard.TypeSimultaneously(keys);
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(200));
    }

    public void SendShortcutOrFallback(Action lockedDesktopFallback, params VirtualKeyShort[] keys)
    {
        try
        {
            SendShortcut(keys);
        }
        catch (Win32Exception)
        {
            if (keys.Length == 1 && TryPostVirtualKey(keys[0]))
            {
                return;
            }

            lockedDesktopFallback();
        }
    }

    public bool TryPostKey(VirtualKeyShort key) => TryPostVirtualKey(key);

    private bool TryPostVirtualKey(VirtualKeyShort key)
    {
        nint hwnd = MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd == 0)
        {
            return false;
        }

        uint vk = (uint)key;
        uint scan = MapVirtualKey(vk, 0);
        nint lParamDown = (nint)(1 | (scan << 16));
        nint lParamUp = (nint)(1 | (scan << 16) | 0xC0000000u);
        bool sentDown = PostMessage(hwnd, WmKeyDown, (nint)vk, lParamDown);
        bool sentUp = PostMessage(hwnd, WmKeyUp, (nint)vk, lParamUp);
        Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(150));
        return sentDown && sentUp;
    }

    public bool IsMainWindowTopmost()
    {
        nint hwnd = MainWindow.Properties.NativeWindowHandle.ValueOrDefault;
        if (hwnd == 0)
        {
            return false;
        }

        nint exStyle = GetWindowLongPtr(hwnd, GwlExStyle);
        return (exStyle & WsExTopmost) != 0;
    }

    public Rectangle GetMainWindowBounds() => MainWindow.BoundingRectangle;

    public static bool IsElementVisible(AutomationElement el)
    {
        try
        {
            if (el.Properties.IsOffscreen.ValueOrDefault)
            {
                return false;
            }

            Rectangle rect = el.BoundingRectangle;
            return rect.Width > 0 && rect.Height > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string LocateAppExe()
    {
#if DEBUG
        const string expectedConfig = "Debug";
#else
        const string expectedConfig = "Release";
#endif
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string sln = Path.Combine(dir.FullName, "DocuLife.sln");
            if (File.Exists(sln))
            {
                string candidate = Path.Combine(
                    dir.FullName,
                    "src",
                    "App.Wpf",
                    "bin",
                    expectedConfig,
                    "net10.0-windows",
                    "DocuLife.App.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                string fallbackConfig = expectedConfig == "Release" ? "Debug" : "Release";
                string fallback = Path.Combine(
                    dir.FullName,
                    "src",
                    "App.Wpf",
                    "bin",
                    fallbackConfig,
                    "net10.0-windows",
                    "DocuLife.App.exe");
                if (File.Exists(fallback))
                {
                    return fallback;
                }
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate DocuLife.App.exe ({expectedConfig}) starting from '{AppContext.BaseDirectory}'.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (!Application.HasExited)
            {
                Application.Close();
                Retry.WhileFalse(() => Application.HasExited, TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(100));
                if (!Application.HasExited)
                {
                    Application.Kill();
                }
            }
        }
        catch
        {
            try
            {
                Application.Kill();
            }
            catch
            {
                // Ignore if already terminated.
            }
        }
        finally
        {
            Automation.Dispose();
            Application.Dispose();
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }

                break;
            }
            catch
            {
                Thread.Sleep(150);
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);
}
