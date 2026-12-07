using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DocuLife.Sync.Auth;

public sealed record PickedDriveFile(
    string FileId,
    string Name,
    string MimeType,
    bool IsNativeGoogleDoc);

public interface IDrivePickerService
{
    Task<IReadOnlyList<PickedDriveFile>> PickFilesAsync(string accountEmail, CancellationToken ct = default);
}

public sealed class DrivePickerService : IDrivePickerService
{
    public const string GoogleDocMimeType = "application/vnd.google-apps.document";
    public const string DocxMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    private readonly IGoogleAuthService _authService;
    private readonly IOAuthConfigProvider _configProvider;
    private readonly Action<string> _browserLauncher;
    private readonly TimeSpan _timeout;

    public DrivePickerService(IGoogleAuthService authService, IOAuthConfigProvider configProvider)
        : this(authService, configProvider, LaunchSystemBrowser, DefaultTimeout)
    {
    }

    public DrivePickerService(
        IGoogleAuthService authService,
        IOAuthConfigProvider configProvider,
        Action<string>? browserLauncher,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(authService);
        ArgumentNullException.ThrowIfNull(configProvider);

        _authService = authService;
        _configProvider = configProvider;
        _browserLauncher = browserLauncher ?? LaunchSystemBrowser;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<IReadOnlyList<PickedDriveFile>> PickFilesAsync(string accountEmail, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);

        OAuthClientConfig config = _configProvider.GetConfig()
            ?? throw new InvalidOperationException("Google OAuth client configuration is missing. Configure client_secret.json or user-secrets.");

        string accessToken = await _authService.GetValidAccessTokenAsync(accountEmail, ct).ConfigureAwait(false);
        int port = GetFreeLoopbackPort();
        string prefix = $"http://127.0.0.1:{port}/";
        string pickerUrl = $"{prefix}picker";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        try
        {
            _browserLauncher(pickerUrl);

            while (!timeoutCts.IsCancellationRequested)
            {
                HttpListenerContext ctx = await listener.GetContextAsync()
                    .WaitAsync(timeoutCts.Token)
                    .ConfigureAwait(false);

                bool responseClosed = false;
                try
                {
                    string path = ctx.Request.Url?.AbsolutePath ?? string.Empty;

                    if (string.Equals(path, "/picker", StringComparison.OrdinalIgnoreCase))
                    {
                        string html = BuildPickerHtml(accessToken, config.ClientId, config.PickerApiKey);
                        await WriteResponseAsync(ctx.Response, 200, "text/html; charset=utf-8", html, timeoutCts.Token)
                            .ConfigureAwait(false);
                        responseClosed = true;
                        continue;
                    }

                    if (string.Equals(path, "/picker-callback", StringComparison.OrdinalIgnoreCase))
                    {
                        List<PickedDriveFile>? picked = await ParseCallbackAsync(ctx.Request, timeoutCts.Token)
                            .ConfigureAwait(false);
                        if (picked is null)
                        {
                            await WriteResponseAsync(
                                ctx.Response,
                                400,
                                "application/json; charset=utf-8",
                                "{\"error\":\"Invalid JSON payload.\"}",
                                timeoutCts.Token).ConfigureAwait(false);
                            responseClosed = true;
                            return [];
                        }

                        await WriteResponseAsync(ctx.Response, 200, "application/json; charset=utf-8", "{\"status\":\"picked\"}", timeoutCts.Token)
                            .ConfigureAwait(false);
                        responseClosed = true;
                        return picked;
                    }

                    if (string.Equals(path, "/picker-cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteResponseAsync(ctx.Response, 200, "application/json; charset=utf-8", "{\"status\":\"cancelled\"}", timeoutCts.Token)
                            .ConfigureAwait(false);
                        responseClosed = true;
                        return [];
                    }

                    await WriteResponseAsync(ctx.Response, 404, "text/plain; charset=utf-8", "Not found", timeoutCts.Token)
                        .ConfigureAwait(false);
                    responseClosed = true;
                }
                finally
                {
                    if (!responseClosed)
                    {
                        try
                        {
                            ctx.Response.Close();
                        }
                        catch
                        {
                            // Best-effort cleanup.
                        }
                    }
                }
            }

            return [];
        }
        finally
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // Best-effort cleanup.
            }

            listener.Close();
        }
    }

    private static async Task<List<PickedDriveFile>?> ParseCallbackAsync(HttpListenerRequest request, CancellationToken ct)
    {
        var results = new List<PickedDriveFile>();

        if (string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
            string body = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("files", out JsonElement filesEl) && filesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in filesEl.EnumerateArray())
                        {
                            AddPickedElement(item, results);
                        }
                    }
                    else if (root.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in root.EnumerateArray())
                        {
                            AddPickedElement(item, results);
                        }
                    }
                    else if (root.ValueKind == JsonValueKind.Object)
                    {
                        AddPickedElement(root, results);
                    }
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            return results;
        }

        string? fileId = request.QueryString["fileId"];
        if (!string.IsNullOrWhiteSpace(fileId))
        {
            string name = request.QueryString["name"] ?? $"{fileId}.docx";
            string mimeType = request.QueryString["mimeType"] ?? DocxMimeType;
            results.Add(new PickedDriveFile(
                FileId: fileId,
                Name: name,
                MimeType: mimeType,
                IsNativeGoogleDoc: string.Equals(mimeType, GoogleDocMimeType, StringComparison.OrdinalIgnoreCase)));
        }

        return results;
    }

    private static void AddPickedElement(JsonElement item, List<PickedDriveFile> results)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        string? id = GetString(item, "fileId") ?? GetString(item, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        string name = GetString(item, "name") ?? $"{id}.docx";
        string mimeType = GetString(item, "mimeType") ?? DocxMimeType;
        results.Add(new PickedDriveFile(
            FileId: id,
            Name: name,
            MimeType: mimeType,
            IsNativeGoogleDoc: string.Equals(mimeType, GoogleDocMimeType, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? GetString(JsonElement item, string property)
    {
        return item.TryGetProperty(property, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }

    private static string BuildPickerHtml(string accessToken, string clientId, string? pickerApiKey)
    {
        string appId = ExtractCloudProjectNumber(clientId);
        string tokenJson = JsonSerializer.Serialize(accessToken);
        string apiKeyJson = JsonSerializer.Serialize(pickerApiKey ?? string.Empty);
        string appIdJson = JsonSerializer.Serialize(appId);

        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <title>Open from Google Drive — DocuLife</title>
              <style>
                body { font-family: 'Segoe UI', sans-serif; padding: 32px; background: #f8fafc; color: #0f172a; }
                .card { max-width: 560px; margin: 40px auto; background: #fff; border: 1px solid #e2e8f0; border-radius: 10px; padding: 24px; }
                button { background: #1d4ed8; color: #fff; border: none; border-radius: 6px; padding: 10px 16px; cursor: pointer; font-size: 14px; }
                button.secondary { background: #e2e8f0; color: #0f172a; margin-left: 8px; }
              </style>
              <script src="https://apis.google.com/js/api.js"></script>
            </head>
            <body>
              <div class="card">
                <h2>Choose a document from Google Drive</h2>
                <p id="status">Loading Google Picker...</p>
                <button id="retryBtn" style="display:none" onclick="openPicker()">Open Picker</button>
                <button class="secondary" onclick="cancelPicker()">Cancel</button>
              </div>
              <script>
                const accessToken = {{tokenJson}};
                const apiKey = {{apiKeyJson}};
                const appId = {{appIdJson}};

                function openPicker() {
                  if (!window.google || !window.google.picker) {
                    document.getElementById('status').textContent = 'Google Picker library could not be loaded.';
                    document.getElementById('retryBtn').style.display = 'inline-block';
                    return;
                  }
                  const docsView = new google.picker.DocsView(google.picker.ViewId.DOCS)
                    .setMimeTypes('{{DocxMimeType}},{{GoogleDocMimeType}}');
                  const builder = new google.picker.PickerBuilder()
                    .addView(docsView)
                    .setOAuthToken(accessToken)
                    .setAppId(appId)
                    .setCallback(pickerCallback);
                  if (apiKey) {
                    builder.setDeveloperKey(apiKey);
                  }
                  const picker = builder.build();
                  picker.setVisible(true);
                }

                async function pickerCallback(data) {
                  if (data.action === google.picker.Action.PICKED) {
                    const files = (data.docs || []).map(d => ({
                      fileId: d.id,
                      name: d.name,
                      mimeType: d.mimeType
                    }));
                    await fetch('/picker-callback', {
                      method: 'POST',
                      headers: { 'Content-Type': 'application/json' },
                      body: JSON.stringify({ files })
                    });
                    document.getElementById('status').textContent = 'Document selected. You can close this tab.';
                  } else if (data.action === google.picker.Action.CANCEL) {
                    await cancelPicker();
                  }
                }

                async function cancelPicker() {
                  await fetch('/picker-cancel', { method: 'POST' });
                  document.getElementById('status').textContent = 'Cancelled. You can close this tab.';
                }

                if (window.gapi) {
                  gapi.load('picker', { callback: openPicker });
                } else {
                  document.getElementById('status').textContent = 'Google API loader unavailable.';
                }
              </script>
            </body>
            </html>
            """;
    }

    private static string ExtractCloudProjectNumber(string clientId)
    {
        int dash = clientId.IndexOf('-');
        return dash > 0 ? clientId[..dash] : clientId;
    }

    private static int GetFreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static void LaunchSystemBrowser(string url)
    {
        Process.Start(new ProcessStartInfo(url)
        {
            UseShellExecute = true
        });
    }

    private static async Task WriteResponseAsync(
        HttpListenerResponse response,
        int statusCode,
        string contentType,
        string content,
        CancellationToken ct)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            response.StatusCode = statusCode;
            response.ContentType = contentType;
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        }
        finally
        {
            response.Close();
        }
    }
}
