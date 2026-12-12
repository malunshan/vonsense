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

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
