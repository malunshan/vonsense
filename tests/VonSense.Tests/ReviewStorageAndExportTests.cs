using System.Globalization;
using Microsoft.Data.Sqlite;
using VonSense.Core.Models;
using VonSense.Storage;
using Xunit;

namespace VonSense.Tests;

[Collection("Localization")]
public sealed class ReviewStorageAndExportTests : IDisposable
{
    private readonly string _tempDir;

    public ReviewStorageAndExportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "VonSense_RevTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task Storage_ShouldPersistDiffColorsReviewStatesAndComments()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);

        var customColors = new DiffColorPaletteConfig(
            DiffColorPreset.Custom,
            new DiffThemeColors("#112233", "#224466", "#331122", "#662244"),
            new DiffThemeColors("#DDEEFF", "#AACCEE", "#FFDDEE", "#EEBBCC"));
        var settings = AppSettings.Default with { DiffColors = customColors };
        await storage.SaveSettingsAsync(settings);

        var reloaded = await storage.GetSettingsAsync();
        Assert.Equal(DiffColorPreset.Custom, reloaded.EffectiveDiffColors.Preset);
        Assert.Equal("#112233", reloaded.EffectiveDiffColors.Dark.AddedBg);
        Assert.Equal("#EEBBCC", reloaded.EffectiveDiffColors.Light.DeletedWordBg);

        await storage.SetFileReviewedAsync(_tempDir, "working-tree", "src/Foo.cs", true);
        var states = await storage.GetFileReviewStatesAsync(_tempDir, "working-tree");
        Assert.True(states["src/Foo.cs"]);

        var now = DateTimeOffset.UtcNow;
        var comment = new ReviewComment(
            "c1",
            _tempDir,
            "working-tree",
            "src/Foo.cs",
            10,
            12,
            DiffSide.Right,
            ReviewSeverity.Bug,
            "空指针未判空",
            now,
            now);
        await storage.UpsertReviewCommentAsync(comment);

        var list = await storage.GetReviewCommentsAsync(_tempDir, "working-tree", "src/Foo.cs");
        Assert.Single(list);
        Assert.Equal(ReviewSeverity.Bug, list[0].Severity);
        Assert.Equal("空指针未判空", list[0].Body);

        await storage.UpsertReviewCommentAsync(comment with { Body = "已更新说明" });
        var afterUpdate = await storage.GetReviewCommentsAsync(_tempDir, "working-tree");
        Assert.Single(afterUpdate);
        Assert.Equal("已更新说明", afterUpdate[0].Body);

