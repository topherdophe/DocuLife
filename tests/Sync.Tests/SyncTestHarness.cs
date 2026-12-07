using System.Text;
using DocuLife.Core;
using DocuLife.Core.Storage;
using DocuLife.Sync.Auth;
using DocuLife.Sync.Engine;
using Microsoft.Data.Sqlite;

namespace DocuLife.Sync.Tests;

internal sealed class FakeNetworkStatusProvider : INetworkStatusProvider
{
    private bool _isOnline;

    public FakeNetworkStatusProvider(bool initiallyOnline = true)
    {
        _isOnline = initiallyOnline;
    }

    public bool IsOnline => _isOnline;

    public event EventHandler<bool>? OnlineChanged;

    public void SetOnline(bool online)
    {
        if (_isOnline == online)
        {
            return;
        }

        _isOnline = online;
        OnlineChanged?.Invoke(this, online);
    }
}

internal sealed class TestTokenProtector : ITokenProtector
{
    private static readonly byte[] Prefix = Encoding.UTF8.GetBytes("TESTENC:");

    public byte[] Protect(byte[] plain)
    {
        byte[] result = new byte[Prefix.Length + plain.Length];
        Buffer.BlockCopy(Prefix, 0, result, 0, Prefix.Length);
        for (int i = 0; i < plain.Length; i++)
        {
            result[Prefix.Length + i] = (byte)(plain[i] ^ 0x5A);
        }

        return result;
    }

    public byte[] Unprotect(byte[] cipher)
    {
        if (cipher.Length < Prefix.Length || !cipher.AsSpan(0, Prefix.Length).SequenceEqual(Prefix))
        {
            throw new InvalidOperationException("Invalid test ciphertext.");
        }

        byte[] plain = new byte[cipher.Length - Prefix.Length];
        for (int i = 0; i < plain.Length; i++)
        {
            plain[i] = (byte)(cipher[Prefix.Length + i] ^ 0x5A);
        }

        return plain;
    }
}

internal sealed class StaticOAuthConfigProvider(OAuthClientConfig? config) : IOAuthConfigProvider
{
    public OAuthClientConfig? GetConfig() => config;
}

internal sealed class SyncTestHarness : IDisposable
{
    public SyncTestHarness(bool initiallyOnline = true, TimeSpan? debounceDelay = null, OAuthClientConfig? oauthConfig = null)
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), $"doculife-sync-tests-{Guid.NewGuid():N}");
        DocsDirectory = Path.Combine(RootDirectory, "docs");
        Directory.CreateDirectory(DocsDirectory);

        Paths = new AppPaths(RootDirectory);
        DocumentIndex = new SqliteDocumentIndex(Paths);
        DocumentIndex.Initialize();

        VersionHistory = new VersionHistoryStore(Paths);
        QueueStore = new SqliteSyncQueueStore(Paths);
        QueueStore.Initialize();

        AccountStore = new DpapiAccountTokenStore(Paths, new TestTokenProtector());
        DriveClient = new FakeDriveClient();
        Network = new FakeNetworkStatusProvider(initiallyOnline);
        OAuthConfig = new StaticOAuthConfigProvider(
            oauthConfig ?? new OAuthClientConfig("test-client-id.apps.googleusercontent.com", "test-secret"));

        Engine = new SyncEngine(
            DocumentIndex,
            VersionHistory,
            DriveClient,
            AccountStore,
            QueueStore,
            Network,
            OAuthConfig,
            debounceDelay ?? TimeSpan.FromMilliseconds(50));
        Engine.InitializeAsync().GetAwaiter().GetResult();
    }

    public string RootDirectory { get; }
    public string DocsDirectory { get; }
    public AppPaths Paths { get; }
    public SqliteDocumentIndex DocumentIndex { get; }
    public VersionHistoryStore VersionHistory { get; }
    public SqliteSyncQueueStore QueueStore { get; }
    public DpapiAccountTokenStore AccountStore { get; }
    public FakeDriveClient DriveClient { get; }
    public FakeNetworkStatusProvider Network { get; }
    public StaticOAuthConfigProvider OAuthConfig { get; }
    public SyncEngine Engine { get; }

    public async Task SeedAccountAsync(string email, bool isWorkspace = false, string refreshToken = "refresh-token-1")
    {
        await AccountStore.AddOrUpdateAccountAsync(
            email,
            displayName: email,
            isWorkspace: isWorkspace,
            refreshToken: refreshToken).ConfigureAwait(false);
    }

    public string CreateLocalDoc(string fileName, string contentText)
    {
        string path = Path.Combine(DocsDirectory, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(contentText));
        return path;
    }

    public void Dispose()
    {
        Engine.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup on Windows.
        }
    }
}
