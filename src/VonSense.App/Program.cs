using Avalonia;
using Avalonia.Media;
using VonSense.Core.Models;
using VonSense.Storage;

namespace VonSense.App;

public static class Program
{
    internal static IReadOnlyList<string> InitialRepositoryArgs { get; private set; } = [];

    [STAThread]
    public static void Main(string[] args)
    {
#if VONSENSE_BUNDLED_NATIVE
        NativeDependencies.Load();
        if (args is ["--verify-native"])
        {
            NativeDependencies.Verify();
            return;
        }
#endif
        InitialRepositoryArgs = args.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();

        // Avalonia 在创建 Application 之前就会选择渲染后端。
        var storage = new SqliteStorage(new AppPaths());
        AppSettings? settings;
        try
        {
            settings = storage.GetSettingsAsync().GetAwaiter().GetResult();
        }
        catch
        {
            settings = null;
        }
        BuildAvaloniaApp(storage, settings).StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null, null);

    private static AppBuilder BuildAvaloniaApp(SqliteStorage? storage, AppSettings? settings)
    {
#if !VONSENSE_BUNDLED_NATIVE
        // Native AOT 会将只读标签常量折叠，发布配置改用 FontTables.xml。
        Services.FontTableMemoryTrimmer.DisableManagedOutlines();
#endif
        var builder = AppBuilder.Configure(() => new App { StartupStorage = storage, StartupSettings = settings })
            .UsePlatformDetect()
            .WithInterFont()
            .ConfigureFonts(fontManager => fontManager.AddFontCollection(new Services.JetBrainsMonoFontCollection()))
            .With(CreateFontManagerOptions())
            .With(new SkiaOptions { MaxGpuResourceSizeBytes = 48L * 1024 * 1024 })
            .LogToTrace();

        var hardwareAcceleration = (settings ?? AppSettings.Default).WindowsHardwareAcceleration;
        if (Services.Win32GraphicsHelper.TryCreatePlatformOptions(hardwareAcceleration) is { } win32Options)
        {
            builder = builder.With(win32Options);
        }

        return builder;
    }

    private static FontManagerOptions CreateFontManagerOptions()
    {
        // 统一绑定 CJK Unicode 区间到简体中文字体，避免英文系统或 en-US 模式下中文落入日/繁混排字体
        var cjkRange = UnicodeRange.Parse("U+2E80-2FDF, U+3000-303F, U+3400-4DBF, U+4E00-9FFF, U+F900-FAFF, U+FF00-FFEF");
        string[] familyNames = OperatingSystem.IsWindows()
            ? ["Microsoft YaHei UI", "Microsoft YaHei", "SimSun"]
            : OperatingSystem.IsMacOS()
                ? ["PingFang SC", "Hiragino Sans GB", "STHeiti"]
                : ["Noto Sans CJK SC", "Source Han Sans SC", "WenQuanYi Micro Hei"];

        return new FontManagerOptions
        {
            FontFallbacks = familyNames
                .Select(name => new FontFallback
                {
                    FontFamily = new FontFamily(name),
                    UnicodeRange = cjkRange
                })
                .ToArray()
        };
    }
}
