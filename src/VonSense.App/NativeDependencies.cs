#if VONSENSE_NATIVE_AOT
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;
using Microsoft.Data.Sqlite;
using VonSense.App.Services;
using VonSense.Intelligence;

namespace VonSense.App;

internal static class NativeDependencies
{
    // 对发布产物执行无界面检查，覆盖原生库按名称加载和语法解析失败时静默回退的路径。
    public static void Verify()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        using var bitmap = new SkiaSharp.SKBitmap(1, 1);
        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16("A");
        if (bitmap.Width != 1 || buffer.Length != 1)
        {
            throw new InvalidOperationException("Skia or HarfBuzz initialization failed.");
        }

        VerifyFontTables();
        var temp = Directory.CreateTempSubdirectory("vonsense-signals-");
        try
        {
            var storage = new Storage.SqliteStorage(new Storage.AppPaths(temp.FullName));
            if (storage.GetProjectMarksAsync(temp.FullName).GetAwaiter().GetResult().Count != 0)
                throw new InvalidOperationException("SQLite v2");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temp.Delete(true);
        }

        var syntax = new SyntaxHighlightService();
        if (syntax.TokenizeLines("Probe.cs", ["public class Probe {}"])[0].Count == 0)
        {
            throw new InvalidOperationException("TextMate tokenization failed.");
        }

        (string Extension, string Text)[] samples =
        [
            ("c", "int Probe() { return 0; }"),
            ("cpp", "class Probe {};"),
            ("cs", "public class Probe {}"),
            ("py", "def Probe():\n    pass\n"),
            ("js", "function Probe() {}"),
            ("ts", "function Probe() {}"),
            ("tsx", "function Probe() { return <div/>; }")
        ];
        foreach (var (extension, text) in samples)
        {
            var symbols = TreeSitterSymbolExtractor.ExtractSymbols($"Probe.{extension}", text);
            if (!symbols.Any(symbol => symbol.SymbolName == "Probe"))
            {
                throw new InvalidOperationException($"Tree-sitter failed for .{extension}.");
            }
        }
        foreach (var (file, code) in new[] { ("p.cs", "class P { static void Main() {} }"),
                     ("p.py", "if __name__ == '__main__':\n    threading.Lock()"),
                     ("p.cpp", "int main(){return 0;}"), ("p.ts","new Worker('worker.js');") })
            if (!Intelligence.Signals.SyntaxSignalWalker.Analyze(file,code).Items.Any(e => e.Strong))
                throw new InvalidOperationException(file);

        // 提取器允许 TSX 回退到 TypeScript，直接检查 JSX 是否被正确解析。
        using var tsx = new TreeSitter.Language("tsx");
        using var parser = new TreeSitter.Parser(tsx);
        using var tree = parser.Parse("const view = <div>Hello</div>;");
        if (tree?.RootNode is not { HasError: false })
            throw new InvalidOperationException("Tree-sitter TSX failed to parse JSX.");

        // 无窗口检查不会初始化平台窗口或 GPU 后端。
        var platformLibrary = OperatingSystem.IsWindows() ? "av_libglesv2.dll"
            : OperatingSystem.IsMacOS() ? "libAvaloniaNative.dylib" : null;
        if (platformLibrary is not null)
            NativeLibrary.Free(NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, platformLibrary)));
    }

    private static void VerifyFontTables()
    {
        // 只注册资源加载器和 Skia，无需启动窗口系统或连接 X11。
        AppBuilder.Configure<Application>().UseStandardRuntimePlatformSubsystem().RuntimePlatformServicesInitializer!();
        Avalonia.Skia.SkiaPlatform.Initialize();
        using var collection = new VerificationFonts();
        using var stream = AssetLoader.Open(new Uri("avares://VonSense/Assets/Fonts/JetBrainsMono-Regular.ttf"));
        if (!collection.TryAddGlyphTypeface(stream, out var bundled))
            throw new InvalidOperationException("Cannot load bundled JetBrains Mono.");
        CheckMetrics(bundled);

        if (!OperatingSystem.IsWindows()) return;
        var fonts = FontManager.Current;
        var start = GC.GetAllocatedBytesForCurrentThread();
        // 部分 Windows CI 镜像未安装简体中文字体。
        if (!fonts.TryGetGlyphTypeface(new Typeface("Microsoft YaHei UI"), out var regular))
            regular = new Typeface("Segoe UI").GlyphTypeface;
        if (!fonts.TryGetGlyphTypeface(new Typeface(regular.FamilyName, weight: FontWeight.Bold), out var bold) ||
            bold.Weight != FontWeight.Bold)
            throw new InvalidOperationException($"Cannot load {regular.FamilyName} Bold.");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"Font allocation (regular + bold): {allocated} bytes");
        if (allocated >= 5 * 1024 * 1024)
            throw new InvalidOperationException("Unexpected allocation loading system fonts.");
        CheckMetrics(regular);
        CheckMetrics(bold);

        static void CheckMetrics(GlyphTypeface face)
        {
            var glyph = face.CharacterToGlyphMap['A'];
            if (!face.TryGetGlyphMetrics(glyph, out var metrics) || glyph == 0 ||
                metrics.Width != 0 || metrics.AdvanceWidth == 0)
                throw new InvalidOperationException($"Managed outline fallback failed for {face.FamilyName} {face.Weight}.");
            Console.WriteLine($"{face.FamilyName} {face.Weight}: ink {metrics.Width}, advance {metrics.AdvanceWidth}");
        }
    }

    private sealed class VerificationFonts : FontCollectionBase
    {
        public override Uri Key { get; } = new("fonts:Verify");
    }
}
#endif
