using Microsoft.Data.Sqlite;
using VonSense.Core.Models;
using VonSense.Storage;
using Xunit;

namespace VonSense.Tests;

public sealed class SqliteStorageTests : IDisposable
{
    private readonly string _tempDir;

    public SqliteStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "VonSense_DbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task Storage_ShouldUseWalAndPersistRecentReposAndSettings()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);

        await storage.InitializeAsync();
        await storage.InitializeAsync(); // 验证迁移幂等性

        var mode = await storage.GetJournalModeAsync();
        Assert.Equal("wal", mode, ignoreCase: true);

        await storage.UpsertRecentRepoAsync(_tempDir, "MyRepo");
        var recents = await storage.GetRecentReposAsync();
        Assert.Single(recents);
        Assert.Equal("MyRepo", recents[0].DisplayName);

        var customSettings = new AppSettings(
            AppThemeMode.Dark,
            "JetBrains Mono",
            15.0,
            DiffLayoutMode.Unified,
            "/usr/local/bin/git");
        await storage.SaveSettingsAsync(customSettings);

        var reloadedStorage = new SqliteStorage(paths);
        var loaded = await reloadedStorage.GetSettingsAsync();
        Assert.Equal(AppThemeMode.Dark, loaded.Theme);
        Assert.Equal("JetBrains Mono", loaded.CodeFontFamily);
        Assert.Equal(15.0, loaded.CodeFontSize);
        Assert.Equal(DiffLayoutMode.Unified, loaded.DefaultDiffLayout);
        Assert.Equal("/usr/local/bin/git", loaded.CustomGitPath);
    }

    [Fact]
    public async Task Storage_ShouldDefaultWindowBoundsToNullAndPersistRoundTrip()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);

        var initial = await storage.GetWindowBoundsAsync();
        Assert.Null(initial);

        var saved = new WindowBoundsState(140, 64, 1220, 700, IsMaximized: true);
        await storage.SaveWindowBoundsAsync(saved);

        var reloaded = await new SqliteStorage(paths).GetWindowBoundsAsync();
        Assert.Equal(saved, reloaded);
    }

    [Fact]
    public async Task Storage_InitializesBaselineSchemaVersionOne()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);

        await storage.InitializeAsync();

        await using var conn = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await conn.OpenAsync();

        await using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "SELECT MAX(version) FROM schema_migrations;";
            var version = Convert.ToInt32(await verCmd.ExecuteScalarAsync());
            Assert.Equal(2, version);
        }

        var columns = new List<string>();
        await using (var colCmd = conn.CreateCommand())
        {
            colCmd.CommandText = "PRAGMA table_info(review_comments);";
            await using var reader = await colCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(1));
            }
        }

        Assert.Contains("selection_json", columns);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RepositoryMarksRoundTripAndUpgrade()
    {
        var paths = new AppPaths(_tempDir);
        var db = new SqliteStorage(paths);
        await db.InitializeAsync();
        await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE project_signal_marks; DELETE FROM schema_migrations WHERE version=2;";
            await cmd.ExecuteNonQueryAsync();
        }
        db = new SqliteStorage(paths);
        var s = new SignalSubject(ProjectMapNodeKind.File,"中文/a'b.cs");
        await db.UpdateProjectMarkAsync(_tempDir,s,ProjectMarkAction.Suppress);
        await db.UpdateProjectMarkAsync(_tempDir,s,ProjectMarkAction.SetBusiness);
        var mark = Assert.Single(await db.GetProjectMarksAsync(_tempDir));
        Assert.True(mark.SuppressAuto);
        Assert.Equal(ManualRole.Business,mark.Role);
        Assert.Empty(await db.GetProjectMarksAsync(Path.Combine(_tempDir,"other")));
        await db.UpdateProjectMarkAsync(_tempDir,s,ProjectMarkAction.ClearManual);
        Assert.Null(await db.UpdateProjectMarkAsync(_tempDir,s,ProjectMarkAction.Restore));
    }

    [Fact]
    public async Task ConcurrentDualConnectionInitializationAndV2Upgrade_ShouldSucceed()
    {
        // 1. Brand-new database initialized concurrently by two separate SqliteStorage instances
        var freshDir = Path.Combine(_tempDir, "concurrent-fresh");
        Directory.CreateDirectory(freshDir);
        var freshPaths = new AppPaths(freshDir);
        await Task.WhenAll(
            Task.Run(() => new SqliteStorage(freshPaths).InitializeAsync()),
            Task.Run(() => new SqliteStorage(freshPaths).InitializeAsync()),
            Task.Run(() => new SqliteStorage(freshPaths).InitializeAsync()));

        var freshDb = new SqliteStorage(freshPaths);
        await freshDb.UpdateProjectMarkAsync(freshDir, new(ProjectMapNodeKind.File, "a.cs"), ProjectMarkAction.SetBusiness);
        Assert.Single(await freshDb.GetProjectMarksAsync(freshDir));

        // 2. Existing v1 database upgraded concurrently to v2 by two connections
        var upgradeDir = Path.Combine(_tempDir, "concurrent-v2");
        Directory.CreateDirectory(upgradeDir);
        var upgradePaths = new AppPaths(upgradeDir);
        await new SqliteStorage(upgradePaths).InitializeAsync();
        await using (var conn = new SqliteConnection($"Data Source={upgradePaths.DatabasePath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE project_signal_marks; DELETE FROM schema_migrations WHERE version = 2;";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t1 = Task.Run(async () => { await gate.Task; await new SqliteStorage(upgradePaths).InitializeAsync(); });
        var t2 = Task.Run(async () => { await gate.Task; await new SqliteStorage(upgradePaths).InitializeAsync(); });
        gate.SetResult();
        await Task.WhenAll(t1, t2);

        await using (var verify = new SqliteConnection($"Data Source={upgradePaths.DatabasePath}"))
        {
            await verify.OpenAsync();
            await using var cmd = verify.CreateCommand();
            cmd.CommandText = "SELECT MAX(version) FROM schema_migrations;";
            Assert.Equal(2, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }

        var upgraded = new SqliteStorage(upgradePaths);
        await upgraded.UpdateProjectMarkAsync(upgradeDir, new(ProjectMapNodeKind.Module, "src/App"), ProjectMarkAction.SetKey);
        Assert.Single(await upgraded.GetProjectMarksAsync(upgradeDir));
    }

    [Fact]
    public async Task ProjectDrawerWidthUpgradesLegacySettingsAndRoundTrips()
    {
        var paths = new AppPaths(_tempDir);
        await using (var conn = new SqliteConnection($"Data Source={paths.DatabasePath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO app_settings VALUES ('code_font_size', '17');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var storage = new SqliteStorage(paths);
        Assert.Equal(300, await storage.GetProjectDrawerWidthAsync());
        await storage.SaveProjectDrawerWidthAsync(410.5);
        await storage.SaveProjectDrawerWidthAsync(670.25);
        var reopened = new SqliteStorage(paths);
        Assert.Equal(670.25, await reopened.GetProjectDrawerWidthAsync());
        Assert.Equal(17, (await reopened.GetSettingsAsync()).CodeFontSize);
    }

    [Theory]
    [InlineData("")]
    [InlineData("oops")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-12")]
    [InlineData("999999")]
    [InlineData("1e99")]
    public async Task InvalidProjectDrawerWidthFallsBack(string value)
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);
        await storage.InitializeAsync();
        await using var conn = new SqliteConnection($"Data Source={paths.DatabasePath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO app_settings VALUES ('project_drawer_width', $v)";
        cmd.Parameters.AddWithValue("$v", value);
        await cmd.ExecuteNonQueryAsync();
        Assert.Equal(300, await storage.GetProjectDrawerWidthAsync());
    }
}
