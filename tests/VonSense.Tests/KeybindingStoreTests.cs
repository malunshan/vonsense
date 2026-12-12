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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
