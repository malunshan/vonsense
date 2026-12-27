using System.Reflection;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence;
using Xunit;

namespace VonSense.Tests;

public sealed class TreeSitterSymbolTests : IDisposable
{
    private readonly string _repoDir;
    private readonly GitProcessRunner _runner = new();
    private readonly GitService _git = new();

    public TreeSitterSymbolTests()
    {
        _repoDir = Path.Combine(Path.GetTempPath(), "VonSense_SymTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_repoDir);
    }

    [Fact]
    public void Extractor_ShouldParseCppCSharpPythonAndTypeScriptSymbols()
    {
        var cpp = """
            #define MAX_RETRY 3
            struct ConfigItem {
                int port;
            };
            class Engine {
            public:
                void RunLoop() {}
            };
            int ComputeSum(int a, int b) {
                return a + b;
            }
            """;
        var cppSyms = TreeSitterSymbolExtractor.ExtractSymbols("core/engine.cpp", cpp);
        Assert.Contains(cppSyms, s => s.SymbolName == "MAX_RETRY" && s.LineNumber == 1);
        Assert.Contains(cppSyms, s => s.SymbolName == "ConfigItem" && s.LineNumber == 2);
        Assert.Contains(cppSyms, s => s.SymbolName == "Engine" && s.LineNumber == 5);
        Assert.Contains(cppSyms, s => s.SymbolName == "RunLoop" && s.LineNumber == 7);
        Assert.Contains(cppSyms, s => s.SymbolName == "ComputeSum" && s.LineNumber == 9);

        var cs = """
            namespace Demo;
            public interface IWorker { }
            public class TaskRunner : IWorker
            {
                public void ExecuteTask() { }
            }
            """;
        var csSyms = TreeSitterSymbolExtractor.ExtractSymbols("Worker.cs", cs);
        Assert.Contains(csSyms, s => s.SymbolName == "IWorker" && s.LineNumber == 2);
        Assert.Contains(csSyms, s => s.SymbolName == "TaskRunner" && s.LineNumber == 3);
        Assert.Contains(csSyms, s => s.SymbolName == "ExecuteTask" && s.LineNumber == 5);

        var py = """
            class DataLoader:
                def load_batch(self):
                    pass

            def format_output(val):
                return str(val)
            """;
        var pySyms = TreeSitterSymbolExtractor.ExtractSymbols("loader.py", py);
        Assert.Contains(pySyms, s => s.SymbolName == "DataLoader" && s.LineNumber == 1);
        Assert.Contains(pySyms, s => s.SymbolName == "load_batch" && s.LineNumber == 2);
        Assert.Contains(pySyms, s => s.SymbolName == "format_output" && s.LineNumber == 5);

        var ts = """
            export interface UserProfile {
                id: string;
            }
            export const buildProfile = (id: string) => ({ id });
            export function validateUser(u: UserProfile): boolean {
                return u.id.length > 0;
            }
            """;
        var tsSyms = TreeSitterSymbolExtractor.ExtractSymbols("user.ts", ts);
        Assert.Contains(tsSyms, s => s.SymbolName == "UserProfile" && s.LineNumber == 1);
        Assert.Contains(tsSyms, s => s.SymbolName == "buildProfile" && s.LineNumber == 4);
        Assert.Contains(tsSyms, s => s.SymbolName == "validateUser" && s.LineNumber == 5);
    }

    [Fact]
    public async Task SymbolService_ShouldResolveCrossFileDefinitionsOnWorkingTreeAndHistoryCommit()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.name", "Tester"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.email", "t@vonsense.local"])).EnsureSuccess();

        await File.WriteAllTextAsync(Path.Combine(_repoDir, "math.py"), """
            def helper_calc(x):
                return x * 2
            """);
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "main.py"), """
            from math import helper_calc

            def run():
                return helper_calc(10)
            """);

        await _git.StageFileAsync(_repoDir, new FileChangeItem("math.py", null, FileChangeStatus.Untracked, false));
        await _git.StageFileAsync(_repoDir, new FileChangeItem("main.py", null, FileChangeStatus.Untracked, false));
        await _git.CommitAsync(_repoDir, "init commit");

        var log = await _git.GetLogAsync(_repoDir);
        var commitSha = log[0].Sha;

        // 修改工作区 math.py 的行号，同时历史 commit 中仍保留旧行号
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "math.py"), """
            # padded line 1
            # padded line 2
            def helper_calc(x):
                return x * 3
            """);

        var service = new TreeSitterSymbolService(_git);

        var wtDefs = await service.FindDefinitionsAsync(
            _repoDir,
            new WorkingTreeTarget(false),
            "main.py",
            4,
            12,
            "helper_calc");
        Assert.Single(wtDefs);
        Assert.Equal("math.py", wtDefs[0].FilePath);
        Assert.Equal(3, wtDefs[0].LineNumber);

        var histDefs = await service.FindDefinitionsAsync(
            _repoDir,
            new SingleCommitTarget(commitSha),
            "main.py",
            4,
            12,
            "helper_calc");
        Assert.Single(histDefs);
        Assert.Equal("math.py", histDefs[0].FilePath);
        Assert.Equal(1, histDefs[0].LineNumber);
    }

    [Fact]
    public void Extractor_ShouldParseCpp20ModuleCppmFile()
    {
        var cppm = """
            module;
            #include <vector>
            export module my.engine;
            export import :part;
            import std;
            // export class CommentedOut {};
            export namespace demo {
            export class Widget {
            public:
                void Render();
                void Update() {}
                const char* Tag() { return "export class NotReal"; }
            };
            export template<typename T>
            concept Numeric = requires(T a) { a + a; };
            export int Add(int a, int b) { return a + b; }
            export {
                struct ExportedBlockStruct { int x; };
                void BlockFunc();
            }
            }
            module :private;
            int PrivateHelper() { return 42; }
            """;

        var syms = TreeSitterSymbolExtractor.ExtractSymbols("src/engine.cppm", cppm);

        Assert.Contains(syms, s => s.SymbolName == "demo" && s.LineNumber == 7);
        var widget = Assert.Single(syms, s => s.SymbolName == "Widget");
        Assert.Equal(8, widget.LineNumber);
        Assert.StartsWith("export class Widget", widget.SignaturePreview);

        Assert.Contains(syms, s => s.SymbolName == "Render" && s.LineNumber == 10);
        Assert.Contains(syms, s => s.SymbolName == "Update" && s.LineNumber == 11);
        Assert.Contains(syms, s => s.SymbolName == "Tag" && s.LineNumber == 12);
        Assert.Contains(syms, s => s.SymbolName == "Numeric" && s.LineNumber == 15);
        Assert.Contains(syms, s => s.SymbolName == "Add" && s.LineNumber == 16);
        Assert.Contains(syms, s => s.SymbolName == "ExportedBlockStruct" && s.LineNumber == 18);
        Assert.Contains(syms, s => s.SymbolName == "BlockFunc" && s.LineNumber == 19);
        Assert.Contains(syms, s => s.SymbolName == "PrivateHelper" && s.LineNumber == 23);
        Assert.DoesNotContain(syms, s => s.SymbolName is "CommentedOut" or "NotReal");
    }

    [Fact]
    public void Extractor_ShouldPreserveCpp20SymbolsAfterConditionalImportInsideIfdef()
    {
        var ixx = """
            module;
            #include <vector>
            export module mushroom.render;
            #ifdef USE_VULKAN
            export import mushroom.vk;
            #else
            import mushroom.gl;
            #endif
            export namespace mushroom::render {
            export class FrameGraph {
            public:
                void Execute();
            };
            export int BuildPasses(int count) { return count; }
            }
            """;

        var syms = TreeSitterSymbolExtractor.ExtractSymbols("src/render/frame_graph.mxx", ixx);
        Assert.Contains(syms, s => s.SymbolName == "FrameGraph" && s.LineNumber == 10);
        Assert.Contains(syms, s => s.SymbolName == "Execute" && s.LineNumber == 12);
        Assert.Contains(syms, s => s.SymbolName == "BuildPasses" && s.LineNumber == 14);
    }

    [Fact]
    public void Extractor_ShouldHandleBomU8CharLiteralAndPrefixedRawStringsWithIfdefImport()
    {
        var ixx =
            "\uFEFF#ifdef USE_V2\n" +
            "export import mushroom.v2;\n" +
            "#endif\n" +
            "export module mushroom.edges;\n" +
            "constexpr char8_t kOpen = u8'{';\n" +
            "constexpr int kMask = 0b1010'0101;\n" +
            "const char8_t* kRaw = u8R\"tag(\n" +
            "export class FakeInU8Raw {};\n" +
            ")tag\";\n" +
            "const wchar_t* kWide = LR\"(\n" +
            "export class FakeInWideRaw {};\n" +
            ")\";\n" +
            "export class RealAfterEdges {\n" +
            "public:\n" +
            "    void Tick();\n" +
            "};\n";

        var syms = TreeSitterSymbolExtractor.ExtractSymbols("src/edges.ixx", ixx);
        Assert.Contains(syms, s => s.SymbolName == "RealAfterEdges" && s.LineNumber == 13);
        Assert.Contains(syms, s => s.SymbolName == "Tick" && s.LineNumber == 15);
        Assert.DoesNotContain(syms, s => s.SymbolName is "FakeInU8Raw" or "FakeInWideRaw");
    }

    [Fact]
    public void Extractor_ShouldHandleSpacedHashIfLineSplicesAndQuotedBracketsInImportAttr()
    {
        var ixx =
            "# if USE_V2\n" +
            "import mushroom.v2 [[vendor::tag(\"]]\")]];\n" +
            "import \\\n" +
            " mushroom.v3;\n" +
            "# endif\n" +
            "// hidden \\\n" +
            "class FakeCommented {};\n" +
            "#define X /*\n" +
            "class FakeInMacroComment {};\n" +
            "*/\n" +
            "class RealSymbolAfterSplices {\n" +
            "public:\n" +
            "    void Run();\n" +
            "};\n";

        var sanitized = TreeSitterSymbolExtractor.PrepareSourceForParsing(SupportedSyntaxLanguage.Cpp, ixx);
        Assert.DoesNotContain("mushroom.v2", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("mushroom.v3", sanitized, StringComparison.Ordinal);

        var syms = TreeSitterSymbolExtractor.ExtractSymbols("src/spaced.ixx", ixx);
        Assert.Contains(syms, s => s.SymbolName == "RealSymbolAfterSplices" && s.LineNumber == 11);
        Assert.Contains(syms, s => s.SymbolName == "Run" && s.LineNumber == 13);
        Assert.DoesNotContain(syms, s => s.SymbolName is "FakeCommented" or "FakeInMacroComment");
    }

    [Fact]
    public void Extractor_ShouldHandlePreprocessorDigitSeparatorAndRawStringBeforeSymbols()
    {
        var cpp =
            "#define N 1'000 /*\n" +
            "class FakeInDigitComment {};\n" +
            "*/\n" +
            "class RealAfterDigitMacro {};\n" +
            "#define MSG R\"(text\n" +
            "class FakeInRawMacro {};\n" +
            ")\"\n" +
            "class RealAfterRawMacro {};\n" +
            "#ifdef USE_MOD\n" +
            "export import mushroom.core;\n" +
            "#endif\n" +
            "export class RealAfterCondImport {};\n";

        var syms = TreeSitterSymbolExtractor.ExtractSymbols("src/pp_edges.ixx", cpp);
        Assert.Contains(syms, s => s.SymbolName == "RealAfterDigitMacro" && s.LineNumber == 4);
        Assert.Contains(syms, s => s.SymbolName == "RealAfterRawMacro" && s.LineNumber == 8);
        Assert.Contains(syms, s => s.SymbolName == "RealAfterCondImport" && s.LineNumber == 12);
        Assert.DoesNotContain(syms, s => s.SymbolName is "FakeInDigitComment" or "FakeInRawMacro");
    }

    [Fact]
    public async Task SymbolService_ShouldJumpFromCppToCppmModuleDefinition()
    {
        var repoDir = Path.Combine(Path.GetTempPath(), "VonSense_CppmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoDir);
        try
        {
            (await _runner.RunAsync(repoDir, ["init"])).EnsureSuccess();
            (await _runner.RunAsync(repoDir, ["config", "user.name", "Tester"])).EnsureSuccess();
            (await _runner.RunAsync(repoDir, ["config", "user.email", "t@vonsense.local"])).EnsureSuccess();

            await File.WriteAllTextAsync(Path.Combine(repoDir, "math.cppm"), """
                export module math;
                export class Calculator {
                public:
                    int Multiply(int a, int b);
                };
                export int FastAdd(int a, int b) { return a + b; }
                """);
            await File.WriteAllTextAsync(Path.Combine(repoDir, "app.cpp"), """
                import math;
                int main() {
                    Calculator c;
                    return FastAdd(1, 2);
                }
                """);

            await _git.StageFileAsync(repoDir, new FileChangeItem("math.cppm", null, FileChangeStatus.Untracked, false));
            await _git.StageFileAsync(repoDir, new FileChangeItem("app.cpp", null, FileChangeStatus.Untracked, false));
            await _git.CommitAsync(repoDir, "add c++20 module");

            var log = await _git.GetLogAsync(repoDir);
            var service = new TreeSitterSymbolService(_git);

            foreach (ReviewTarget target in new ReviewTarget[] { new WorkingTreeTarget(false), new SingleCommitTarget(log[0].Sha) })
            {
                var calcDefs = await service.FindDefinitionsAsync(repoDir, target, "app.cpp", 3, 5, "Calculator");
                Assert.Single(calcDefs);
                Assert.Equal("math.cppm", calcDefs[0].FilePath);
                Assert.Equal(2, calcDefs[0].LineNumber);

                var mulDefs = await service.FindDefinitionsAsync(repoDir, target, "app.cpp", 3, 5, "Multiply");
                Assert.Single(mulDefs);
                Assert.Equal("math.cppm", mulDefs[0].FilePath);
                Assert.Equal(4, mulDefs[0].LineNumber);

                var addDefs = await service.FindDefinitionsAsync(repoDir, target, "app.cpp", 4, 12, "FastAdd");
                Assert.Single(addDefs);
                Assert.Equal("math.cppm", addDefs[0].FilePath);
                Assert.Equal(6, addDefs[0].LineNumber);
            }
        }
        finally
        {
            if (Directory.Exists(repoDir))
            {
                foreach (var f in Directory.EnumerateFiles(repoDir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                }

                Directory.Delete(repoDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SymbolService_ShouldEvictHistoricalCachesByLruAndClearOnReleaseRepository()
    {
        (await _runner.RunAsync(_repoDir, ["init"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.name", "Tester"])).EnsureSuccess();
        (await _runner.RunAsync(_repoDir, ["config", "user.email", "t@vonsense.local"])).EnsureSuccess();

        for (var i = 1; i <= 5; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(_repoDir, "sample.py"), $"def func_v{i}():\n    return {i}\n");
            await _git.StageFileAsync(_repoDir, new FileChangeItem("sample.py", null, FileChangeStatus.Untracked, false));
            await _git.CommitAsync(_repoDir, $"commit {i}");
        }

        var log = await _git.GetLogAsync(_repoDir);
        Assert.Equal(5, log.Count);

        var service = new TreeSitterSymbolService(_git, maxHistoricalRevisionCaches: 2);
        await service.EnsureIndexedAsync(_repoDir, new WorkingTreeTarget(false));

        foreach (var commit in log)
        {
            await service.EnsureIndexedAsync(_repoDir, new SingleCommitTarget(commit.Sha));
        }

        Assert.Equal(2, service.CachedHistoricalCount);
        Assert.Equal(3, service.CachedIndexCount);
        Assert.Equal(0, service.ActiveBuildLockCount);

        service.ReleaseRepository(_repoDir);

        Assert.Equal(0, service.CachedIndexCount);
        Assert.Equal(0, service.CachedHistoricalCount);
        Assert.Equal(0, service.ActiveBuildLockCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseDuringBuild_DoesNotPublishOldIndexOrBlockReopen(bool historical)
    {
        var git = DispatchProxy.Create<IGitService, DelayedFileList>();
        var pending = (DelayedFileList)git;
        var service = new TreeSitterSymbolService(git);
        ReviewTarget target = historical ? new SingleCommitTarget("abc123") : new WorkingTreeTarget(false);

        var oldBuild = service.EnsureIndexedAsync(_repoDir, target);
        Assert.False(oldBuild.IsCompleted);
        service.ReleaseRepository(_repoDir);

        await service.EnsureIndexedAsync(_repoDir, target).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, service.CachedIndexCount);
        service.ReleaseRepository(_repoDir);
        pending.FirstCall.SetResult([]);
        await oldBuild;

        Assert.Equal(0, service.CachedIndexCount);
        Assert.Equal(0, service.CachedHistoricalCount);
        Assert.Equal(0, service.ActiveBuildLockCount);
    }

    [Fact]
    public async Task WorkingTreeChange_RetriesDefinitionAndWaitingSearchOnFreshIndex()
    {
        var git = DispatchProxy.Create<IGitService, DelayedFileList>();
        var pending = (DelayedFileList)git;
        pending.NextFiles = ["fresh.py"];
        await File.WriteAllTextAsync(Path.Combine(_repoDir, "fresh.py"), "def fresh():\n    pass\n");
        var service = new TreeSitterSymbolService(git);
        var target = new WorkingTreeTarget();
        var definition = service.FindDefinitionsAsync(_repoDir, target, "other.py", 1, 1, "fresh");
        var search = service.SearchSymbolsAsync(_repoDir, target, "fresh");
        service.InvalidateWorkingTree(_repoDir);
        pending.FirstCall.SetResult([]);

        Assert.Equal("fresh.py", Assert.Single(await definition.WaitAsync(TimeSpan.FromSeconds(5))).FilePath);
        Assert.Equal("fresh", Assert.Single(await search.WaitAsync(TimeSpan.FromSeconds(5))).SymbolName);
        Assert.Equal(2, pending.Calls);
        Assert.Equal(0, service.ActiveBuildLockCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkingTreeChange_DoesNotRestartBackgroundBuildOrReleasedQuery(bool background)
    {
        var git = DispatchProxy.Create<IGitService, DelayedFileList>();
        var pending = (DelayedFileList)git;
        var service = new TreeSitterSymbolService(git);
        Task build = background
            ? service.EnsureIndexedAsync(_repoDir, new WorkingTreeTarget())
            : service.SearchSymbolsAsync(_repoDir, new WorkingTreeTarget(), "fresh");
        service.InvalidateWorkingTree(_repoDir);
        if (!background) service.ReleaseRepository(_repoDir);
        pending.FirstCall.SetResult([]);
        await build.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, pending.Calls);
        Assert.Equal(0, service.CachedIndexCount);
        Assert.Equal(0, service.ActiveBuildLockCount);
    }

    [Fact]
    public async Task ReleaseCancelsInFlightBuildAndWaiters()
    {
        var git = DispatchProxy.Create<IGitService, DelayedFileList>();
        var pending = (DelayedFileList)git;
        var service = new TreeSitterSymbolService(git);
        var first = service.EnsureIndexedAsync(_repoDir, new WorkingTreeTarget());
        var second = service.EnsureIndexedAsync(_repoDir, new WorkingTreeTarget());
        service.ReleaseRepository(_repoDir);
        Assert.True(pending.Token.IsCancellationRequested);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        pending.FirstCall.SetResult([]);
        await first;
        Assert.Equal(0, service.CachedIndexCount);
        Assert.Equal(0, service.ActiveBuildLockCount);
    }

    [Fact]
    public async Task CacheBudget_CoversWorkingAndHistoricalIndexesAndSkipsOversizedEntries()
    {
        var git = DispatchProxy.Create<IGitService, DelayedFileList>();
        ((DelayedFileList)git).FirstCall.SetResult([]);
        var service = new TreeSitterSymbolService(git, 4, maxCacheBytes: 1024);
        var working = new WorkingTreeTarget();
        await service.EnsureIndexedAsync(_repoDir, working);
        await service.EnsureIndexedAsync(_repoDir, new SingleCommitTarget("a"));
        await service.EnsureIndexedAsync(_repoDir, working);
        await service.EnsureIndexedAsync(_repoDir, new SingleCommitTarget("b"));
        Assert.Equal(2, service.CachedIndexCount);
        Assert.Equal(1, service.CachedHistoricalCount);
        service.InvalidateWorkingTree(_repoDir);
        Assert.Equal(1, service.CachedIndexCount);

        var tiny = new TreeSitterSymbolService(git, 4, maxCacheBytes: 1);
        await tiny.EnsureIndexedAsync(_repoDir, working);
        Assert.Equal(0, tiny.CachedIndexCount);
    }

    [Fact]
    public async Task CacheKeys_FoldOnlyWindowsPathsAndPreserveRevisionCase()
    {
        var git = DispatchProxy.Create<IGitService, DelayedFileList>();
        ((DelayedFileList)git).FirstCall.SetResult([]);
        var service = new TreeSitterSymbolService(git);
        var upper = _repoDir.ToUpperInvariant();
        await service.EnsureIndexedAsync(_repoDir, new SingleCommitTarget("head"));
        await service.EnsureIndexedAsync(upper, new SingleCommitTarget("head"));
        await service.EnsureIndexedAsync(_repoDir, new SingleCommitTarget("HEAD"));
        var distinctPaths = OperatingSystem.IsWindows() ? 1 : 2;
        Assert.Equal(distinctPaths + 1, service.CachedIndexCount);
        service.InvalidateWorkingTree(_repoDir);
        Assert.Equal(distinctPaths, service.CachedIndexCount);
        service.ReleaseRepository(upper);
        Assert.Equal(distinctPaths - 1, service.CachedIndexCount);
    }

    [Fact]
    public async Task ReleaseAll_CancelsOtherBuildsWhenOneCallbackThrows()
    {
        var git = DispatchProxy.Create<IGitService, DelayedFileList>();
        var pending = (DelayedFileList)git;
        pending.DelayAll = true;
        var service = new TreeSitterSymbolService(git);
        var first = service.EnsureIndexedAsync(_repoDir, new WorkingTreeTarget());
        using var registration = pending.Token.Register(() => throw new InvalidOperationException());
        var second = service.EnsureIndexedAsync(_repoDir, new SingleCommitTarget("rev"));
        var secondToken = pending.Token;

        service.ReleaseAll();
        Assert.True(secondToken.IsCancellationRequested);
        pending.FirstCall.SetResult([]);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, service.ActiveBuildLockCount);
        Assert.Equal(0, service.CachedIndexCount);
    }

    public class DelayedFileList : DispatchProxy
    {
        public TaskCompletionSource<IReadOnlyList<string>> FirstCall { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        public int Calls => _calls;
        public bool DelayAll { get; set; }
        public IReadOnlyList<string> NextFiles { get; set; } = [];
        public CancellationToken Token { get; private set; }

        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            Assert.Equal(nameof(IGitService.ListRepositoryFilesAsync), method?.Name);
            Token = (CancellationToken)args![2]!;
            return Interlocked.Increment(ref _calls) == 1 || DelayAll
                ? FirstCall.Task
                : Task.FromResult(NextFiles);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_repoDir))
        {
            foreach (var f in Directory.EnumerateFiles(_repoDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(_repoDir, recursive: true);
        }
    }
}
