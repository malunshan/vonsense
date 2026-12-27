using VonSense.Core.Models;
using VonSense.Storage;
using Xunit;

namespace VonSense.Tests;

public sealed class KeybindingStoreTests : IDisposable
{
    private readonly string _tempDir;

    public KeybindingStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "VonSense_KbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Keybindings_ShouldPersistDetectConflictsAndResetCleanly()
    {
        var paths = new AppPaths(_tempDir);
        var store = new KeybindingStore(paths);

        Assert.Equal("Primary+3", store.GetGesture(AppCommandIds.ViewBlame));

        // 冲突检测：Primary+1 已被 ViewSource 占用
        var conflict = store.FindConflict(AppCommandIds.ViewBlame, "Primary+1");
        Assert.NotNull(conflict);
        Assert.Equal(AppCommandIds.ViewSource, conflict!.CommandId);

        // 覆盖绑定并持久化
        store.SetBinding(AppCommandIds.ViewBlame, "Primary+Shift+B", clearConflict: false);
        Assert.Equal(AppCommandIds.ViewBlame, store.ResolveCommand("Primary+Shift+B"));

        // 从磁盘重新加载验证持久化
        var reloaded = new KeybindingStore(paths);
        Assert.Equal("Primary+Shift+B", reloaded.GetGesture(AppCommandIds.ViewBlame));

        // 测试冲突覆盖清除原绑定
        reloaded.SetBinding(AppCommandIds.ViewBlame, "Primary+1", clearConflict: true);
        Assert.Equal(string.Empty, reloaded.GetGesture(AppCommandIds.ViewSource));
        Assert.Equal("Primary+1", reloaded.GetGesture(AppCommandIds.ViewBlame));

        // 恢复全部默认
        reloaded.ResetAll();
        Assert.Equal("Primary+1", reloaded.GetGesture(AppCommandIds.ViewSource));
        Assert.Equal("Primary+3", reloaded.GetGesture(AppCommandIds.ViewBlame));
    }

    [Fact]
    public void BatchCloseTabKeybindings_ShouldBeRegisteredConflictFreeAndCustomizable()
    {
        var paths = new AppPaths(_tempDir);
        var store = new KeybindingStore(paths);
        var all = store.GetAll();

        // 验证所有非空默认快捷键全局唯一、无冲突
        var nonEmptyDefaults = all
            .Where(d => !string.IsNullOrWhiteSpace(d.DefaultGesture))
            .Select(d => d.DefaultGesture)
            .ToList();
        Assert.Equal(nonEmptyDefaults.Count, nonEmptyDefaults.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.Equal("Primary+Alt+W", store.GetGesture(AppCommandIds.CloseOtherTabs));
        Assert.Equal("Primary+Alt+Shift+W", store.GetGesture(AppCommandIds.CloseAllTabs));
        Assert.Equal(string.Empty, store.GetGesture(AppCommandIds.CloseTabsToLeft));
        Assert.Equal(string.Empty, store.GetGesture(AppCommandIds.CloseTabsToRight));

        Assert.Equal(AppCommandIds.CloseOtherTabs, store.ResolveCommand("Primary+Alt+W"));
        Assert.Equal(AppCommandIds.CloseAllTabs, store.ResolveCommand("Primary+Alt+Shift+W"));

        // 为默认未绑定的批量关闭命令配置自定义手势，验证持久化与重置回未绑定
        store.SetBinding(AppCommandIds.CloseTabsToLeft, "Primary+Alt+Left", clearConflict: false);
        var reloaded = new KeybindingStore(paths);
        Assert.Equal("Primary+Alt+Left", reloaded.GetGesture(AppCommandIds.CloseTabsToLeft));
        Assert.Equal(AppCommandIds.CloseTabsToLeft, reloaded.ResolveCommand("Primary+Alt+Left"));

        reloaded.ResetBinding(AppCommandIds.CloseTabsToLeft);
        Assert.Equal(string.Empty, reloaded.GetGesture(AppCommandIds.CloseTabsToLeft));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void NavigationDefaults_ResolveAndAllowRebinding()
    {
        var paths = new AppPaths(_tempDir);
        var store = new KeybindingStore(paths);
        Assert.Equal(AppCommandIds.RecentTab, store.ResolveCommand("Ctrl+Tab"));
        Assert.Equal(AppCommandIds.ReverseRecentTab, store.ResolveCommand("Ctrl+Shift+Tab"));
        Assert.Equal(AppCommandIds.PreviousTab, store.ResolveCommand("Primary+PageUp"));
        Assert.Equal(AppCommandIds.NextTab, store.ResolveCommand("Primary+PageDown"));
        Assert.Equal(AppCommandIds.PinTab, store.ResolveCommand("Primary+Shift+Enter"));
        Assert.Equal(AppCommandIds.NextUnreviewed, store.ResolveCommand("Alt+N"));
        store.SetBinding(AppCommandIds.NextUnreviewed, "Alt+F8");
        Assert.Equal(AppCommandIds.NextUnreviewed, new KeybindingStore(paths).ResolveCommand("Alt+F8"));
    }

    [Theory]
    [InlineData("pageup", "PageUp", AppCommandIds.PreviousTab)]
    [InlineData("Prior", "PageUp", AppCommandIds.PreviousTab)]
    [InlineData("pRiOr", "PageUp", AppCommandIds.PreviousTab)]
    [InlineData("pagedown", "PageDown", AppCommandIds.NextTab)]
    [InlineData("Next", "PageDown", AppCommandIds.NextTab)]
    [InlineData("nExT", "PageDown", AppCommandIds.NextTab)]
    public void PageKeyAliases_ResolveWithCanonicalCase(string alias, string canonical, string command)
    {
        var store = new KeybindingStore(new AppPaths(_tempDir));
        Assert.Equal($"Primary+{canonical}", KeybindingStore.NormalizeGesture($"Primary+{alias}"));
        Assert.Equal(command, store.ResolveCommand($"Primary+{alias}"));
    }
}
