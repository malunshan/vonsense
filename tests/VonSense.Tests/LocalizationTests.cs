using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using VonSense.Core.Localization;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Git.Parsers;
using VonSense.Intelligence;
using VonSense.Storage;
using Xunit;

namespace VonSense.Tests;

[CollectionDefinition("Localization", DisableParallelization = true)]
public sealed class LocalizationTestCollection;

[Collection("Localization")]
public sealed partial class LocalizationTests : IDisposable
{
    private readonly string _tempDir;

    public LocalizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "VonSense_LocTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [GeneratedRegex(@"\{(\d+)(?:,[^}]+)?(?::[^}]+)?\}")]
    private static partial Regex FormatPlaceholderRegex();

    [Theory]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans-CN", "zh-CN")]
    [InlineData("zh-TW", "zh-CN")]
    [InlineData("zh-HK", "zh-CN")]
    [InlineData("zh-SG", "zh-CN")]
    [InlineData("en-US", "en-US")]
    [InlineData("en-GB", "en-US")]
    [InlineData("ja-JP", "en-US")]
    [InlineData("de-DE", "en-US")]
    [InlineData("fr-FR", "en-US")]
    public void ResolveCulture_ShouldMapChineseToZhCnAndOthersToEnUs(string osCultureName, string expectedCultureName)
    {
        var osCulture = CultureInfo.GetCultureInfo(osCultureName);
        var resolvedSystem = AppLocalization.ResolveCulture(AppLanguageMode.System, osCulture);
        Assert.Equal(expectedCultureName, resolvedSystem.Name);

        Assert.Equal("zh-CN", AppLocalization.ResolveCulture(AppLanguageMode.ZhCn, osCulture).Name);
        Assert.Equal("en-US", AppLocalization.ResolveCulture(AppLanguageMode.EnUs, osCulture).Name);
    }

    [Fact]
    public void ResxResources_ShouldHaveIdenticalKeysNonEmptyValuesAndMatchingPlaceholders()
    {
        var neutralSet = AppLocalization.UnderlyingResourceManager.GetResourceSet(
            CultureInfo.InvariantCulture,
            createIfNotExists: true,
            tryParents: false);
        var zhSet = AppLocalization.UnderlyingResourceManager.GetResourceSet(
            CultureInfo.GetCultureInfo("zh-CN"),
            createIfNotExists: true,
            tryParents: false);

        Assert.NotNull(neutralSet);
        Assert.NotNull(zhSet);

        var neutralMap = neutralSet!
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => Convert.ToString(e.Value) ?? string.Empty, StringComparer.Ordinal);
        var zhMap = zhSet!
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => Convert.ToString(e.Value) ?? string.Empty, StringComparer.Ordinal);

        Assert.NotEmpty(neutralMap);
        Assert.Equal(neutralMap.Keys.OrderBy(k => k, StringComparer.Ordinal), zhMap.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (var (key, enVal) in neutralMap)
        {
            var zhVal = zhMap[key];
            Assert.False(string.IsNullOrWhiteSpace(enVal), $"Strings.resx key '{key}' is blank.");
            Assert.False(string.IsNullOrWhiteSpace(zhVal), $"Strings.zh-CN.resx key '{key}' is blank.");

            var enPlaceholders = FormatPlaceholderRegex()
                .Matches(enVal)
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
            var zhPlaceholders = FormatPlaceholderRegex()
                .Matches(zhVal)
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();

            Assert.True(
                enPlaceholders.SequenceEqual(zhPlaceholders),
                $"Placeholder mismatch for key '{key}': en=[{string.Join(',', enPlaceholders)}], zh=[{string.Join(',', zhPlaceholders)}]");
        }
    }

    [Fact]
    public async Task SqliteStorage_ShouldDefaultToSystemAndPersistLanguageRoundTrip()
    {
        var paths = new AppPaths(_tempDir);
        var storage = new SqliteStorage(paths);

        // 缺省或旧库升级前无 language 键时默认跟随系统
        var initial = await storage.GetSettingsAsync();
        Assert.Equal(AppLanguageMode.System, initial.Language);

        await storage.SaveSettingsAsync(initial with { Language = AppLanguageMode.EnUs });
        var loadedEn = await new SqliteStorage(paths).GetSettingsAsync();
        Assert.Equal(AppLanguageMode.EnUs, loadedEn.Language);

        await storage.SaveSettingsAsync(loadedEn with { Language = AppLanguageMode.ZhCn });
        var loadedZh = await new SqliteStorage(paths).GetSettingsAsync();
        Assert.Equal(AppLanguageMode.ZhCn, loadedZh.Language);

        await storage.SaveSettingsAsync(loadedZh with { Language = AppLanguageMode.System });
        var loadedSys = await new SqliteStorage(paths).GetSettingsAsync();
        Assert.Equal(AppLanguageMode.System, loadedSys.Language);
    }

    [Fact]
    public void DomainAndStorageServices_ShouldRespectActiveLanguageAndRaiseEvent()
    {
        var previousMode = AppLocalization.CurrentMode;
        var eventCount = 0;
        void OnChanged(object? s, EventArgs e) => eventCount++;
        AppLocalization.LanguageChanged += OnChanged;

        try
        {
            var paths = new AppPaths(_tempDir);
            var keybindings = new KeybindingStore(paths);
            var target = new WorkingTreeTarget(StagedOnly: false);
            var commitTarget = new SingleCommitTarget("abcdef1234567");
            var submodule = new SubmoduleDiffSummary("deps/sub", "1111111", "2222222", IsDirty: true, SummaryText: string.Empty, IsInitialized: false);
            var now = DateTimeOffset.UtcNow;
            var comments = new List<ReviewComment>
            {
                new("1", "/repo", "working-tree", "src/Foo.cs", 12, 14, DiffSide.Left, ReviewSeverity.Question, "Check edge case", now, now)
            };
            using var hybrid = new HybridSymbolService(new GitService());
            hybrid.ConfigureLsp(LspSettings.Default with { Enabled = true });
            var nullSymbols = new NullSymbolService();

            const string sha0 = "0000000000000000000000000000000000000000";
            var blamePorcelain =
                $"{sha0} 1 1 1\n" +
                "author Not Committed Yet\n" +
                "author-time 1700001000\n" +
                "author-tz +0800\n" +
                "summary Working tree\n" +
                "filename src/Foo.cs\n" +
                "\tint a = 1;\n";

            // 切换到英文验证
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            Assert.Equal("en-US", AppLocalization.CurrentCulture.Name);
            Assert.Equal("Working Tree (Unstaged)", target.DisplayTitle);
            Assert.Equal("Commit abcdef1", commitTarget.DisplayTitle);
            Assert.Equal("Unbound", keybindings.FormatForDisplay(string.Empty));
            Assert.Contains(keybindings.GetAll(), k => k.CommandId == AppCommandIds.ViewDiff && k.DisplayName == "Switch to 'Diff' view");
            Assert.Equal("Tree-sitter (LSP Standby)", hybrid.ActiveEngineLabel);
            Assert.Equal("Disabled", nullSymbols.ActiveEngineLabel);
            Assert.Contains("Submodule commit changed: 1111111 -> 2222222 (with uncommitted changes)", submodule.GetLocalizedSummaryText());

            var enBlame = GitBlameParser.Parse("/repo", "WORKING", "src/Foo.cs", blamePorcelain);
            Assert.Equal("Working", enBlame.Lines[0].ShortSha);
            Assert.Equal("Uncommitted", enBlame.Lines[0].Author);

            var enMd = ReviewExporter.ExportMarkdown("Demo", target, comments, _ => "return 1;");
            Assert.Contains("# Code Review Report — Demo", enMd);
            Assert.Contains("[Question] L12-L14 (Old)", enMd);

            var enPrompt = ReviewExporter.ExportAiFixPrompt("Demo", "main", target, comments, _ => "return 1;");
            Assert.Contains("## Review Checklist", enPrompt);
            Assert.Contains("Prioritize `[Bug]`", enPrompt);

            // 切换到简体中文验证
            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            Assert.Equal("zh-CN", AppLocalization.CurrentCulture.Name);
            Assert.Equal("工作区（未暂存）", target.DisplayTitle);
            Assert.Equal("提交 abcdef1", commitTarget.DisplayTitle);
            Assert.Equal("未绑定", keybindings.FormatForDisplay(string.Empty));
            Assert.Contains(keybindings.GetAll(), k => k.CommandId == AppCommandIds.ViewDiff && k.DisplayName == "切换到「源码对比」视图");
            Assert.Equal("Tree-sitter (LSP 待命)", hybrid.ActiveEngineLabel);
            Assert.Equal("禁用", nullSymbols.ActiveEngineLabel);
            Assert.Contains("子模块提交变更: 1111111 -> 2222222 (含未提交修改)", submodule.GetLocalizedSummaryText());

            var zhBlame = GitBlameParser.Parse("/repo", "WORKING", "src/Foo.cs", blamePorcelain);
            Assert.Equal("工作区", zhBlame.Lines[0].ShortSha);
            Assert.Equal("未提交", zhBlame.Lines[0].Author);

            var zhMd = ReviewExporter.ExportMarkdown("Demo", target, comments, _ => "return 1;");
            Assert.Contains("# 代码审查报告 — Demo", zhMd);
            Assert.Contains("[疑问] L12-L14（旧版）", zhMd);

            var zhPrompt = ReviewExporter.ExportAiFixPrompt("Demo", "main", target, comments, _ => "return 1;");
            Assert.Contains("## 待处理审查清单", zhPrompt);
            Assert.Contains("优先处理标记为 `[缺陷]`", zhPrompt);

            Assert.Equal("储藏", AppLocalization.GetString("Main_ModeStash"));
            Assert.Equal("搜索", AppLocalization.GetString("Main_SearchBtn"));
            Assert.Equal("注解", AppLocalization.GetString("Main_ViewBlameBtn"));
            Assert.Equal("修正", AppLocalization.GetString("Main_Amend"));
            Assert.Equal("应用", AppLocalization.GetString("Main_StashApplyBtn"));
            Assert.Equal("弹出", AppLocalization.GetString("Main_StashPopBtn"));
            Assert.Equal("丢弃", AppLocalization.GetString("Main_StashDropBtn"));
            Assert.Equal("缺陷", AppLocalization.GetString("Comment_SeverityBug"));

            Assert.True(eventCount >= 1);
        }
        finally
        {
            AppLocalization.LanguageChanged -= OnChanged;
            AppLocalization.SetLanguage(previousMode);
        }
    }

    [Fact]
    public void SetLanguage_ShouldNotMutateProcessCurrentUICultureAndPreserveChineseDiffParsing()
    {
        var previousMode = AppLocalization.CurrentMode;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        var originalDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;

        try
        {
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            Assert.Equal(originalUiCulture, CultureInfo.CurrentUICulture);
            Assert.Equal(originalDefaultUiCulture, CultureInfo.DefaultThreadCurrentUICulture);

            const string rawDiff = """
                diff --git a/Test.cs b/Test.cs
                --- a/Test.cs
                +++ b/Test.cs
                @@ -1,3 +1,3 @@
                 // 保持不变的中文注释
                -var msg = "界面增加多语言切换，默认从系统获取";
                +var msg = "界面支持中英文切换，默认从系统自动获取";
                 // 另一行中文注释
                """;
            var fileItem = new FileChangeItem("Test.cs", null, FileChangeStatus.Modified, false, 1, 1);
            var parsed = GitDiffParser.ParseSingleFile(rawDiff.Replace("\r\n", "\n"), fileItem);

            var hunk = Assert.Single(parsed.Hunks);
            var delLine = hunk.Lines[1];
            var addLine = hunk.Lines[2];
            Assert.Equal(DiffLineKind.Deleted, delLine.Kind);
            Assert.Equal(DiffLineKind.Added, addLine.Kind);

            var delTokens = delLine.WordHighlights
                .Select(w => delLine.Text.Substring(w.Start, w.Length))
                .ToArray();
            var addTokens = addLine.WordHighlights
                .Select(w => addLine.Text.Substring(w.Start, w.Length))
                .ToArray();
            Assert.Equal(["增加多语言"], delTokens);
            Assert.Equal(["支持中英文", "自动"], addTokens);

            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            Assert.Equal(originalUiCulture, CultureInfo.CurrentUICulture);
            Assert.Equal(originalDefaultUiCulture, CultureInfo.DefaultThreadCurrentUICulture);
        }
        finally
        {
            AppLocalization.SetLanguage(previousMode);
        }
    }

    [Fact]
    public void SubscribeWeak_ShouldAllowTargetCollectionAndPruneDeadEntries()
    {
        var previousMode = AppLocalization.CurrentMode;
        var liveTarget = new WeakTestTarget();
        using var liveSub = AppLocalization.SubscribeWeak(liveTarget, "Main_ViewDiffBtn", static (target, key) =>
        {
            target.LastValue = AppLocalization.GetString(key);
            target.Notifications++;
        });

        try
        {
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            var deadRefs = RegisterTransientWeakSubscribers(70);

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.All(deadRefs, wr => Assert.False(wr.IsAlive));

            var notificationsBefore = liveTarget.Notifications;
            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);

            Assert.Equal(notificationsBefore + 1, liveTarget.Notifications);
            Assert.Equal(AppLocalization.GetString("Main_ViewDiffBtn"), liveTarget.LastValue);
            Assert.True(AppLocalization.WeakSubscriptionCount < deadRefs.Count);
        }
        finally
        {
            AppLocalization.SetLanguage(previousMode);
            GC.KeepAlive(liveTarget);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static List<WeakReference> RegisterTransientWeakSubscribers(int count)
    {
        var refs = new List<WeakReference>(count);
        for (var i = 0; i < count; i++)
        {
            var target = new WeakTestTarget();
            _ = AppLocalization.SubscribeWeak(target, "Main_ViewDiffBtn", static (t, key) =>
            {
                t.LastValue = AppLocalization.GetString(key);
                t.Notifications++;
            });
            refs.Add(new WeakReference(target));
        }

        return refs;
    }

    private sealed class WeakTestTarget
    {
        public int Notifications { get; set; }
        public string? LastValue { get; set; }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Mode")]
    [InlineData("Default")]
    [InlineData("HighPerformance")]
    [InlineData("PowerSaving")]
    [InlineData("Software")]
    [InlineData("Hint")]
    [InlineData("BasicHint")]
    [InlineData("Saved")]
    public void RenderingLabelsFollowLanguageChanges(string suffix)
    {
        var original = AppLocalization.CurrentMode;
        var key = "Settings_Rendering" + suffix;
        try
        {
            AppLocalization.SetLanguage(AppLanguageMode.EnUs);
            var english = AppLocalization.GetString(key);
            AppLocalization.SetLanguage(AppLanguageMode.ZhCn);
            var chinese = AppLocalization.GetString(key);
            Assert.NotEqual(key, english);
            Assert.NotEqual(key, chinese);
            Assert.NotEqual(english, chinese);
        }
        finally
        {
            AppLocalization.SetLanguage(original);
        }
    }

    [Theory]
    [InlineData("Map_ShowSignalEvidence")]
    [InlineData("Signal_Hub")]
    [InlineData("Signal_Transaction")]
    [InlineData("Signal_SuppressedAuto")]
    [InlineData("Signal_AllTip")]
    [InlineData("Map_CycleTip")]
    [InlineData("Drawer_CycleMembers")]
    [InlineData("Drawer_CyclePath")]
    [InlineData("Drawer_CycleEdges")]
    [InlineData("Drawer_CycleView")]
    [InlineData("Drawer_CycleReturn")]
    [InlineData("Drawer_CycleMemberTip")]
    [InlineData("Drawer_CycleEdgeTip")]
    [InlineData("Signal_HubTip")]
    [InlineData("Signal_EntryTip")]
    [InlineData("Signal_ComplexityTip")]
    [InlineData("Signal_RiskTip")]
    [InlineData("Signal_SummaryTip")]
    [InlineData("Signal_RiskConcurrency")]
    [InlineData("Signal_RiskResource")]
    [InlineData("Signal_RiskTransaction")]
    [InlineData("Signal_RiskAllTip")]
    [InlineData("Signal_RiskConcurrencyTip")]
    [InlineData("Signal_RiskResourceTip")]
    [InlineData("Signal_RiskTransactionTip")]
    [InlineData("Map_IncludeAllSignalsTip")]
    [InlineData("Signal_FilterTip")]
    [InlineData("Signal_ListTip")]
    [InlineData("Map_ShowWholeChainTip")]
    [InlineData("Signal_BackTip")]
    public void SignalLabelsAreLocalized(string key)
    {
        var english = AppLocalization.GetString(key, CultureInfo.GetCultureInfo("en-US"));
        var chinese = AppLocalization.GetString(key, CultureInfo.GetCultureInfo("zh-CN"));
        Assert.False(string.IsNullOrWhiteSpace(english));
        Assert.False(string.IsNullOrWhiteSpace(chinese));
        Assert.NotEqual(key, english);
        Assert.NotEqual(key, chinese);
        Assert.NotEqual(english, chinese);
    }

    [Theory]
    [InlineData("en-US", "Resource risk (2)")]
    [InlineData("zh-CN", "资源风险 (2)")]
    public void SignalFilterCountFormatsLabelAndCount(string language, string expected)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        var format = AppLocalization.GetString("Signal_FilterCount", culture);
        Assert.Equal(expected, string.Format(culture, format, AppLocalization.GetString("Signal_RiskResource", culture), 2));
    }
}
