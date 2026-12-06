using System.Text.Json;

namespace DocuLife.Core.Formats;

public sealed record GdocMetadata(
    string DocId,
    string? Email,
    string? Url,
    string? ResourceId);

public static class GdocFileParser
{
    public static bool TryParse(string json, out GdocMetadata? metadata, out string? error)
    {
        metadata = null;
        error = null;

        if (string.IsNullOrEmpty(json))
        {
            error = "The .gdoc file is empty.";
            return false;
        }

        json = json.TrimStart('\uFEFF');

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "The .gdoc file is empty.";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = $"Invalid .gdoc JSON: {ex.Message}";
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The .gdoc root JSON value must be an object.";
                return false;
            }

            string? docId = TryGetStringProperty(doc.RootElement, "doc_id", "docId");
            string? email = TryGetStringProperty(doc.RootElement, "email");
            string? url = TryGetStringProperty(doc.RootElement, "url");
            string? resourceId = TryGetStringProperty(doc.RootElement, "resource_id", "resourceId");

            if (string.IsNullOrWhiteSpace(docId) && !string.IsNullOrWhiteSpace(resourceId))
            {
                int colonIndex = resourceId.IndexOf(':');
                if (colonIndex >= 0 && colonIndex < resourceId.Length - 1)
                {
                    docId = resourceId[(colonIndex + 1)..].Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(docId) && !string.IsNullOrWhiteSpace(url))
            {
                docId = TryExtractDocIdFromUrl(url);
            }

            if (string.IsNullOrWhiteSpace(docId))
            {
                error = "The .gdoc file does not contain a 'doc_id' field.";
                return false;
            }

            metadata = new GdocMetadata(
                docId.Trim(),
                string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
                string.IsNullOrWhiteSpace(url) ? null : url.Trim(),
                string.IsNullOrWhiteSpace(resourceId) ? null : resourceId.Trim());
            return true;
        }
    }

    public static GdocMetadata ParseFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string json = File.ReadAllText(filePath);
        if (!TryParse(json, out GdocMetadata? metadata, out string? error) || metadata is null)
        {
            throw new FormatException(error ?? $"Failed to parse .gdoc file '{filePath}'.");
        }

        return metadata;
    }

    private static string? TryGetStringProperty(JsonElement obj, params string[] names)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            foreach (string name in names)
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    return prop.Value.GetString();
                }
            }
        }

        return null;
    }

    private static string? TryExtractDocIdFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        string query = uri.Query;
        if (!string.IsNullOrEmpty(query))
        {
            foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && string.Equals(part[..eq], "id", StringComparison.OrdinalIgnoreCase))
                {
                    string val = Uri.UnescapeDataString(part[(eq + 1)..]);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
            }
        }

        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], "d", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(segments[i + 1]))
            {
                return segments[i + 1];
            }
        }

        return null;
    }
}
