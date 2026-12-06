using DocuLife.Core;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace DocuLife.Core.Tests;

public sealed class CoreFoundationTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public CoreFoundationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"DocuLife_CoreTests_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
    }

    [Fact]
    public void SettingsStore_DefaultsAndRoundTrip_PersistCleanly()
    {
        var store = new JsonSettingsStore(_paths);
        var defaults = store.Load();
        Assert.Equal(AppThemePreference.System, defaults.Theme);
        Assert.Equal(30, defaults.AutosaveIntervalSeconds);
        Assert.False(defaults.AssociateGdocFiles);

        var updated = defaults with
        {
            Theme = AppThemePreference.Dark,
            AssociateGdocFiles = true,
            DefaultExportDirectory = @"C:\Exports"
        };
        store.Save(updated);

        var reloaded = store.Load();
        Assert.Equal(AppThemePreference.Dark, reloaded.Theme);
        Assert.True(reloaded.AssociateGdocFiles);
        Assert.Equal(@"C:\Exports", reloaded.DefaultExportDirectory);
    }

    [Fact]
    public void SqliteDocumentIndex_UpsertFavoriteAndSyncQueries_Work()
    {
        var index = new SqliteDocumentIndex(_paths);
        index.Initialize();

        var doc1 = new DocumentRecord
        {
            LocalPath = @"C:\Docs\Proposal.docx",
            SyncEnabled = true,
            DriveFileId = "drive-123",
            AccountEmail = "chris@example.com",
            SyncState = FileSyncState.Synced,
            LastSyncedSha256 = "ABC123",
            LastSyncedRevisionId = "rev-1",
            IsFavorite = false
        };

        var doc2 = new DocumentRecord
        {
            LocalPath = @"C:\Docs\Notes.docx",
            SyncEnabled = false,
            SyncState = FileSyncState.LocalOnly,
            IsFavorite = true
        };

        index.Upsert(doc1);
        index.Upsert(doc2);

        var fetched = index.GetByLocalPath(@"C:\Docs\Proposal.docx");
        Assert.NotNull(fetched);
        Assert.Equal("drive-123", fetched!.DriveFileId);
        Assert.Equal(FileSyncState.Synced, fetched.SyncState);

        Assert.Single(index.GetSyncEnabled());
        Assert.Single(index.GetFavorites());

        index.SetFavorite(@"C:\Docs\Proposal.docx", true);
        Assert.Equal(2, index.GetFavorites().Count);
        Assert.Equal(2, index.GetRecent().Count);
    }

    [Fact]
    public void DependencyInjection_RegistersCoreServices()
    {
        var sc = new ServiceCollection();
        sc.AddDocuLifeCore(_paths);
        using var provider = sc.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<AppPaths>());
        Assert.NotNull(provider.GetRequiredService<ISettingsStore>());
        Assert.NotNull(provider.GetRequiredService<IDocumentIndex>());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
