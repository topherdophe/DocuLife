using DocuLife.Core;
using DocuLife.Core.Formats;
using DocuLife.Core.Licensing;
using DocuLife.Core.Settings;
using DocuLife.Core.Storage;
using Microsoft.Data.Sqlite;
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

    [Fact]
    public void SettingsStore_ExtendedPhase2And3Fields_RoundTripCleanly()
    {
        var store = new JsonSettingsStore(_paths);
        var firstLaunch = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);

        var defaults = store.Load();
        Assert.True(defaults.ReopenTabsOnStartup);
        Assert.Equal(20, defaults.MaxOpenTabs);
        Assert.Null(defaults.FirstLaunchUtc);
        Assert.False(defaults.IsLicensed);
        Assert.Null(defaults.LicenseReceipt);
        Assert.Empty(defaults.LastOpenTabPaths);
        Assert.Null(defaults.WindowLeft);
        Assert.Null(defaults.WindowTop);
        Assert.Null(defaults.WindowWidth);
        Assert.Null(defaults.WindowHeight);
        Assert.False(defaults.IsWindowMaximized);

        var updated = defaults with
        {
            FirstLaunchUtc = firstLaunch,
            IsLicensed = true,
            LicenseReceipt = "MSIX-RECEIPT-XYZ",
            LastOpenTabPaths = [@"C:\Docs\A.docx", @"C:\Docs\B.docx"],
            WindowLeft = 120.5,
            WindowTop = 80.25,
            WindowWidth = 1440.0,
            WindowHeight = 900.0,
            IsWindowMaximized = true
        };
        store.Save(updated);

        var reloaded = store.Load();
        Assert.Equal(firstLaunch, reloaded.FirstLaunchUtc);
        Assert.True(reloaded.IsLicensed);
        Assert.Equal("MSIX-RECEIPT-XYZ", reloaded.LicenseReceipt);
        Assert.Equal([@"C:\Docs\A.docx", @"C:\Docs\B.docx"], reloaded.LastOpenTabPaths);
        Assert.Equal(120.5, reloaded.WindowLeft);
        Assert.Equal(80.25, reloaded.WindowTop);
        Assert.Equal(1440.0, reloaded.WindowWidth);
        Assert.Equal(900.0, reloaded.WindowHeight);
        Assert.True(reloaded.IsWindowMaximized);
    }

    [Fact]
    public void SettingsStore_NullLastOpenTabPathsInJson_NormalizesToEmptyList()
    {
        File.WriteAllText(_paths.SettingsPath, """{"LastOpenTabPaths": null}""");
        var store = new JsonSettingsStore(_paths);

        var loaded = store.Load();
        Assert.NotNull(loaded.LastOpenTabPaths);
        Assert.Empty(loaded.LastOpenTabPaths);
    }

    [Fact]
    public void SqliteDocumentIndex_SearchRemoveAndMarkOpened_Work()
    {
        var index = new SqliteDocumentIndex(_paths);
        index.Initialize();

        index.Upsert(new DocumentRecord
        {
            LocalPath = @"C:\Docs\Q4_Budget_2026.docx",
            AccountEmail = "finance@example.com",
            DriveFolderId = "fld-1",
            DriveFolderName = "FinanceReports",
            SyncEnabled = true,
            SyncState = FileSyncState.Synced,
            IsFavorite = true,
            LastOpenedUtc = DateTimeOffset.UtcNow.AddHours(-2)
        });
        index.Upsert(new DocumentRecord
        {
            LocalPath = @"C:\Docs\100%Literal_Note.docx",
            AccountEmail = "personal@example.com",
            DriveFolderName = "Personal",
            SyncState = FileSyncState.LocalOnly,
            LastOpenedUtc = DateTimeOffset.UtcNow.AddHours(-3)
        });

        // Search by path, folder name, and email
        Assert.Single(index.Search("Budget"));
        Assert.Single(index.Search("FinanceReports"));
        Assert.Single(index.Search("personal@example.com"));

        // Literal % and _ in query must not act as wildcards matching other rows
        var percentMatches = index.Search("100%Literal_Note");
        Assert.Single(percentMatches);
        Assert.Equal(@"C:\Docs\100%Literal_Note.docx", percentMatches[0].LocalPath);

        // Blank search falls back to GetRecent()
        Assert.Equal(2, index.Search("   ").Count);

        // MarkOpened creates new LocalOnly entry if absent
        index.MarkOpened(@"C:\Docs\BrandNew.docx");
        var created = index.GetByLocalPath(@"C:\Docs\BrandNew.docx");
        Assert.NotNull(created);
        Assert.Equal(FileSyncState.LocalOnly, created!.SyncState);

        // MarkOpened updates timestamps without clobbering existing fields
        var beforeMark = index.GetByLocalPath(@"C:\Docs\Q4_Budget_2026.docx")!;
        Thread.Sleep(15);
        index.MarkOpened(@"C:\Docs\Q4_Budget_2026.docx");
        var afterMark = index.GetByLocalPath(@"C:\Docs\Q4_Budget_2026.docx")!;
        Assert.True(afterMark.LastOpenedUtc > beforeMark.LastOpenedUtc);
        Assert.True(afterMark.IsFavorite);
        Assert.True(afterMark.SyncEnabled);
        Assert.Equal("FinanceReports", afterMark.DriveFolderName);

        // Remove deletes record (case-insensitive)
        index.Remove(@"c:\docs\brandnew.docx");
        Assert.Null(index.GetByLocalPath(@"C:\Docs\BrandNew.docx"));
        Assert.Equal(2, index.GetRecent().Count);
    }

    [Fact]
    public void SqliteDocumentIndex_MigratesPhase1DatabaseMissingNewColumns()
    {
        string connString = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        // Create a Phase-1 schema missing drive_folder_id, drive_folder_name, is_native_google_doc, last_error and exports table
        using (var conn = new SqliteConnection(connString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE documents (
                    local_path TEXT PRIMARY KEY COLLATE NOCASE,
                    drive_file_id TEXT NULL,
                    account_email TEXT NULL,
                    sync_enabled INTEGER NOT NULL DEFAULT 0,
                    last_synced_sha256 TEXT NULL,
                    last_synced_revision_id TEXT NULL,
                    sync_state TEXT NOT NULL DEFAULT 'LocalOnly',
                    is_favorite INTEGER NOT NULL DEFAULT 0,
                    last_opened_utc TEXT NOT NULL,
                    updated_utc TEXT NOT NULL
                );
                INSERT INTO documents (
                    local_path, drive_file_id, account_email, sync_enabled,
                    last_synced_sha256, last_synced_revision_id, sync_state,
                    is_favorite, last_opened_utc, updated_utc
                ) VALUES (
                    'C:\Legacy\Phase1.docx', 'drv-p1', 'legacy@example.com', 1,
                    'sha-p1', 'rev-p1', 'Synced',
                    1, '2026-11-01T12:00:00.0000000+00:00', '2026-11-01T12:00:00.0000000+00:00'
                );
                """;
            cmd.ExecuteNonQuery();
        }

        var index = new SqliteDocumentIndex(_paths);
        index.Initialize();

        // Calling Initialize a second time must remain idempotent
        index.Initialize();

        // Existing Phase-1 record reads cleanly with default values for new columns
        DocumentRecord? legacy = index.GetByLocalPath(@"C:\Legacy\Phase1.docx");
        Assert.NotNull(legacy);
        Assert.Equal("drv-p1", legacy!.DriveFileId);
        Assert.Equal("legacy@example.com", legacy.AccountEmail);
        Assert.True(legacy.SyncEnabled);
        Assert.True(legacy.IsFavorite);
        Assert.Null(legacy.DriveFolderId);
        Assert.Null(legacy.DriveFolderName);
        Assert.False(legacy.IsNativeGoogleDoc);
        Assert.Null(legacy.LastError);

        // New columns can be written and read back
        index.Upsert(new DocumentRecord
        {
            LocalPath = @"C:\Phase3\Migrated.docx",
            DriveFolderId = "folder-99",
            DriveFolderName = "Shared Drive",
            IsNativeGoogleDoc = true,
            LastError = "Transient warning",
            SyncState = FileSyncState.Error
        });

        DocumentRecord? migratedNew = index.GetByLocalPath(@"C:\Phase3\Migrated.docx");
        Assert.NotNull(migratedNew);
        Assert.Equal("folder-99", migratedNew!.DriveFolderId);
        Assert.Equal("Shared Drive", migratedNew.DriveFolderName);
        Assert.True(migratedNew.IsNativeGoogleDoc);
        Assert.Equal("Transient warning", migratedNew.LastError);

        // Verify exports table was created by migration
        using (var conn = new SqliteConnection(connString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='exports';";
            Assert.Equal("exports", cmd.ExecuteScalar());
        }
    }

    [Fact]
    public void DependencyInjection_RegistersPhase2And3CoreServices()
    {
        var sc = new ServiceCollection();
        sc.AddDocuLifeCore(_paths);
        using var provider = sc.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IVersionHistoryStore>());
        Assert.NotNull(provider.GetRequiredService<IRecoveryStore>());
        Assert.NotNull(provider.GetRequiredService<ITrialService>());
        Assert.NotNull(provider.GetRequiredService<IDocumentFormatConverter>());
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
