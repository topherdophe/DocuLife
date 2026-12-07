using System.Net.Http.Json;
using System.Text;
using DocuLife.Core;
using DocuLife.Core.Storage;
using DocuLife.Sync.Auth;
using DocuLife.Sync.Engine;

namespace DocuLife.Sync.Tests;

public sealed class AuthAndAdminBlockedTests
{
    private sealed class StubGoogleAuthService(string accessToken) : IGoogleAuthService
    {
        public Task<AuthResult> SignInInteractiveAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<string> GetValidAccessTokenAsync(string accountEmail, CancellationToken ct = default) =>
            Task.FromResult(accessToken);

        public Task SignOutAsync(string accountEmail, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task DpapiAccountTokenStore_EncryptsRefreshTokensAtRest_AndSupportsMultiAccountOperations()
    {
        Assert.True(OperatingSystem.IsWindows(), "DPAPI account protection tests run on Windows.");

        string tempDir = Path.Combine(Path.GetTempPath(), $"doculife-dpapi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new AppPaths(tempDir);
            var protector = new DpapiTokenProtector();
            var store = new DpapiAccountTokenStore(paths, protector);

            const string personalToken = "1//0-personal-refresh-secret-token-xyz";
            const string workToken = "1//0-workspace-refresh-secret-token-abc";

            await store.AddOrUpdateAccountAsync("alice@gmail.com", "Alice Personal", isWorkspace: false, personalToken);
            await store.AddOrUpdateAccountAsync("bob@acme-corp.com", "Bob Work", isWorkspace: true, workToken);

            string accountsJsonPath = Path.Combine(paths.RootDirectory, "accounts.json");
            Assert.True(File.Exists(accountsJsonPath));
            string rawDiskJson = await File.ReadAllTextAsync(accountsJsonPath);
            Assert.DoesNotContain(personalToken, rawDiskJson, StringComparison.Ordinal);
            Assert.DoesNotContain(workToken, rawDiskJson, StringComparison.Ordinal);

            // Re-open store from disk and decrypt tokens for both accounts.
            var reopened = new DpapiAccountTokenStore(paths, protector);
            IReadOnlyList<GoogleAccountRecord> accounts = reopened.GetAccounts();
            Assert.Equal(2, accounts.Count);
            Assert.Contains(accounts, a => a.Email == "alice@gmail.com" && !a.IsWorkspace);
            Assert.Contains(accounts, a => a.Email == "bob@acme-corp.com" && a.IsWorkspace);
            Assert.Equal(personalToken, await reopened.GetRefreshTokenAsync("alice@gmail.com"));
            Assert.Equal(workToken, await reopened.GetRefreshTokenAsync("bob@acme-corp.com"));

            await reopened.MarkNeedsReauthAsync("bob@acme-corp.com", needsReauth: true);
            Assert.True(reopened.GetAccount("bob@acme-corp.com")!.NeedsReauth);
            Assert.False(reopened.GetAccount("alice@gmail.com")!.NeedsReauth);

            await reopened.RemoveAccountAsync("bob@acme-corp.com");
            GoogleAccountRecord remaining = Assert.Single(reopened.GetAccounts());
            Assert.Equal("alice@gmail.com", remaining.Email);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task SyncEngine_TokenRevoked_MarksNeedsReauth_SetsErrorState_AndRaisesAccountReauthRequired()
    {
        const string accountEmail = "revoked@gmail.com";
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync(accountEmail);

        string localPath = harness.CreateLocalDoc("Revoked.docx", "v1");
        await harness.Engine.EnableSyncAsync(localPath, accountEmail);

        File.WriteAllText(localPath, "v2-local");
        harness.DriveClient.SetAccountTokenRevoked(accountEmail, revoked: true);

        AccountReauthEventArgs? reauthEvent = null;
        harness.Engine.AccountReauthRequired += (_, e) => reauthEvent = e;

        await harness.Engine.SyncFileNowAsync(localPath);

        Assert.NotNull(reauthEvent);
        Assert.Equal(accountEmail, reauthEvent!.AccountEmail);
        Assert.True(harness.AccountStore.GetAccount(accountEmail)!.NeedsReauth);
        DocumentRecord updated = harness.DocumentIndex.GetByLocalPath(localPath)!;
        Assert.Equal(FileSyncState.Error, updated.SyncState);
        Assert.False(string.IsNullOrWhiteSpace(updated.LastError));
    }

    [Fact]
    public async Task SyncEngine_AdminBlocked_SetsErrorState_AndRaisesAdminBlockedWithOfflineAssuranceAndClientId()
    {
        const string accountEmail = "employee@restricted-org.com";
        const string clientId = "987654-testclient.apps.googleusercontent.com";

        using var harness = new SyncTestHarness(
            oauthConfig: new OAuthClientConfig(clientId, "test-secret"));
        await harness.SeedAccountAsync(accountEmail, isWorkspace: true);

        string localPath = harness.CreateLocalDoc("OrgDoc.docx", "v1");
        await harness.Engine.EnableSyncAsync(localPath, accountEmail);

        File.WriteAllText(localPath, "v2-local");
        harness.DriveClient.SetAccountAdminBlocked(accountEmail, clientId);

        AdminBlockedEventArgs? blockedEvent = null;
        harness.Engine.AdminBlocked += (_, e) => blockedEvent = e;

        await harness.Engine.SyncFileNowAsync(localPath);

        Assert.NotNull(blockedEvent);
        Assert.Equal(accountEmail, blockedEvent!.AccountEmail);
        Assert.Equal(clientId, blockedEvent.ClientId);
        Assert.Contains("Your organisation blocks Drive access for this app. Editing still works on this PC.", blockedEvent.Message);
        Assert.Contains(clientId, blockedEvent.Message);

        DocumentRecord updated = harness.DocumentIndex.GetByLocalPath(localPath)!;
        Assert.Equal(FileSyncState.Error, updated.SyncState);
        Assert.Contains("Editing still works on this PC", updated.LastError);
    }

    [Fact]
    public async Task GoogleAuthService_UnconfiguredOAuth_ReturnsNotConfiguredWithoutThrowing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"doculife-auth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new AppPaths(tempDir);
            var accountStore = new DpapiAccountTokenStore(paths, new TestTokenProtector());
            var authService = new GoogleAuthService(
                new StaticOAuthConfigProvider(null),
                accountStore,
                browserLauncher: _ => { });

            AuthResult result = await authService.SignInInteractiveAsync();

            Assert.Equal(AuthStatus.NotConfigured, result.Status);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task DrivePickerService_LoopbackPickerAndCallback_ReturnsPickedFilesAndCleansUpListener()
    {
        var authService = new StubGoogleAuthService("fake-access-token");
        var configProvider = new StaticOAuthConfigProvider(
            new OAuthClientConfig("test-client-id.apps.googleusercontent.com", "test-secret", PickerApiKey: "test-api-key"));

        Uri? launchedPickerUri = null;
        string? pickerHtml = null;
        Task? callbackTask = null;

        var pickerService = new DrivePickerService(
            authService,
            configProvider,
            browserLauncher: url =>
            {
                launchedPickerUri = new Uri(url);
                callbackTask = Task.Run(async () =>
                {
                    using var http = new HttpClient();
                    pickerHtml = await http.GetStringAsync(launchedPickerUri);

                    Uri callbackUri = new(launchedPickerUri.GetLeftPart(UriPartial.Authority) + "/picker-callback");
                    var payload = new
                    {
                        files = new[]
                        {
                            new
                            {
                                fileId = "picked-file-1",
                                name = "QuarterlyReview.docx",
                                mimeType = FakeDriveClient.DocxMimeType
                            },
                            new
                            {
                                fileId = "picked-gdoc-2",
                                name = "Project Spec",
                                mimeType = FakeDriveClient.GoogleDocMimeType
                            }
                        }
                    };

                    using HttpResponseMessage response = await http.PostAsJsonAsync(callbackUri, payload);
                    response.EnsureSuccessStatusCode();
                });
            },
            timeout: TimeSpan.FromSeconds(10));

        IReadOnlyList<PickedDriveFile> picked = await pickerService.PickFilesAsync("alice@gmail.com");
        if (callbackTask is not null)
        {
            await callbackTask;
        }

        Assert.NotNull(launchedPickerUri);
        Assert.NotNull(pickerHtml);
        Assert.Contains("/picker-callback", pickerHtml);

        Assert.Equal(2, picked.Count);
        Assert.Equal("picked-file-1", picked[0].FileId);
        Assert.Equal("QuarterlyReview.docx", picked[0].Name);
        Assert.False(picked[0].IsNativeGoogleDoc);

        Assert.Equal("picked-gdoc-2", picked[1].FileId);
        Assert.Equal("Project Spec", picked[1].Name);
        Assert.True(picked[1].IsNativeGoogleDoc);

        // Listener must be closed/disposed once PickFilesAsync completes.
        using var verifyClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await verifyClient.GetAsync(launchedPickerUri));
    }
}
