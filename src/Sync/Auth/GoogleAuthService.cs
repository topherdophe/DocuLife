using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocuLife.Core;
using DocuLife.Sync.Drive;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util;

namespace DocuLife.Sync.Auth;

public sealed record OAuthClientConfig(
    string ClientId,
    string ClientSecret,
    string? PickerApiKey = null,
    string AdminGuideUrl = "https://doculife.app/admin-guide");

public interface IOAuthConfigProvider
{
    OAuthClientConfig? GetConfig();
}

public sealed class DefaultOAuthConfigProvider : IOAuthConfigProvider
{
    private readonly AppPaths _paths;

    public DefaultOAuthConfigProvider(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
    }

    public OAuthClientConfig? GetConfig()
    {
        string? envClientId = Environment.GetEnvironmentVariable("DOCULIFE_GOOGLE_CLIENT_ID");
        string? envClientSecret = Environment.GetEnvironmentVariable("DOCULIFE_GOOGLE_CLIENT_SECRET");
        string? envPickerKey = Environment.GetEnvironmentVariable("DOCULIFE_GOOGLE_PICKER_API_KEY");
        string? envAdminGuide = Environment.GetEnvironmentVariable("DOCULIFE_ADMIN_GUIDE_URL");
        string adminGuideUrl = string.IsNullOrWhiteSpace(envAdminGuide)
            ? "https://doculife.app/admin-guide"
            : envAdminGuide.Trim();

        if (!string.IsNullOrWhiteSpace(envClientId) && !string.IsNullOrWhiteSpace(envClientSecret))
        {
            return new OAuthClientConfig(
                ClientId: envClientId.Trim(),
                ClientSecret: envClientSecret.Trim(),
                PickerApiKey: string.IsNullOrWhiteSpace(envPickerKey) ? null : envPickerKey.Trim(),
                AdminGuideUrl: adminGuideUrl);
        }

        string[] candidatePaths =
        [
            Path.Combine(_paths.RootDirectory, "client_secret.json"),
            Path.Combine(AppContext.BaseDirectory, "client_secret.json")
        ];

        foreach (string path in candidatePaths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            OAuthClientConfig? parsed = TryParseClientSecretFile(path, envPickerKey, adminGuideUrl);
            if (parsed is not null)
            {
                return parsed;
            }
        }

        return null;
    }

    private static OAuthClientConfig? TryParseClientSecretFile(string path, string? envPickerKey, string adminGuideUrl)
    {
        try
        {
            string json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("installed", out JsonElement installed))
            {
                root = installed;
            }
            else if (root.TryGetProperty("web", out JsonElement web))
            {
                root = web;
            }

            string? clientId = GetStringProperty(root, "client_id") ?? GetStringProperty(root, "ClientId");
            string? clientSecret = GetStringProperty(root, "client_secret") ?? GetStringProperty(root, "ClientSecret");
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                return null;
            }

            string? pickerKey = GetStringProperty(root, "picker_api_key")
                ?? GetStringProperty(root, "PickerApiKey")
                ?? (string.IsNullOrWhiteSpace(envPickerKey) ? null : envPickerKey.Trim());

            string? fileAdminUrl = GetStringProperty(root, "admin_guide_url") ?? GetStringProperty(root, "AdminGuideUrl");

            return new OAuthClientConfig(
                ClientId: clientId.Trim(),
                ClientSecret: clientSecret.Trim(),
                PickerApiKey: string.IsNullOrWhiteSpace(pickerKey) ? null : pickerKey.Trim(),
                AdminGuideUrl: string.IsNullOrWhiteSpace(fileAdminUrl) ? adminGuideUrl : fileAdminUrl.Trim());
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private static string? GetStringProperty(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(name, out JsonElement prop) &&
               prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }
}

public enum AuthStatus
{
    Succeeded,
    AdminBlocked,
    Cancelled,
    Failed,
    NotConfigured
}

public sealed record AuthResult(
    AuthStatus Status,
    GoogleAccountRecord? Account = null,
    string? ClientId = null,
    string? Message = null)
{
    public static AuthResult Succeeded(GoogleAccountRecord account) =>
        new(AuthStatus.Succeeded, Account: account);

    public static AuthResult AdminBlocked(string clientId, string message) =>
        new(AuthStatus.AdminBlocked, ClientId: clientId, Message: message);

    public static AuthResult Cancelled(string? message = null) =>
        new(AuthStatus.Cancelled, Message: message ?? "Sign-in was cancelled.");

    public static AuthResult Failed(string message) =>
        new(AuthStatus.Failed, Message: message);

    public static AuthResult NotConfigured(string message) =>
        new(AuthStatus.NotConfigured, Message: message);
}

