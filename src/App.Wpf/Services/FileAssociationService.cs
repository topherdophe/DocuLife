using System.IO;
using Microsoft.Win32;

namespace DocuLife.App.Services;

public sealed class FileAssociationService
{
    private const string GdocExtensionKey = @"Software\Classes\.gdoc";
    private const string ProgId = "DocuLife.gdoc";
    private const string ProgIdKey = @"Software\Classes\DocuLife.gdoc";

    public bool IsGdocAssociated()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using RegistryKey? extKey = Registry.CurrentUser.OpenSubKey(GdocExtensionKey, writable: false);
            object? value = extKey?.GetValue(null);
            return string.Equals(value as string, ProgId, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void SetGdocAssociation(bool associate)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (associate)
        {
            RegisterGdocAssociation();
        }
        else
        {
            UnregisterGdocAssociation();
        }
    }

    private static void RegisterGdocAssociation()
    {
        string exePath = Environment.ProcessPath
            ?? Path.Combine(AppContext.BaseDirectory, "DocuLife.App.exe");

        using (RegistryKey progIdKey = Registry.CurrentUser.CreateSubKey(ProgIdKey))
        {
            progIdKey.SetValue(null, "Google Doc Link (DocuLife)");
            using RegistryKey cmdKey = progIdKey.CreateSubKey(@"shell\open\command");
            cmdKey.SetValue(null, $"\"{exePath}\" \"%1\"");
        }

        using RegistryKey extKey = Registry.CurrentUser.CreateSubKey(GdocExtensionKey);
        extKey.SetValue(null, ProgId);
    }

    private static void UnregisterGdocAssociation()
    {
        try
        {
            using RegistryKey? extKey = Registry.CurrentUser.OpenSubKey(GdocExtensionKey, writable: true);
            if (extKey is not null)
            {
                object? currentProgId = extKey.GetValue(null);
                if (string.Equals(currentProgId as string, ProgId, StringComparison.OrdinalIgnoreCase))
                {
                    extKey.DeleteValue(string.Empty, throwOnMissingValue: false);
                }
            }
        }
        catch
        {
            // Ignore missing or inaccessible registry entries.
        }

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(ProgIdKey, throwOnMissingSubKey: false);
        }
        catch
        {
            // Ignore missing or inaccessible registry entries.
        }
    }
}