        await storage.DeleteReviewCommentAsync("c1");
        Assert.Empty(await storage.GetReviewCommentsAsync(_tempDir, "working-tree"));
    }

    [Fact]
    public async Task Storage_RoundTripsAndClearsSelectionOnBothQueries()
    {
        var paths = new AppPaths(_tempDir);
        var now = DateTimeOffset.UtcNow;
        var comment = new ReviewComment("c1", _tempDir, "working-tree", "路径/示例.cs",
            1, 1, DiffSide.Right, ReviewSeverity.Question, "选区批注", now, now);
        var storage = new SqliteStorage(paths);
        var selection = new ReviewTextSelection("旧\n新", [
            new(DiffSide.Left, 5, 2, 5, 3), new(DiffSide.Right, 1, 0, 1, 1)]);
        await storage.UpsertReviewCommentAsync(comment with { Selection = selection });
        var reopened = new SqliteStorage(paths);
        foreach (var path in new[] { null, comment.FilePath })
        {
            var saved = Assert.Single(await reopened.GetReviewCommentsAsync(_tempDir, comment.TargetKey, path));
            Assert.Equal(selection.Text, saved.Selection!.Text);
            Assert.Equal(selection.Spans.ToArray(), saved.Selection.Spans.ToArray());
        }
        await reopened.UpsertReviewCommentAsync(comment);
        Assert.Null(Assert.Single(await storage.GetReviewCommentsAsync(_tempDir, comment.TargetKey)).Selection);
    }

    [Theory]
    [InlineData("en-US", "Original selection", "Current lines")]
    [InlineData("zh-CN", "原始选中文本", "当前行内容")]
    public void BothExports_KeepExactSelectionEvenWhenSourceChanges(string language, string original, string current)
    {
        var selection = new ReviewTextSelection("旧值\n```", [new(DiffSide.Left, 2, 4, 3, 3)]);
        var comment = new ReviewComment("1", _tempDir, "working-tree", "example.cs", 2, 3,
            DiffSide.Left, ReviewSeverity.Bug, "说明", default, default, selection);
        var target = new WorkingTreeTarget(false);
        var culture = CultureInfo.GetCultureInfo(language);
        foreach (var snippet in new[] { null, "different();" })
        {
            var md = ReviewExporter.ExportMarkdown("demo", target, [comment], _ => snippet, culture);
            var prompt = ReviewExporter.ExportAiFixPrompt("demo", "main", target, [comment], _ => snippet, culture);
            foreach (var result in new[] { md, prompt })
            {
                Assert.Contains(original, result);
                Assert.Contains("````csharp", result);
                Assert.Contains(selection.Text, result);
                if (snippet is null)
                    Assert.DoesNotContain(current, result);
                else
                {
                    Assert.Contains(current, result);
                    Assert.Contains(snippet, result);
                }
            }
        }
    }

    [Fact]
    public void ReviewExporter_ShouldFormatMarkdownAndAiFixPrompt()
    {
        var now = DateTimeOffset.UtcNow;
        var comments = new List<ReviewComment>
        {
            new("1", "/repo", "working-tree", "src/Auth.cs", 20, 22, DiffSide.Right, ReviewSeverity.Bug, "Token 未校验过期时间", now, now),
            new("2", "/repo", "working-tree", "src/Auth.cs", 30, 30, DiffSide.Right, ReviewSeverity.Nit, "变量名可更清晰", now, now)
        };

        var target = new WorkingTreeTarget(false);
        string? Resolver(ReviewComment c) => c.Id == "1" ? "if (token == null) return false;" : "var t = GetToken();";

        var zhCulture = CultureInfo.GetCultureInfo("zh-CN");
        var md = ReviewExporter.ExportMarkdown("DemoRepo", target, comments, Resolver, zhCulture);
        Assert.Contains("# 代码审查报告 — DemoRepo", md);
        Assert.Contains("[缺陷] L20-L22", md);
        Assert.Contains("[细节] L30", md);
        Assert.Contains("```csharp", md);
        Assert.Contains("Token 未校验过期时间", md);

        var prompt = ReviewExporter.ExportAiFixPrompt("DemoRepo", "feat/auth", target, comments, Resolver, zhCulture);
        Assert.Contains("DemoRepo", prompt);
        Assert.Contains("`src/Auth.cs:20-22`", prompt);
        Assert.Contains("Token 未校验过期时间", prompt);
        Assert.Contains("## 待处理审查清单", prompt);

        var enCulture = CultureInfo.GetCultureInfo("en-US");
        var mdEn = ReviewExporter.ExportMarkdown("DemoRepo", target, comments, Resolver, enCulture);
        Assert.Contains("# Code Review Report — DemoRepo", mdEn);
        Assert.Contains("[Bug] L20-L22", mdEn);
        Assert.Contains("[Nit] L30", mdEn);

        var promptEn = ReviewExporter.ExportAiFixPrompt("DemoRepo", "feat/auth", target, comments, Resolver, enCulture);
        Assert.Contains("## Review Checklist", promptEn);
        Assert.Contains("`src/Auth.cs:20-22`", promptEn);
    }

    [Fact]
    public async Task Storage_ShouldPersistLspSettingsRoundTrip()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);
        await storage.InitializeAsync();

        var customLsp = new LspSettings(
            Enabled: true,
            Cpp: new LspServerConfig("clangd-19", "--clang-tidy"),
            CSharp: new LspServerConfig("omnisharp", "--languageserver"),
            Python: new LspServerConfig("pylsp", ""),
            TypeScript: new LspServerConfig("vtsls", "--stdio"));

        var saved = AppSettings.Default with { Lsp = customLsp };
        await storage.SaveSettingsAsync(saved);

        var loaded = await storage.GetSettingsAsync();
        Assert.NotNull(loaded.Lsp);
        Assert.True(loaded.EffectiveLsp.Enabled);
        Assert.Equal("clangd-19", loaded.EffectiveLsp.Cpp.Command);
        Assert.Equal("--clang-tidy", loaded.EffectiveLsp.Cpp.Arguments);
        Assert.Equal("omnisharp", loaded.EffectiveLsp.CSharp.Command);
        Assert.Equal("pylsp", loaded.EffectiveLsp.Python.Command);
        Assert.Equal("vtsls", loaded.EffectiveLsp.TypeScript.Command);
    }

    [Fact]
    public async Task PreindexSymbols_IsOptInAndPersistsIndependentlyOfLsp()
    {
        var storage = new SqliteStorage(new AppPaths(_tempDir));
        var settings = await storage.GetSettingsAsync();
        Assert.False(settings.PreindexSymbols);
        await storage.SaveSettingsAsync(settings with { PreindexSymbols = true });
        var updated = await storage.GetSettingsAsync();
        Assert.True(updated.PreindexSymbols);
        Assert.False(updated.EffectiveLsp.Enabled);
    }

    [Fact]
    public async Task WindowsHardwareAcceleration_DefaultsToHardwareAndPersistsAcrossRestarts()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);
        var settings = await storage.GetSettingsAsync();
        Assert.True(settings.WindowsHardwareAcceleration);
        await storage.SaveSettingsAsync(settings with { WindowsHardwareAcceleration = false });
        Assert.False((await new SqliteStorage(paths).GetSettingsAsync()).WindowsHardwareAcceleration);
        await storage.SaveSettingsAsync(settings);
        Assert.True((await new SqliteStorage(paths).GetSettingsAsync()).WindowsHardwareAcceleration);
    }

    [Fact]
    public async Task StashReviews_FollowShaAndLeaveAmbiguousLegacyKeysUntouched()
    {
        var storage = new SqliteStorage(new AppPaths(_tempDir));
        var legacy = new StashTarget("stash@{0}", CommitSha: "");
        var original = legacy with { CommitSha = "aaaa" };
        var moved = original with { StashRef = "stash@{1}" };
        var newer = legacy with { CommitSha = "bbbb" };
        Assert.Equal("stash:stash@{0}", legacy.TargetKey);
        Assert.Equal("stash:aaaa", moved.TargetKey);
        var now = DateTimeOffset.UtcNow;
        foreach (var target in new[] { legacy, original })
        {
            await storage.SetFileReviewedAsync(_tempDir, target.TargetKey, "a.cs", true);
            await storage.UpsertReviewCommentAsync(new ReviewComment(target.TargetKey, _tempDir,
                target.TargetKey, "a.cs", 1, 1, DiffSide.Right, ReviewSeverity.Nit, target.TargetKey, now, now));
        }

        storage = new SqliteStorage(new AppPaths(_tempDir));
        Assert.Empty(await storage.GetFileReviewStatesAsync(_tempDir, newer.TargetKey));
        Assert.Empty(await storage.GetReviewCommentsAsync(_tempDir, newer.TargetKey));
        foreach (var target in new[] { legacy, moved })
        {
            Assert.True((await storage.GetFileReviewStatesAsync(_tempDir, target.TargetKey))["a.cs"]);
            Assert.Equal(target.TargetKey, Assert.Single(await storage.GetReviewCommentsAsync(_tempDir, target.TargetKey)).Body);
        }

        var history = new NavigationHistory();
        foreach (var target in new[] { original, moved, newer })
            history.Push(new NavigationLocation(target, "a.cs", CodeViewMode.Diff));
        Assert.Equal(moved, history.GoBack()?.Target);
        Assert.False(history.CanGoBack);
    }

    [Fact]
    public void NavigationHistory_RefreshesStashesOnBothSidesOfCurrentLocation()
    {
        var original = new StashTarget("stash@{0}", CommitSha: "aaaa");
        var moved = original with { StashRef = "stash@{1}" };
        var other = original with { CommitSha = "bbbb" };
        var history = new NavigationHistory();
        var first = new NavigationLocation(original, "a.cs", CodeViewMode.Diff, 7, DiffSide.Left);
        var last = first with { FilePath = "b.cs" };
        history.Push(first);
        history.Push(first with { Target = other });
        history.Push(last);
        history.GoBack();

        history.RefreshStashTargets(new Dictionary<string, StashTarget> { [moved.TargetKey] = moved });
        Assert.Equal(other, history.Current?.Target);
        Assert.Equal(first with { Target = moved }, history.GoBack());
        Assert.Equal(other, history.GoForward()?.Target);
        Assert.Equal(last with { Target = moved }, history.GoForward());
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
    public async Task PreviewTabs_DefaultOnAndPersistWhenDisabled()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);
        var settings = await storage.GetSettingsAsync();
        Assert.True(settings.UsePreviewTabs);
        await storage.SaveSettingsAsync(settings with { UsePreviewTabs = false });
        Assert.False((await new SqliteStorage(paths).GetSettingsAsync()).UsePreviewTabs);
    }

    [Fact]
    public void LegacyBooleanAndRecordCopiesUseSingleRenderingPreference()
    {
        var settings = new AppSettings(AppThemeMode.System, "font", 13, DiffLayoutMode.Split, "",
            null, null, AppLanguageMode.System, false, false, false);
        Assert.Equal(WindowsRenderingModePreference.Software, settings.WindowsGpuPreference);
        Assert.False(settings.UsePreviewTabs);
        var enabled = settings with { WindowsHardwareAcceleration = true };
        Assert.Equal(WindowsRenderingModePreference.SystemDefault, enabled.WindowsGpuPreference);
        var high = enabled with { WindowsGpuPreference = WindowsRenderingModePreference.HighPerformanceGpu };
        Assert.NotEqual(enabled, high);
        Assert.Equal(high, high with { WindowsHardwareAcceleration = true });
        var disabled = high with { WindowsHardwareAcceleration = false };
        Assert.Equal(settings, disabled);
        Assert.Equal(settings.GetHashCode(), disabled.GetHashCode());
    }

    [Theory]
    [InlineData(null, null, WindowsRenderingModePreference.SystemDefault)]
    [InlineData(null, "False", WindowsRenderingModePreference.Software)]
    [InlineData(null, "True", WindowsRenderingModePreference.SystemDefault)]
    [InlineData("invalid", "bad", WindowsRenderingModePreference.SystemDefault)]
    [InlineData("1", "false", WindowsRenderingModePreference.Software)]
    [InlineData("", "False", WindowsRenderingModePreference.Software)]
    [InlineData("default", "False", WindowsRenderingModePreference.SystemDefault)]
    [InlineData("software", "True", WindowsRenderingModePreference.Software)]
    [InlineData("power_saving", "False", WindowsRenderingModePreference.PowerSavingGpu)]
    [InlineData("high_performance", "False", WindowsRenderingModePreference.HighPerformanceGpu)]
    public async Task RenderingPreferenceMigratesLegacySettings(string? mode, string? legacy, WindowsRenderingModePreference expected)
    {
        var paths = new AppPaths(_tempDir);
        await new SqliteStorage(paths).GetSettingsAsync();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString());
        db.Open();
        foreach (var (key, value) in new[] { ("windows_gpu_preference", mode), ("windows_hardware_acceleration", legacy) })
        {
            if (value is null) continue;
            using var insert = db.CreateCommand();
            insert.CommandText = "INSERT OR REPLACE INTO app_settings(key,value) VALUES ($key,$value)";
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$value", value);
            insert.ExecuteNonQuery();
        }
        Assert.Equal(expected, (await new SqliteStorage(paths).GetSettingsAsync()).WindowsGpuPreference);
    }

    [Theory]
    [InlineData(WindowsRenderingModePreference.SystemDefault, "default", "True")]
    [InlineData(WindowsRenderingModePreference.HighPerformanceGpu, "high_performance", "True")]
    [InlineData(WindowsRenderingModePreference.PowerSavingGpu, "power_saving", "True")]
    [InlineData(WindowsRenderingModePreference.Software, "software", "False")]
    public async Task RenderingPreferenceWritesBothKeys(WindowsRenderingModePreference mode, string token, string legacy)
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);
        await storage.SaveSettingsAsync(AppSettings.Default with { WindowsGpuPreference = mode });
        var loaded = await new SqliteStorage(paths).GetSettingsAsync();
        Assert.Equal(mode, loaded.WindowsGpuPreference);
        await storage.SaveSettingsAsync(loaded with { Language = AppLanguageMode.ZhCn });
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = paths.DatabasePath }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $key";
        var key = cmd.Parameters.AddWithValue("$key", "windows_gpu_preference");
        Assert.Equal(token, cmd.ExecuteScalar());
        key.Value = "windows_hardware_acceleration";
        Assert.Equal(legacy, cmd.ExecuteScalar());
    }
}