public interface IGoogleAuthService
{
    Task<AuthResult> SignInInteractiveAsync(CancellationToken ct = default);
    Task<string> GetValidAccessTokenAsync(string accountEmail, CancellationToken ct = default);
    Task SignOutAsync(string accountEmail, CancellationToken ct = default);
}

public sealed class GoogleAuthService : IGoogleAuthService
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    private readonly IOAuthConfigProvider _configProvider;
    private readonly IAccountTokenStore _tokenStore;
    private readonly Action<string> _browserLauncher;
    private readonly TimeSpan _timeout;
    private readonly ConcurrentDictionary<string, TokenResponse> _accessTokenCache = new(StringComparer.OrdinalIgnoreCase);

    public GoogleAuthService(IOAuthConfigProvider configProvider, IAccountTokenStore tokenStore)
        : this(configProvider, tokenStore, LaunchSystemBrowser, DefaultTimeout)
    {
    }

    public GoogleAuthService(
        IOAuthConfigProvider configProvider,
        IAccountTokenStore tokenStore,
        Action<string>? browserLauncher,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(configProvider);
        ArgumentNullException.ThrowIfNull(tokenStore);

        _configProvider = configProvider;
        _tokenStore = tokenStore;
        _browserLauncher = browserLauncher ?? LaunchSystemBrowser;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<AuthResult> SignInInteractiveAsync(CancellationToken ct = default)
    {
        OAuthClientConfig? config = _configProvider.GetConfig();
        if (config is null || string.IsNullOrWhiteSpace(config.ClientId) || string.IsNullOrWhiteSpace(config.ClientSecret))
        {
            return AuthResult.NotConfigured(
                "Google OAuth client configuration is missing. Configure client_secret.json or user-secrets.");
        }

        int port = GetFreeLoopbackPort();
        string redirectUri = $"http://127.0.0.1:{port}/authorize/";
        string expectedState = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        using var flow = CreateFlow(config);
        AuthorizationCodeRequestUrl authRequest = flow.CreateAuthorizationCodeRequest(redirectUri);
        authRequest.State = expectedState;
        if (authRequest is GoogleAuthorizationCodeRequestUrl googleReq)
        {
            googleReq.AccessType = "offline";
            googleReq.Prompt = "consent";
        }

        string authUrl = authRequest.Build().AbsoluteUri;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        try
        {
            try
            {
                _browserLauncher(authUrl);
            }
            catch (Exception ex)
            {
                return AuthResult.Failed($"Could not open the system browser for Google sign-in: {ex.Message}");
            }

            HttpListenerContext? context = null;
            while (!timeoutCts.IsCancellationRequested)
            {
                HttpListenerContext candidate = await listener.GetContextAsync()
                    .WaitAsync(timeoutCts.Token)
                    .ConfigureAwait(false);

                string path = candidate.Request.Url?.AbsolutePath ?? string.Empty;
                if (string.Equals(path, "/authorize/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(path, "/authorize", StringComparison.OrdinalIgnoreCase))
                {
                    context = candidate;
                    break;
                }

                candidate.Response.StatusCode = 404;
                candidate.Response.Close();
            }

            if (context is null)
            {
                return AuthResult.Cancelled();
            }

            Dictionary<string, string> query = ParseQueryString(context.Request.Url?.Query);
            bool hasError = query.TryGetValue("error", out string? oauthError) && !string.IsNullOrWhiteSpace(oauthError);
            bool hasCode = query.TryGetValue("code", out string? code) && !string.IsNullOrWhiteSpace(code);
            query.TryGetValue("state", out string? returnedState);

            if (hasError)
            {
                await WriteHtmlResponseAsync(
                    context.Response,
                    "<html><body style='font-family:Segoe UI,sans-serif;padding:32px'><h2>Sign-in did not complete</h2><p>You can close this tab and return to DocuLife.</p></body></html>",
                    timeoutCts.Token).ConfigureAwait(false);

                if (IsAdminBlockedError(oauthError!))
                {
                    return AuthResult.AdminBlocked(config.ClientId, SyncRules.FormatAdminBlockedMessage(config.ClientId));
                }

                if (string.Equals(oauthError, "user_cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    return AuthResult.Cancelled();
                }

                query.TryGetValue("error_description", out string? desc);
                return AuthResult.Failed(string.IsNullOrWhiteSpace(desc) ? $"Google OAuth error: {oauthError}" : desc);
            }

            if (!hasCode || !string.Equals(returnedState, expectedState, StringComparison.Ordinal))
            {
                await WriteHtmlResponseAsync(
                    context.Response,
                    "<html><body style='font-family:Segoe UI,sans-serif;padding:32px'><h2>Sign-in failed</h2><p>Invalid authorization response. Please try again from DocuLife.</p></body></html>",
                    timeoutCts.Token).ConfigureAwait(false);
                return AuthResult.Failed("Authorization response was missing a valid code or state.");
            }

            await WriteHtmlResponseAsync(
                context.Response,
                "<html><body style='font-family:Segoe UI,sans-serif;padding:32px'><h2>Sign-in complete</h2><p>DocuLife received your authorization. You can close this tab and return to the app.</p></body></html>",
                timeoutCts.Token).ConfigureAwait(false);

            TokenResponse token;
            try
            {
                token = await flow.ExchangeCodeForTokenAsync("user", code!, redirectUri, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (TokenResponseException ex)
            {
                string errText = $"{ex.Error?.Error} {ex.Error?.ErrorDescription} {ex.Message}";
                if (IsAdminBlockedError(errText))
                {
                    return AuthResult.AdminBlocked(config.ClientId, SyncRules.FormatAdminBlockedMessage(config.ClientId));
                }

                return AuthResult.Failed($"Token exchange failed: {ex.Error?.ErrorDescription ?? ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(token.RefreshToken))
            {
                return AuthResult.Failed("Google did not return a refresh token. Please remove prior app access and sign in again.");
            }

            string email;
            string displayName;
            try
            {
                (email, displayName) = await FetchUserProfileAsync(flow, token, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (GoogleApiException ex)
            {
                string reasons = string.Join(" ", ex.Error?.Errors?.Select(e => e.Reason) ?? []);
                string combined = $"{reasons} {ex.Error?.Message} {ex.Message}";
                if (ex.HttpStatusCode == HttpStatusCode.Forbidden && IsAdminBlockedError(combined))
                {
                    return AuthResult.AdminBlocked(config.ClientId, SyncRules.FormatAdminBlockedMessage(config.ClientId));
                }

                return AuthResult.Failed($"Failed to fetch Google user profile: {ex.Error?.Message ?? ex.Message}");
            }
            catch (InvalidOperationException ex)
            {
                return AuthResult.Failed($"Failed to fetch Google user profile: {ex.Message}");
            }

            bool isWorkspace = IsWorkspaceEmail(email);
            GoogleAccountRecord saved = await _tokenStore.AddOrUpdateAccountAsync(
                email,
                displayName,
                isWorkspace,
                token.RefreshToken,
                ct).ConfigureAwait(false);

            _accessTokenCache[email] = token;
            return AuthResult.Succeeded(saved);
        }
        catch (OperationCanceledException)
        {
            return AuthResult.Cancelled(ct.IsCancellationRequested
                ? "Sign-in was cancelled."
                : "Sign-in timed out after 120 seconds.");
        }
        catch (Exception ex) when (ex is HttpRequestException)
        {
            return AuthResult.Failed($"Network error during Google sign-in: {ex.Message}");
        }
        finally
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // Best-effort listener shutdown.
            }

            listener.Close();
        }
    }

    public async Task<string> GetValidAccessTokenAsync(string accountEmail, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        string normalizedEmail = accountEmail.Trim();

        if (_accessTokenCache.TryGetValue(normalizedEmail, out TokenResponse? cached) &&
            !string.IsNullOrWhiteSpace(cached.AccessToken) &&
            !cached.IsStale)
        {
            return cached.AccessToken;
        }

        string? refreshToken = await _tokenStore.GetRefreshTokenAsync(normalizedEmail, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            await _tokenStore.MarkNeedsReauthAsync(normalizedEmail, true, ct).ConfigureAwait(false);
            throw new DriveTokenRevokedException(normalizedEmail, $"No refresh token stored for '{normalizedEmail}'.");
        }

        OAuthClientConfig config = _configProvider.GetConfig()
            ?? throw new InvalidOperationException("Google OAuth client configuration is missing.");

        using var flow = CreateFlow(config);
        try
        {
            TokenResponse refreshed = await flow.RefreshTokenAsync("user", refreshToken, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(refreshed.RefreshToken) &&
                !string.Equals(refreshed.RefreshToken, refreshToken, StringComparison.Ordinal))
            {
                GoogleAccountRecord? existing = _tokenStore.GetAccount(normalizedEmail);
                await _tokenStore.AddOrUpdateAccountAsync(
                    normalizedEmail,
                    existing?.DisplayName ?? normalizedEmail,
                    existing?.IsWorkspace ?? IsWorkspaceEmail(normalizedEmail),
                    refreshed.RefreshToken,
                    ct).ConfigureAwait(false);
            }

            _accessTokenCache[normalizedEmail] = refreshed;
            return refreshed.AccessToken;
        }
        catch (TokenResponseException ex)
        {
            string combined = $"{ex.Error?.Error} {ex.Error?.ErrorDescription} {ex.Message}";
            if (IsAdminBlockedError(combined))
            {
                throw new DriveAdminBlockedException(
                    config.ClientId,
                    SyncRules.FormatAdminBlockedMessage(config.ClientId),
                    ex);
            }

            if (combined.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase) ||
                combined.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
            {
                _accessTokenCache.TryRemove(normalizedEmail, out _);
                await _tokenStore.MarkNeedsReauthAsync(normalizedEmail, true, ct).ConfigureAwait(false);
                throw new DriveTokenRevokedException(
                    normalizedEmail,
                    $"Google authorization was revoked for '{normalizedEmail}'. Please sign in again.",
                    ex);
            }

            throw new DriveTokenRevokedException(normalizedEmail, ex.Message, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DriveOfflineException("Unable to reach Google OAuth endpoint.", ex);
        }
    }

    public async Task SignOutAsync(string accountEmail, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountEmail);
        string normalizedEmail = accountEmail.Trim();

        _accessTokenCache.TryRemove(normalizedEmail, out _);

        string? refreshToken = await _tokenStore.GetRefreshTokenAsync(normalizedEmail, ct).ConfigureAwait(false);
        OAuthClientConfig? config = _configProvider.GetConfig();
        if (!string.IsNullOrWhiteSpace(refreshToken) && config is not null)
        {
            try
            {
                using var flow = CreateFlow(config);
                await flow.RevokeTokenAsync("user", refreshToken, ct).ConfigureAwait(false);
            }
            catch
            {
                // Sign-out must still remove local credentials even when offline.
            }
        }

        await _tokenStore.RemoveAccountAsync(normalizedEmail, ct).ConfigureAwait(false);
    }

    private static GoogleAuthorizationCodeFlow CreateFlow(OAuthClientConfig config) =>
        new(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets
            {
                ClientId = config.ClientId,
                ClientSecret = config.ClientSecret
            },
            Scopes = [SyncRules.DriveFileScope]
        });

    private static async Task<(string Email, string DisplayName)> FetchUserProfileAsync(
        GoogleAuthorizationCodeFlow flow,
        TokenResponse token,
        CancellationToken ct)
    {
        var credential = new UserCredential(flow, "user", token);
        using var drive = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "DocuLife"
        });

        AboutResource.GetRequest req = drive.About.Get();
        req.Fields = "user(emailAddress,displayName)";
        Google.Apis.Drive.v3.Data.About about = await req.ExecuteAsync(ct).ConfigureAwait(false);

        string email = about.User?.EmailAddress ?? throw new InvalidOperationException("Google Drive profile did not include an email address.");
        string displayName = string.IsNullOrWhiteSpace(about.User?.DisplayName) ? email : about.User.DisplayName;
        return (email, displayName);
    }

    private static bool IsWorkspaceEmail(string email)
    {
        int at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1)
        {
            return false;
        }

        string domain = email[(at + 1)..];
        return !string.Equals(domain, "gmail.com", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(domain, "googlemail.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAdminBlockedError(string errorText) =>
        errorText.Contains("admin_policy_enforced", StringComparison.OrdinalIgnoreCase) ||
        errorText.Contains("access_denied", StringComparison.OrdinalIgnoreCase) ||
        errorText.Contains("org_internal", StringComparison.OrdinalIgnoreCase);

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

    private static async Task WriteHtmlResponseAsync(HttpListenerResponse response, string html, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(html);
        response.StatusCode = 200;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        response.Close();
    }

    private static Dictionary<string, string> ParseQueryString(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        string trimmed = query.TrimStart('?');
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq < 0)
            {
                result[DecodeQueryComponent(pair)] = string.Empty;
            }
            else
            {
                string key = DecodeQueryComponent(pair[..eq]);
                string value = DecodeQueryComponent(pair[(eq + 1)..]);
                result[key] = value;
            }
        }

        return result;
    }

    private static string DecodeQueryComponent(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));
}
