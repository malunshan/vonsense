#if VONSENSE_BUNDLED_NATIVE
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
    private const string Prefix = "VonSense.Native.";
    private static readonly Dictionary<string, string> Pending = new(StringComparer.Ordinal);

    public static void Load()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create);
        if (!Path.IsPathFullyQualified(localData))
        {
            throw new DirectoryNotFoundException("LocalApplicationData is unavailable.");
        }

        var cache = Path.Combine(localData, "VonSense", "native");
        var resources = typeof(NativeDependencies).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(Prefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (resources.Length == 0)
        {
            throw new InvalidDataException("The native library bundle is missing.");
        }

        if (!OperatingSystem.IsWindows())
        {
            // TreeSitter.DotNet 自行从 AppContext.BaseDirectory 加载各语言的语法库。
            var bundleId = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', resources)));
            var directory = Path.Combine(cache, Convert.ToHexString(bundleId));
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", directory + Path.DirectorySeparatorChar);
            cache = directory;
        }

        var startup = new List<string>();
        foreach (var resource in resources)
        {
            var name = Path.GetFileNameWithoutExtension(resource[(Prefix.Length + SHA256.HashSizeInBytes * 2 + 1)..]);
            if (name.StartsWith("lib", StringComparison.Ordinal)) name = name[3..];
            if (name is "tree-sitter" || name.StartsWith("tree-sitter-", StringComparison.Ordinal))
                Pending.Add(name, resource);
            else
                startup.Add(resource);
        }

        LoadLibraries(cache, startup);
        TreeSitterSymbolExtractor.PrepareNativeLanguage = language =>
        {
            var grammar = language switch
            {
                SupportedSyntaxLanguage.C => "c",
                SupportedSyntaxLanguage.Cpp => "cpp",
                SupportedSyntaxLanguage.CSharp => "c-sharp",
                SupportedSyntaxLanguage.Python => "python",
                SupportedSyntaxLanguage.TypeScript => "typescript",
                SupportedSyntaxLanguage.Tsx => "tsx",
                SupportedSyntaxLanguage.JavaScript => "javascript",
                _ => throw new ArgumentOutOfRangeException(nameof(language))
            };
            // 多个索引线程可能同时首次解析不同语言。运行库的导入解析器只能注册一次。
            lock (Pending)
            {
                LoadOnce("tree-sitter");
                LoadOnce("tree-sitter-" + grammar);
            }
        };

        void LoadOnce(string name)
        {
            if (!Pending.TryGetValue(name, out var resource)) return;
            LoadLibraries(cache, [resource]);
            Pending.Remove(name);
        }
    }

    private static void LoadLibraries(string cache, IReadOnlyList<string> resources)
    {
        if (!OperatingSystem.IsWindows())
        {
            LoadFromCache(cache, resources);
            return;
        }

        // 避免同时启动的进程在 Windows 加载 DLL 时互相覆盖缓存。
        using var mutex = new Mutex(false, @"Local\VonSense.NativeDependencies");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("Timed out waiting for the VonSense native library cache.");
            }
        }
        catch (AbandonedMutexException)
        {
            // 已接管异常退出进程的锁，继续校验缓存。
        }

        try
        {
            LoadFromCache(cache, resources);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static void LoadFromCache(string cache, IReadOnlyList<string> resources)
    {
        var assembly = typeof(NativeDependencies).Assembly;
        foreach (var resource in resources)
        {
            var hash = resource.Substring(Prefix.Length, SHA256.HashSizeInBytes * 2);
            var name = resource[(Prefix.Length + hash.Length + 1)..];
            var directory = OperatingSystem.IsWindows() ? Path.Combine(cache, hash) : cache;
            var path = Path.Combine(directory, name);
            if (TryLoad(path, hash))
            {
                continue;
            }

            Directory.CreateDirectory(directory);
            using var source = assembly.GetManifestResourceStream(resource)!;
            Extract(source, path);
            if (!TryLoad(path, hash))
            {
                throw new InvalidDataException($"Native library verification failed: {name}");
            }
        }
    }

    private static bool TryLoad(string path, string hash)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        // 校验到加载期间保持只读共享，防止文件被覆盖或替换。
        using var file = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(file)) != hash)
        {
            return false;
        }

        var handle = NativeLibrary.Load(path);
        if (!OperatingSystem.IsWindows())
        {
            RegisterUnixImport(Path.GetFileNameWithoutExtension(path), handle);
        }

        return true;
    }

    private static void RegisterUnixImport(string library, nint handle)
    {
        // 按绝对路径 dlopen 后，短名称不一定能命中同一库。直接将声明 P/Invoke 的
        // 程序集绑定到已校验的句柄，其他导入（如 libc、libdl）仍交给运行时处理。
        var (assembly, importName) = library switch
        {
            "libe_sqlite3" => (typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly, "e_sqlite3"),
            "libtree-sitter" => (typeof(TreeSitter.Language).Assembly, "tree-sitter"),
            "libonigwrap" => (typeof(Onigwrap.OnigScanner).Assembly, library),
            "libSkiaSharp" => (typeof(SkiaSharp.SKBitmap).Assembly, library),
            "libHarfBuzzSharp" => (typeof(HarfBuzzSharp.Buffer).Assembly, library),
            "libAvaloniaNative" => (typeof(Avalonia.AvaloniaNativePlatformOptions).Assembly, library),
            _ => (null, null)
        };
        if (assembly is not null)
        {
            NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name == importName ? handle : 0);
        }
    }

    private static void Extract(Stream source, string path)
    {
        // 写入中断时不留下半个 DLL。
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(output);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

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
        if (Pending.Count != samples.Length + 1)
            throw new InvalidOperationException("Tree-sitter must stay unloaded until the first symbol query.");

        var remaining = samples.Length;
        foreach (var (extension, text) in samples)
        {
            var symbols = TreeSitterSymbolExtractor.ExtractSymbols($"Probe.{extension}", text);
            if (Pending.Count != --remaining || !symbols.Any(symbol => symbol.SymbolName == "Probe"))
            {
                throw new InvalidOperationException($"Tree-sitter failed for .{extension}.");
            }
        }
        foreach (var (file, code) in new[] { ("p.cs", "class P { static void Main() {} }"),
                     ("p.py", "if __name__ == '__main__':\n    threading.Lock()"),
                     ("p.cpp", "int main(){return 0;}"), ("p.ts","new Worker('worker.js');") })
            if (!Intelligence.Signals.SyntaxSignalWalker.Analyze(file,code).Items.Any(e => e.Strong))
                throw new InvalidOperationException(file);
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
