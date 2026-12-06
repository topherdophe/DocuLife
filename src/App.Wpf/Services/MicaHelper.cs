using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DocuLife.Core.Settings;
using Microsoft.Win32;

namespace DocuLife.App.Services;

public static class MicaHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtMainWindow = 2;

    public static string ToWebColorMode(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Light => "light",
        AppThemePreference.Dark => "dark",
        _ => "system"
    };

    public static bool IsDarkEffective(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Dark => true,
        AppThemePreference.Light => false,
        _ => IsSystemDarkTheme()
    };

    public static void ApplyApplicationTheme(AppThemePreference preference)
    {
        if (Application.Current is null)
        {
            return;
        }

        Application.Current.ThemeMode = preference switch
        {
            AppThemePreference.Light => ThemeMode.Light,
            AppThemePreference.Dark => ThemeMode.Dark,
            _ => ThemeMode.System
        };
    }

    public static void ApplyWindowBackdrop(Window window, AppThemePreference preference)
    {
        ArgumentNullException.ThrowIfNull(window);

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            void OnSourceInitialized(object? sender, EventArgs args)
            {
                window.SourceInitialized -= OnSourceInitialized;
                ApplyWindowBackdropCore(window, new WindowInteropHelper(window).Handle, preference);
            }

            window.SourceInitialized += OnSourceInitialized;
            return;
        }

        ApplyWindowBackdropCore(window, hwnd, preference);
    }

    private static void ApplyWindowBackdropCore(Window window, IntPtr hwnd, AppThemePreference preference)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                int useDark = IsDarkEffective(preference) ? 1 : 0;
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
            }

            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            {
                int backdrop = DwmsbtMainWindow;
                int hr = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
                if (hr == 0 && PresentationSource.FromVisual(window) is HwndSource hwndSource)
                {
                    hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
                }
            }
        }
        catch
        {
            // Safe no-op on systems or environments without DWM Mica support.
        }
    }

    private static bool IsSystemDarkTheme()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int appsUseLight)
            {
                return appsUseLight == 0;
            }
        }
        catch
        {
            // Fallback to light if unavailable.
        }

        return false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
