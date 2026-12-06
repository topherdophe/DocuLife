namespace DocuLife.Core.Formats;

public static class SupportedDocumentFormats
{
    public static readonly IReadOnlySet<string> NativeOpenExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".docx",
            ".rtf",
            ".txt",
            ".md"
        };

    public static bool IsSupportedOpenExtension(string extension, bool includeGdoc)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        string normalized = NormalizeExtension(extension);
        if (NativeOpenExtensions.Contains(normalized))
        {
            return true;
        }

        return includeGdoc && string.Equals(normalized, ".gdoc", StringComparison.OrdinalIgnoreCase);
    }

    public static bool RequiresSaveAsDocx(string? originalPath)
    {
        if (string.IsNullOrWhiteSpace(originalPath))
        {
            return false;
        }

        string ext = Path.GetExtension(originalPath);
        return string.Equals(ext, ".rtf", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetSuggestedDocxSavePath(string originalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalPath);
        return Path.ChangeExtension(originalPath, ".docx");
    }

    private static string NormalizeExtension(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.StartsWith('.'))
        {
            return trimmed;
        }

        string fromPath = Path.GetExtension(trimmed);
        return string.IsNullOrEmpty(fromPath) ? "." + trimmed : fromPath;
    }
}
