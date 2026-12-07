using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DocuLife.Core;
using DocuLife.Core.Formats;
using DocuLife.Core.Storage;
using DocuLife.Sync.Auth;
using DocuLife.Sync.Drive;
using DocuLife.Sync.Engine;
using Microsoft.Data.Sqlite;

namespace DocuLife.Sync.Tests;

public sealed class SyncBoundaryAndConcurrencyTests : IDisposable
{
    private readonly string _tempRoot;

    public SyncBoundaryAndConcurrencyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_SyncBoundary_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task DpapiAccountTokenStore_ConcurrentOperationsAndCaseInsensitiveLookup_WorkSafely()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "accounts"));
        paths.EnsureDirectoriesExist();
        var store = new DpapiAccountTokenStore(paths, new TestTokenProtector());

        // Phase 1: concurrent upsert/read/case-insensitive lookup on shared keys without cross-task deletion race.
        IEnumerable<Task> sharedTasks = Enumerable.Range(0, 16).Select(async i =>
        {
            string email = $"User{i % 4}@Example.COM";
            await store.AddOrUpdateAccountAsync(email, $"User {i}", isWorkspace: i % 2 == 0, $"tok-{i}");
            _ = store.GetAccounts();
            GoogleAccountRecord? found = store.GetAccount($"  user{i % 4}@example.com  ");
            Assert.NotNull(found);
            string? token = await store.GetRefreshTokenAsync(email);
            Assert.False(string.IsNullOrWhiteSpace(token));
        });

        await Task.WhenAll(sharedTasks);

        // Phase 2: concurrent upsert + MarkNeedsReauth + lookup + removal on disjoint keys.
        IEnumerable<Task> disjointTasks = Enumerable.Range(0, 24).Select(async i =>
        {
            string email = $"Disjoint{i}@Example.COM";
            await store.AddOrUpdateAccountAsync(email, $"Disjoint {i}", isWorkspace: i % 2 == 0, $"tok-{i}");
            await store.MarkNeedsReauthAsync(email, i % 3 == 0);
            GoogleAccountRecord? found = store.GetAccount($"  disjoint{i}@example.com  ");
            Assert.NotNull(found);
            Assert.Equal(i % 3 == 0, found!.NeedsReauth);
            Assert.Equal($"tok-{i}", await store.GetRefreshTokenAsync(email));
            if (i % 5 == 0)
            {
                await store.RemoveAccountAsync(email);
                Assert.Null(store.GetAccount(email));
            }
        });

        await Task.WhenAll(disjointTasks);

        Assert.Null(store.GetAccount("missing@example.com"));
        Assert.Null(store.GetAccount("   "));
        Assert.Null(await store.GetRefreshTokenAsync(""));
    }

    [Fact]
    public async Task DrivePickerService_MissingFieldsCancelEndpointAndCancellation_CleanUpListenerAndReleasePort()
    {
        var auth = new StubAuthService("fake-token");
        var cfg = new StaticOAuthConfigProvider(new OAuthClientConfig("123456-test.apps.googleusercontent.com", "secret"));

        // 1. Missing fields + 404 unknown route + /picker-callback with empty/invalid items returns []
        Task? httpTask1 = null;
        var picker1 = new DrivePickerService(auth, cfg, url =>
        {
            var baseUri = new Uri(url);
            string authority = baseUri.GetLeftPart(UriPartial.Authority);
            httpTask1 = Task.Run(async () =>
            {
                using var http = new HttpClient();
                HttpResponseMessage unknownResp = await http.GetAsync($"{authority}/unknown-route");
                Assert.Equal(HttpStatusCode.NotFound, unknownResp.StatusCode);

                var payload = new
                {
                    files = new object[]
                    {
                        new { name = "no-id.docx" },
                        new { fileId = 123, name = "numeric-id.docx" }
                    }
                };
                using HttpResponseMessage cbResp = await http.PostAsJsonAsync($"{authority}/picker-callback", payload);
                cbResp.EnsureSuccessStatusCode();
            });
        }, timeout: TimeSpan.FromSeconds(5));

        IReadOnlyList<PickedDriveFile> picked1 = await picker1.PickFilesAsync("alice@gmail.com");
        if (httpTask1 is not null)
        {
            await httpTask1;
        }
        Assert.Empty(picked1);

        // 2. /picker-cancel returns [] cleanly
        Task? httpTask2 = null;
        var picker2 = new DrivePickerService(auth, cfg, url =>
        {
            string authority = new Uri(url).GetLeftPart(UriPartial.Authority);
            httpTask2 = Task.Run(async () =>
            {
                using var http = new HttpClient();
                using HttpResponseMessage resp = await http.PostAsync($"{authority}/picker-cancel", content: null);
                resp.EnsureSuccessStatusCode();
            });
        }, timeout: TimeSpan.FromSeconds(5));

        IReadOnlyList<PickedDriveFile> picked2 = await picker2.PickFilesAsync("alice@gmail.com");
        if (httpTask2 is not null)
        {
            await httpTask2;
        }
        Assert.Empty(picked2);

        // 3. Cancellation closes HttpListener and releases the loopback TCP port
        using var cts = new CancellationTokenSource();
        Uri? launchedUri = null;
        var picker3 = new DrivePickerService(auth, cfg, url =>
        {
            launchedUri = new Uri(url);
            cts.CancelAfter(100);
        }, timeout: TimeSpan.FromSeconds(10));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            picker3.PickFilesAsync("alice@gmail.com", cts.Token));

        Assert.NotNull(launchedUri);
        await Task.Delay(100);
        using var tcp = new TcpListener(IPAddress.Loopback, launchedUri!.Port);
        tcp.Start();
        tcp.Stop();
    }

    [Theory]
    [InlineData("?error=admin_policy_enforced", AuthStatus.AdminBlocked)]
    [InlineData("?error=access_denied", AuthStatus.AdminBlocked)]
    [InlineData("?error=user_cancelled", AuthStatus.Cancelled)]
    [InlineData("?code=abc&state=wrong-state", AuthStatus.Failed)]
    public async Task GoogleAuthService_LoopbackErrorAndStateMismatch_ReturnExpectedStatus(
        string querySuffix,
        AuthStatus expectedStatus)
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, $"auth_{Guid.NewGuid():N}"));
        paths.EnsureDirectoriesExist();
        var store = new DpapiAccountTokenStore(paths, new TestTokenProtector());
        var cfg = new StaticOAuthConfigProvider(new OAuthClientConfig("client-123", "secret-456"));

        Task? httpTask = null;
        var authService = new GoogleAuthService(cfg, store, url =>
        {
            var u = new Uri(url);
            string redirectParam = u.Query.TrimStart('?').Split('&')
                .First(p => p.StartsWith("redirect_uri=", StringComparison.OrdinalIgnoreCase));
            string redirectUri = Uri.UnescapeDataString(redirectParam["redirect_uri=".Length..]);
            httpTask = Task.Run(async () =>
            {
                using var http = new HttpClient();
                await http.GetAsync(redirectUri + querySuffix);
            });
        }, timeout: TimeSpan.FromSeconds(5));

        AuthResult result = await authService.SignInInteractiveAsync();
        if (httpTask is not null)
        {
            await httpTask;
        }

        Assert.Equal(expectedStatus, result.Status);
    }

    [Fact]
    public async Task SqliteSyncQueueStore_ConcurrentWithDocumentIndex_DeduplicatesCaseInsensitivelyAndCapsBackoff()
    {
        Assert.Equal(TimeSpan.FromSeconds(300), SqliteSyncQueueStore.GetBackoffDelay(100));

        var paths = new AppPaths(Path.Combine(_tempRoot, "queuesql"));
        paths.EnsureDirectoriesExist();
        var docIndex = new SqliteDocumentIndex(paths);
        var queue = new SqliteSyncQueueStore(paths);

        await Task.WhenAll(
            Task.Run(() => docIndex.Initialize()),
            Task.Run(() => queue.Initialize()));

        IEnumerable<Task> workers = Enumerable.Range(0, 16).Select(workerId => Task.Run(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                string docPath = $@"C:\Sync\File_{i % 4}.docx";
                queue.Enqueue(i % 2 == 0 ? docPath : docPath.ToLowerInvariant(), "u@x.com", "Upload", $"err-{workerId}");
                docIndex.Upsert(new DocumentRecord
                {
                    LocalPath = docPath,
                    SyncEnabled = true,
                    AccountEmail = "u@x.com"
                });

                IReadOnlyList<SyncQueueItem> due = queue.GetDueItems();
                if (due.Count > 0)
                {
                    queue.MarkRetryFailed(due[0].Id, "retry", DateTimeOffset.UtcNow);
                }

                _ = docIndex.GetSyncEnabled();
                queue.SetChangePageToken($"acc{workerId % 2}@x.com", $"tok-{i}");
                _ = queue.GetChangePageToken($"acc{workerId % 2}@x.com");
            }
        }));

        await Task.WhenAll(workers);

        Assert.Equal(4, queue.GetAll().Count);
        Assert.Equal(4, docIndex.GetSyncEnabled().Count);
    }

    [Fact]
    public async Task SyncEngine_ConcurrentOperationsAcrossTwoAccounts_RemainConsistent()
    {
        using var harness = new SyncTestHarness(debounceDelay: TimeSpan.FromMilliseconds(20));
        await harness.SeedAccountAsync("alice@gmail.com");
        await harness.SeedAccountAsync("bob@acme.com", isWorkspace: true);

        string f1 = harness.CreateLocalDoc("Shared1.docx", "s1-v0");
        string f2 = harness.CreateLocalDoc("Shared2.docx", "s2-v0");
        await harness.Engine.EnableSyncAsync(f1, "alice@gmail.com");
        await harness.Engine.EnableSyncAsync(f2, "bob@acme.com");

        IEnumerable<Task> tasks = Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            await harness.Engine.SyncFileNowAsync(i % 2 == 0 ? f1 : f2);
            harness.Engine.SchedulePush(f1);
            await harness.Engine.PullChangesAsync();
            await harness.Engine.FlushQueueAsync();
        }));

        await Task.WhenAll(tasks);
        await Task.Delay(120);

        Assert.Equal(FileSyncState.Synced, harness.DocumentIndex.GetByLocalPath(f1)!.SyncState);
        Assert.Equal(FileSyncState.Synced, harness.DocumentIndex.GetByLocalPath(f2)!.SyncState);
    }

    [Fact]
    public async Task SyncEngine_FourSameDayConflicts_ProduceUniqueNumberedConflictCopies()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync("c@gmail.com");

        string localPath = harness.CreateLocalDoc("MultiConflict.docx", "base");
        await harness.Engine.EnableSyncAsync(localPath, "c@gmail.com");
        string driveId = harness.DocumentIndex.GetByLocalPath(localPath)!.DriveFileId!;

        List<string> conflictPaths = [];
        harness.Engine.ConflictDetected += (_, e) => conflictPaths.Add(e.ConflictCopyPath);

        for (int i = 1; i <= 4; i++)
        {
            File.WriteAllText(localPath, $"local-{i}");
            harness.DriveClient.SimulateRemoteEdit("c@gmail.com", driveId, Encoding.UTF8.GetBytes($"remote-{i}"));
            SyncAction action = await harness.Engine.SyncFileNowAsync(localPath);
            Assert.Equal(SyncAction.ConflictKeepBoth, action);
        }

        Assert.Equal(4, conflictPaths.Count);
        Assert.Equal(4, conflictPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        string todayIso = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        Assert.EndsWith($"MultiConflict (Google copy {todayIso}).docx", conflictPaths[0], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith($"MultiConflict (Google copy {todayIso}) (2).docx", conflictPaths[1], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith($"MultiConflict (Google copy {todayIso}) (3).docx", conflictPaths[2], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith($"MultiConflict (Google copy {todayIso}) (4).docx", conflictPaths[3], StringComparison.OrdinalIgnoreCase);

        for (int i = 0; i < 4; i++)
        {
            Assert.Equal($"remote-{i + 1}", File.ReadAllText(conflictPaths[i]));
        }
    }

    [Fact]
    public async Task SyncEngine_MultiAccountPullIsolation_RevokedAccountDoesNotBlockHealthyAccount()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync("alice@gmail.com");
        await harness.SeedAccountAsync("bob@acme.com", isWorkspace: true);

        string aliceDoc = harness.CreateLocalDoc("Alice.docx", "alice-v1");
        string bobDoc = harness.CreateLocalDoc("Bob.docx", "bob-v1");
        await harness.Engine.EnableSyncAsync(aliceDoc, "alice@gmail.com");
        await harness.Engine.EnableSyncAsync(bobDoc, "bob@acme.com");

        // Initialize change page tokens for both accounts
        await harness.Engine.PullChangesAsync();

        string bobDriveId = harness.DocumentIndex.GetByLocalPath(bobDoc)!.DriveFileId!;
        harness.DriveClient.SimulateRemoteEdit("bob@acme.com", bobDriveId, Encoding.UTF8.GetBytes("bob-v2-remote"));
        harness.DriveClient.SetAccountTokenRevoked("alice@gmail.com", revoked: true);

        List<string> reauthAccounts = [];
        List<string> updatedPaths = [];
        harness.Engine.AccountReauthRequired += (_, e) => reauthAccounts.Add(e.AccountEmail);
        harness.Engine.DocumentUpdatedFromRemote += (_, e) => updatedPaths.Add(e.LocalPath);

        await harness.Engine.PullChangesAsync();

        Assert.Single(reauthAccounts, "alice@gmail.com");
        Assert.True(harness.AccountStore.GetAccount("alice@gmail.com")!.NeedsReauth);
        Assert.Single(updatedPaths, bobDoc);
        Assert.Equal("bob-v2-remote", File.ReadAllText(bobDoc));
    }

    [Fact]
    public async Task SyncEngine_OpenFromDriveCollisionAndUnsyncedGoogleDocsCopy_WorkCleanly()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync("alice@gmail.com");

        string targetDir = Path.Combine(harness.DocsDirectory, "drive_open");
        harness.DriveClient.SeedFile("alice@gmail.com", "drv-1", "Brief.docx", "doc-1"u8.ToArray());
        harness.DriveClient.SeedFile("alice@gmail.com", "drv-2", "Brief.docx", "doc-2"u8.ToArray());

        DocumentRecord first = await harness.Engine.OpenFromDriveAsync(
            "alice@gmail.com",
            new PickedDriveFile("drv-1", "Brief.docx", FakeDriveClient.DocxMimeType, false),
            targetDir);

        // Second file with identical Drive name but different DriveFileId must not overwrite first
        DocumentRecord second = await harness.Engine.OpenFromDriveAsync(
            "alice@gmail.com",
            new PickedDriveFile("drv-2", "Brief.docx", FakeDriveClient.DocxMimeType, false),
            targetDir);

        Assert.NotEqual(first.LocalPath, second.LocalPath);
        Assert.EndsWith("Brief (2).docx", second.LocalPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("doc-1", File.ReadAllText(first.LocalPath));
        Assert.Equal("doc-2", File.ReadAllText(second.LocalPath));

        // Re-opening same DriveFileId saves PreSyncPull and updates in-place
        harness.DriveClient.SimulateRemoteEdit("alice@gmail.com", "drv-1", "doc-1-updated"u8.ToArray());
        DocumentRecord reopened = await harness.Engine.OpenFromDriveAsync(
            "alice@gmail.com",
            new PickedDriveFile("drv-1", "Brief.docx", FakeDriveClient.DocxMimeType, false),
            targetDir);
        Assert.Equal(first.LocalPath, reopened.LocalPath);
        Assert.Equal("doc-1-updated", File.ReadAllText(first.LocalPath));
        Assert.Single(harness.VersionHistory.GetVersions(first.LocalPath));

        // AlsoMakeGoogleDocsCopyAsync works on an unsynced local file without adding it to sync
        string unsynced = harness.CreateLocalDoc("LocalOnly.docx", "local-only-bytes");
        string gdocId = await harness.Engine.AlsoMakeGoogleDocsCopyAsync(unsynced, "alice@gmail.com");
        Assert.False(string.IsNullOrWhiteSpace(gdocId));
        Assert.Null(harness.DocumentIndex.GetByLocalPath(unsynced));
        Assert.Equal("local-only-bytes", File.ReadAllText(unsynced));
    }

    [Fact]
    public async Task SyncEngine_MidFlightCancellation_ReleasesPerFileLockAndAllowsRecovery()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync("alice@gmail.com");

        string localPath = harness.CreateLocalDoc("CancelMidFlight.docx", "v1");
        await harness.Engine.EnableSyncAsync(localPath, "alice@gmail.com");
        File.WriteAllText(localPath, "v2-local");

        using var cts = new CancellationTokenSource();
        harness.DriveClient.BeforeUploadHook = (_, _) => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Engine.SyncFileNowAsync(localPath, ct: cts.Token));

        harness.DriveClient.BeforeUploadHook = null;
        SyncAction recovered = await harness.Engine.SyncFileNowAsync(localPath);
        Assert.Equal(SyncAction.Upload, recovered);
        Assert.Equal(FileSyncState.Synced, harness.DocumentIndex.GetByLocalPath(localPath)!.SyncState);
    }

    [Fact]
    public async Task SyncEngine_SimultaneousPullAndSave_PreservesDirtyTabAndRemoteCopy()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync("alice@gmail.com");

        string localPath = harness.CreateLocalDoc("SimultaneousPullSave.docx", "v1");
        await harness.Engine.EnableSyncAsync(localPath, "alice@gmail.com");
        string driveId = harness.DocumentIndex.GetByLocalPath(localPath)!.DriveFileId!;

        await harness.Engine.PullChangesAsync();

        bool isDirty = true;
        harness.DriveClient.SimulateRemoteEdit("alice@gmail.com", driveId, Encoding.UTF8.GetBytes("remote-concurrent"));

        List<SyncConflictEventArgs> conflicts = [];
        harness.Engine.ConflictDetected += (_, e) => conflicts.Add(e);

        Task pullTask = harness.Engine.PullChangesAsync(_ => isDirty);
        Task saveTask = Task.Run(async () =>
        {
            await File.WriteAllTextAsync(localPath, "local-saved-concurrent");
            isDirty = false;
            return await harness.Engine.SyncFileNowAsync(localPath, isOpenTabDirty: false);
        });

        await Task.WhenAll(pullTask, saveTask);

        Assert.NotEmpty(conflicts);
        Assert.True(File.Exists(conflicts[0].ConflictCopyPath));
        Assert.Equal("remote-concurrent", File.ReadAllText(conflicts[0].ConflictCopyPath));
    }

    [Fact]
    public async Task SyncEngine_DebouncedSchedulePush_HitsPreUploadRevisionRaceWithoutOverwritingRemote()
    {
        using var harness = new SyncTestHarness(debounceDelay: TimeSpan.FromMilliseconds(40));
        await harness.SeedAccountAsync("alice@gmail.com");

        string localPath = harness.CreateLocalDoc("DebounceRace.docx", "v1");
        await harness.Engine.EnableSyncAsync(localPath, "alice@gmail.com");
        string driveId = harness.DocumentIndex.GetByLocalPath(localPath)!.DriveFileId!;

        int metaCalls = 0;
        harness.DriveClient.OnGetMetadataHook = (id, _) =>
        {
            if (id == driveId && Interlocked.Increment(ref metaCalls) == 2)
            {
                harness.DriveClient.SimulateRemoteEdit("alice@gmail.com", driveId, Encoding.UTF8.GetBytes("remote-winner"));
            }
        };

        var conflictTcs = new TaskCompletionSource<SyncConflictEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Engine.ConflictDetected += (_, e) => conflictTcs.TrySetResult(e);

        File.WriteAllText(localPath, "local-debounced");
        harness.Engine.SchedulePush(localPath);

        SyncConflictEventArgs conflict = await conflictTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("local-debounced", File.ReadAllText(localPath));
        Assert.Equal("remote-winner", File.ReadAllText(conflict.ConflictCopyPath));
        Assert.Equal("remote-winner", Encoding.UTF8.GetString(harness.DriveClient.GetStoredBytes(driveId)));
    }

    [Fact]
    public async Task GoogleAuthService_TimeoutAndMalformedQuery_CleanUpListenerAndReturnStructuredResult()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "auth_timeout"));
        paths.EnsureDirectoriesExist();
        var store = new DpapiAccountTokenStore(paths, new TestTokenProtector());
        var cfg = new StaticOAuthConfigProvider(new OAuthClientConfig("client-123", "secret-456"));

        Uri? launched = null;
        var timeoutAuth = new GoogleAuthService(cfg, store, url => launched = new Uri(url), timeout: TimeSpan.FromMilliseconds(100));
        AuthResult timeoutResult = await timeoutAuth.SignInInteractiveAsync();

        Assert.Equal(AuthStatus.Cancelled, timeoutResult.Status);
        Assert.NotNull(launched);

        string redirectParam = launched!.Query.TrimStart('?').Split('&')
            .First(p => p.StartsWith("redirect_uri=", StringComparison.OrdinalIgnoreCase));
        int port = new Uri(Uri.UnescapeDataString(redirectParam["redirect_uri=".Length..])).Port;
        await Task.Delay(50);
        using (var tcp = new TcpListener(IPAddress.Loopback, port))
        {
            tcp.Start();
            tcp.Stop();
        }

        Task? httpTask = null;
        var badQueryAuth = new GoogleAuthService(cfg, store, url =>
        {
            var u = new Uri(url);
            string redirParam = u.Query.TrimStart('?').Split('&')
                .First(p => p.StartsWith("redirect_uri=", StringComparison.OrdinalIgnoreCase));
            string redirectUri = Uri.UnescapeDataString(redirParam["redirect_uri=".Length..]);
            httpTask = Task.Run(async () =>
            {
                using var http = new HttpClient();
                using HttpResponseMessage resp = await http.GetAsync(redirectUri + "?code=%ZZ&state=wrong");
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });
        }, timeout: TimeSpan.FromSeconds(5));

        AuthResult badQueryResult = await badQueryAuth.SignInInteractiveAsync();
        if (httpTask is not null)
        {
            await httpTask;
        }

        Assert.Equal(AuthStatus.Failed, badQueryResult.Status);
    }

    [Fact]
    public async Task DrivePickerService_Timeout_CancelsAndReleasesLoopbackPort()
    {
        var auth = new StubAuthService("fake-token");
        var cfg = new StaticOAuthConfigProvider(new OAuthClientConfig("123456-test.apps.googleusercontent.com", "secret"));

        Uri? launched = null;
        var picker = new DrivePickerService(auth, cfg, url => launched = new Uri(url), timeout: TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => picker.PickFilesAsync("alice@gmail.com"));
        Assert.NotNull(launched);

        await Task.Delay(50);
        using var tcp = new TcpListener(IPAddress.Loopback, launched!.Port);
        tcp.Start();
        tcp.Stop();
    }

    [Fact]
    public void DpapiTokenProtector_And_AccountStore_HandleEmptyAndCorruptedInputsSafely()
    {
        if (OperatingSystem.IsWindows())
        {
            var dpapi = new DpapiTokenProtector();
            byte[] encryptedEmpty = dpapi.Protect([]);
            Assert.Empty(dpapi.Unprotect(encryptedEmpty));
            Assert.Throws<CryptographicException>(() => dpapi.Unprotect([1, 2, 3, 4]));
        }

        var paths = new AppPaths(Path.Combine(_tempRoot, "empty_accounts_json"));
        paths.EnsureDirectoriesExist();
        File.WriteAllText(Path.Combine(paths.RootDirectory, "accounts.json"), "   ");
        var store = new DpapiAccountTokenStore(paths, new TestTokenProtector());
        Assert.Empty(store.GetAccounts());
    }

    [Fact]
    public void GdocFileParser_AppPaths_And_SyncRules_HandleBoundaryAndFuzzInputs()
    {
        Assert.True(GdocFileParser.TryParse("\uFEFF{\"docId\":\"abc-123\",\"email\":\"u@x.com\"}", out GdocMetadata? camel, out _));
        Assert.Equal("abc-123", camel!.DocId);

        Assert.True(GdocFileParser.TryParse("{\"resource_id\":\"document:res-456\"}", out GdocMetadata? res, out _));
        Assert.Equal("res-456", res!.DocId);

        Assert.True(GdocFileParser.TryParse("{\"url\":\"https://docs.google.com/document/d/url-789/edit\"}", out GdocMetadata? byPath, out _));
        Assert.Equal("url-789", byPath!.DocId);

        Assert.True(GdocFileParser.TryParse("{\"doc_id\":\"   \",\"url\":\"https://drive.google.com/open?id=q-999\"}", out GdocMetadata? byQuery, out _));
        Assert.Equal("q-999", byQuery!.DocId);

        string[] invalidInputs =
        [
            "",
            "   ",
            "\uFEFF",
            "[]",
            "\"str\"",
            "123",
            "null",
            "{\"doc_id\":123}",
            "{\"doc_id\":\"   \"}",
            "{\"resource_id\":\"document:\"}",
            "{\"url\":\"https://docs.google.com/document/d/\"}",
            "{\"url\":\"not-a-uri\"}"
        ];
        foreach (string bad in invalidInputs)
        {
            Assert.False(GdocFileParser.TryParse(bad, out GdocMetadata? parsed, out string? err));
            Assert.Null(parsed);
            Assert.False(string.IsNullOrWhiteSpace(err));
        }

        Assert.Equal(" (Google copy 2024-02-29)", SyncRules.BuildConflictFileName(string.Empty, new DateOnly(2024, 2, 29)));
        Assert.Equal("Notes (Google copy 0001-01-01)", SyncRules.BuildConflictFileName("Notes", DateOnly.MinValue));
        Assert.Equal("my.v2 (Google copy 9999-12-31).docx", SyncRules.BuildConflictFileName("my.v2.docx", DateOnly.MaxValue));

        Assert.Equal(TimeSpan.FromSeconds(5), SqliteSyncQueueStore.GetBackoffDelay(-5));
        Assert.Equal(TimeSpan.FromSeconds(300), SqliteSyncQueueStore.GetBackoffDelay(int.MaxValue));

        var relPaths = new AppPaths(Path.Combine(_tempRoot, "app_paths_rel") + Path.DirectorySeparatorChar);
        relPaths.EnsureDirectoriesExist();
        relPaths.EnsureDirectoriesExist();
        Assert.True(Directory.Exists(relPaths.LogsDirectory));
        Assert.True(Directory.Exists(relPaths.VersionsDirectory));
        Assert.True(Directory.Exists(relPaths.RecoveryDirectory));
    }

    [Fact]
    public async Task DrivePickerService_MalformedJsonPost_ReturnsBadRequestAndCleansUpListener()
    {
        var auth = new StubAuthService("fake-token");
        var cfg = new StaticOAuthConfigProvider(new OAuthClientConfig("123456-test.apps.googleusercontent.com", "secret"));

        Uri? launched = null;
        HttpStatusCode? callbackStatus = null;
        string? callbackBody = null;
        Task? httpTask = null;

        var picker = new DrivePickerService(auth, cfg, url =>
        {
            launched = new Uri(url);
            string authority = launched.GetLeftPart(UriPartial.Authority);
            httpTask = Task.Run(async () =>
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var content = new StringContent("{bad-json", Encoding.UTF8, "application/json");
                using HttpResponseMessage resp = await http.PostAsync($"{authority}/picker-callback", content);
                callbackStatus = resp.StatusCode;
                callbackBody = await resp.Content.ReadAsStringAsync();
            });
        }, timeout: TimeSpan.FromSeconds(5));

        IReadOnlyList<PickedDriveFile> picked = await picker.PickFilesAsync("alice@gmail.com");
        if (httpTask is not null)
        {
            await httpTask;
        }

        Assert.Empty(picked);
        Assert.Equal(HttpStatusCode.BadRequest, callbackStatus);
        Assert.Contains("Invalid JSON", callbackBody, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(launched);

        await Task.Delay(50);
        using var tcp = new TcpListener(IPAddress.Loopback, launched!.Port);
        tcp.Start();
        tcp.Stop();
    }

    [Fact]
    public async Task SyncEngine_SchedulePushInterleavedWithDispose_NeverUploadsAfterDispose()
    {
        for (int trial = 0; trial < 10; trial++)
        {
            var paths = new AppPaths(Path.Combine(_tempRoot, $"sched_dispose_{trial}"));
            paths.EnsureDirectoriesExist();
            var innerIndex = new SqliteDocumentIndex(paths);
            innerIndex.Initialize();
            var hookedIndex = new HookedDocumentIndex(innerIndex);
            var versionHistory = new VersionHistoryStore(paths);
            var queueStore = new SqliteSyncQueueStore(paths);
            queueStore.Initialize();
            var accountStore = new DpapiAccountTokenStore(paths, new TestTokenProtector());
            await accountStore.AddOrUpdateAccountAsync("alice@gmail.com", "Alice", isWorkspace: false, "refresh-tok");
            var network = new FakeNetworkStatusProvider(initiallyOnline: true);
            var driveClient = new FakeDriveClient();

            string localPath = Path.Combine(paths.RootDirectory, "Interleaved.docx");
            await File.WriteAllTextAsync(localPath, "v0");

            using var engine = new SyncEngine(
                hookedIndex,
                versionHistory,
                driveClient,
                accountStore,
                queueStore,
                network,
                debounceDelay: TimeSpan.FromMilliseconds(5));

            await engine.EnableSyncAsync(localPath, "alice@gmail.com");
            await File.WriteAllTextAsync(localPath, "v1-pending");

            int postUploadCalls = 0;
            driveClient.BeforeUploadHook = (_, _) => Interlocked.Increment(ref postUploadCalls);

            using var enteredGet = new ManualResetEventSlim(false);
            using var releaseGet = new ManualResetEventSlim(false);
            hookedIndex.OnGetByLocalPath = () =>
            {
                enteredGet.Set();
                releaseGet.Wait(200);
            };

            Task schedTask = Task.Run(() => engine.SchedulePush(localPath));
            Assert.True(enteredGet.Wait(TimeSpan.FromSeconds(5)));

            engine.Dispose();
            releaseGet.Set();
            await schedTask;

            // Rapid-fire SchedulePush after Dispose must also be ignored safely without throwing.
            for (int i = 0; i < 25; i++)
            {
                engine.SchedulePush(localPath);
            }

            await Task.Delay(50);
            Assert.Equal(0, Volatile.Read(ref postUploadCalls));
        }
    }

    [Fact]
    public async Task SyncEngine_PullChangesAndSyncFileNow_ReCheckDirtyStateInsidePerFileLock()
    {
        using var harness = new SyncTestHarness();
        await harness.SeedAccountAsync("alice@gmail.com");

        // Part A: PullChangesAsync flips dirty to true mid-flight during GetFileMetadataAsync.
        string pullPath = harness.CreateLocalDoc("DirtyMidPull.docx", "local-v1");
        await harness.Engine.EnableSyncAsync(pullPath, "alice@gmail.com");
        string pullDriveId = harness.DocumentIndex.GetByLocalPath(pullPath)!.DriveFileId!;

        await harness.Engine.PullChangesAsync();
        harness.DriveClient.SimulateRemoteEdit("alice@gmail.com", pullDriveId, Encoding.UTF8.GetBytes("remote-v2"));

        bool pullDirty = false;
        bool updatedFromRemote = false;
        List<SyncConflictEventArgs> pullConflicts = [];
        harness.Engine.DocumentUpdatedFromRemote += (_, e) =>
        {
            if (string.Equals(e.LocalPath, pullPath, StringComparison.OrdinalIgnoreCase))
            {
                updatedFromRemote = true;
            }
        };
        harness.Engine.ConflictDetected += (_, e) =>
        {
            if (string.Equals(e.LocalPath, pullPath, StringComparison.OrdinalIgnoreCase))
            {
                pullConflicts.Add(e);
            }
        };
        harness.DriveClient.OnGetMetadataHook = (id, _) =>
        {
            if (id == pullDriveId)
            {
                pullDirty = true;
            }
        };

        await harness.Engine.PullChangesAsync(_ => pullDirty);

        Assert.False(updatedFromRemote);
        SyncConflictEventArgs pullConflict = Assert.Single(pullConflicts);
        Assert.Equal("local-v1", File.ReadAllText(pullPath));
        Assert.Equal("remote-v2", File.ReadAllText(pullConflict.ConflictCopyPath));
        Assert.Equal(FileSyncState.Conflict, harness.DocumentIndex.GetByLocalPath(pullPath)!.SyncState);

        // Part B: Direct SyncFileNowAsync with isOpenTabDirty=false re-checks SetOpenTabDirtyCheck inside lock.
        string directPath = harness.CreateLocalDoc("DirtyMidDirect.docx", "direct-v1");
        await harness.Engine.EnableSyncAsync(directPath, "alice@gmail.com");
        string directDriveId = harness.DocumentIndex.GetByLocalPath(directPath)!.DriveFileId!;
        harness.DriveClient.SimulateRemoteEdit("alice@gmail.com", directDriveId, Encoding.UTF8.GetBytes("direct-remote-v2"));

        bool directDirty = false;
        harness.Engine.SetOpenTabDirtyCheck(p =>
            string.Equals(p, directPath, StringComparison.OrdinalIgnoreCase) && directDirty);
        harness.DriveClient.OnGetMetadataHook = (id, _) =>
        {
            if (id == directDriveId)
            {
                directDirty = true;
            }
        };

        SyncAction action = await harness.Engine.SyncFileNowAsync(directPath, isOpenTabDirty: false);

        Assert.Equal(SyncAction.ConflictKeepBoth, action);
        Assert.Equal("direct-v1", File.ReadAllText(directPath));
        Assert.Equal(FileSyncState.Conflict, harness.DocumentIndex.GetByLocalPath(directPath)!.SyncState);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private sealed class StubAuthService(string token) : IGoogleAuthService
    {
        public Task<AuthResult> SignInInteractiveAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<string> GetValidAccessTokenAsync(string accountEmail, CancellationToken ct = default) =>
            Task.FromResult(token);

        public Task SignOutAsync(string accountEmail, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class HookedDocumentIndex(IDocumentIndex inner) : IDocumentIndex
    {
        public Action? OnGetByLocalPath { get; set; }

        public void Initialize() => inner.Initialize();
        public void Upsert(DocumentRecord record) => inner.Upsert(record);

        public DocumentRecord? GetByLocalPath(string localPath)
        {
            OnGetByLocalPath?.Invoke();
            return inner.GetByLocalPath(localPath);
        }

        public IReadOnlyList<DocumentRecord> GetRecent(int limit = 25) => inner.GetRecent(limit);
        public IReadOnlyList<DocumentRecord> GetFavorites() => inner.GetFavorites();
        public IReadOnlyList<DocumentRecord> GetSyncEnabled() => inner.GetSyncEnabled();
        public void SetFavorite(string localPath, bool isFavorite) => inner.SetFavorite(localPath, isFavorite);
        public IReadOnlyList<DocumentRecord> Search(string query) => inner.Search(query);
        public void Remove(string localPath) => inner.Remove(localPath);
        public void MarkOpened(string localPath) => inner.MarkOpened(localPath);
    }
}
