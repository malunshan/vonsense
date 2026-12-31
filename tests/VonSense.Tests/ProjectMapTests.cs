using System.Collections.Concurrent;
using System.Text;
using VonSense.Core.Helpers;
using VonSense.Core.Interfaces;
using VonSense.Core.Models;
using VonSense.Git;
using VonSense.Intelligence.Dependencies;
using VonSense.Intelligence.Dependencies.Extractors;
using Xunit;

namespace VonSense.Tests;

public sealed class ProjectMapTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly GitProcessRunner _runner = new();
    private readonly GitService _git = new();

    public ProjectMapTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "VonSense_ProjectMapTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    private string CreateRepo(string name)
    {
        var dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        RunGit(dir, "init", "-q", "-b", "main");
        RunGit(dir, "config", "user.name", "TestUser");
        RunGit(dir, "config", "user.email", "test@example.invalid");
        RunGit(dir, "config", "commit.gpgsign", "false");
        RunGit(dir, "config", "core.hooksPath", ".git/no-hooks");
        return dir;
    }

    private string RunGit(string repo, params string[] args)
    {
        var res = _runner.RunAsync(repo, args).GetAwaiter().GetResult();
        res.EnsureSuccess($"git {string.Join(' ', args)}");
        return res.StdOut.Trim();
    }

    private static void WriteRepoFile(string repo, string relPath, string content)
    {
        var full = Path.Combine(repo, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }

    [Fact]
    public async Task DotNetProjectDiff_ShouldDetectAddedEdgeAndKeepCodeOnlyChangeUnchanged()
    {
        // 构造等价于 e4b3c74（新增项目依赖边）与 f1d3e53（仅改代码未改项目依赖边）的独立临时仓库
        var repo = CreateRepo("dotnet-diff");
        WriteRepoFile(repo, "src/Core/Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteRepoFile(repo, "src/Core/Model.cs", "namespace Demo.Core;\npublic sealed class Model {}\n");
        WriteRepoFile(repo, "src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Core\Core.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteRepoFile(repo, "src/App/Program.cs", "using Demo.Core;\nnamespace Demo.App;\npublic sealed class App { Model? _m; }\n");
        WriteRepoFile(repo, "src/Extra/Extra.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteRepoFile(repo, "src/Extra/Helper.cs", "namespace Demo.Extra;\npublic sealed class Helper {}\n");

        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "base");
        var baseSha = RunGit(repo, "rev-parse", "HEAD");

        // 提交 1（等价 f1d3e53）：仅修改代码，不改变 .csproj 依赖边
        WriteRepoFile(repo, "src/Core/Model.cs", "namespace Demo.Core;\npublic sealed class Model { public int Id { get; set; } }\n");
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "code-only change");
        var codeOnlySha = RunGit(repo, "rev-parse", "HEAD");

        // 提交 2（等价 e4b3c74）：在 App.csproj 中新增对 Extra.csproj 的 ProjectReference（含 / 与 Condition 与变量）
        WriteRepoFile(repo, "src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Core\Core.csproj" />
                <ProjectReference Include="../Extra/Extra.csproj" Condition="'$(Configuration)' == 'Debug'" />
                <ProjectReference Include="$(DynamicProjPath)" />
              </ItemGroup>
            </Project>
            """);
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "add project dependency");
        var depAddedSha = RunGit(repo, "rev-parse", "HEAD");

        using var pipeline = new DependencyExtractionPipeline(_git);

        // 1. 验证仅改代码提交：Core 模块带变更徽标，但 App -> Core 项目边为 Unchanged
        var codeOnlySnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new SingleCommitTarget(codeOnlySha)));
        Assert.Equal(ProjectMapBuildStatus.Complete, codeOnlySnap.Coverage.Status);
        Assert.True(codeOnlySnap.Coverage.ComparableDiffAvailable);

        var coreNode = Assert.Single(codeOnlySnap.Modules, m => m.DisplayName == "Core");
        var appNode = Assert.Single(codeOnlySnap.Modules, m => m.DisplayName == "App");
        Assert.True(coreNode.HasChanges);
        Assert.True(appNode.IsDirectUpstreamCandidate); // App 依赖 Core，Core 变更时 App 是直接上游复核候选

        var appToCore = Assert.Single(codeOnlySnap.Edges,
            e => e.Layer == DependencyLayer.Verified && e.SourceNodeId == appNode.Id && e.TargetNodeId == coreNode.Id);
        Assert.Equal(DependencyDiffKind.Unchanged, appToCore.DiffKind);

        // 验证 C# using 候选层独立存在且标注定义目录
        var candidateEdge = Assert.Single(codeOnlySnap.Edges,
            e => e.Layer == DependencyLayer.Candidate && e.SourceNodeId == appNode.Id && e.TargetNodeId == coreNode.Id);
        Assert.Contains("src/Core", candidateEdge.Evidences[0].CandidateDirectories!);

        // 验证文件一跳关系回退展示「所在项目的关系」
        var modelRelations = ProjectMapGraphBuilder.GetFileRelations(codeOnlySnap, "src/Core/Model.cs");
        Assert.True(modelRelations.IsProjectLevelFallback);
        Assert.Single(modelRelations.Incoming);

        // 2. 验证新增依赖提交（单提交 + 提交区间）：App -> Extra 标记为 Added，Condition 保留，$(...) 单列未解析
        var depAddedSnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new SingleCommitTarget(depAddedSha)));
        var extraNode = Assert.Single(depAddedSnap.Modules, m => m.DisplayName == "Extra");
        var appToExtra = Assert.Single(depAddedSnap.Edges,
            e => e.Layer == DependencyLayer.Verified && e.SourceNodeId == appNode.Id && e.TargetNodeId == extraNode.Id);
        Assert.Equal(DependencyDiffKind.Added, appToExtra.DiffKind);
        Assert.True(appToExtra.HasConditionalEvidence);
        Assert.Contains(depAddedSnap.UnresolvedReferences,
            u => u.Reason == UnresolvedReason.ConditionalOrVariable && u.RawText.Contains("$(DynamicProjPath)"));

        // 提交区间 baseSha..depAddedSha 同样可比且标出 Added 边
        var rangeSnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new CommitRangeTarget(baseSha, depAddedSha)));
        Assert.True(rangeSnap.Coverage.ComparableDiffAvailable);
        Assert.Contains(rangeSnap.Edges,
            e => e.Layer == DependencyLayer.Verified && e.TargetNodeId == extraNode.Id && e.DiffKind == DependencyDiffKind.Added);

        // 3. 验证分支对比与储藏显式返回 UnsupportedTarget
        var branchSnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new BranchCompareTarget("main", "main")));
        Assert.Equal(ProjectMapBuildStatus.UnsupportedTarget, branchSnap.Coverage.Status);

        var stashSnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new StashTarget("stash@{0}")));
        Assert.Equal(ProjectMapBuildStatus.UnsupportedTarget, stashSnap.Coverage.Status);
    }

    [Fact]
    public async Task WorkingTreeStagedUnstagedForkUnicodeSpacesDeleteAndConflict_ShouldStayConsistent()
    {
        var repo = CreateRepo("wt-fork");
        WriteRepoFile(repo, "src/核心 模块/lib header.h", "int calc(int x);\n");
        WriteRepoFile(repo, "src/应用/main.cpp", "#include \"../核心 模块/lib header.h\"\nint main() { return calc(1); }\n");
        WriteRepoFile(repo, "src/旧模块/old.h", "int old_fn();\n");
        WriteRepoFile(repo, "src/应用/use_old.cpp", "#include \"../旧模块/old.h\"\n");
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init");

        // 暂存一个新头文件并修改 main.cpp（仅暂存）
        WriteRepoFile(repo, "src/新模块/staged.h", "int staged_fn();\n");
        WriteRepoFile(repo, "src/应用/main.cpp",
            "#include \"../核心 模块/lib header.h\"\n#include \"../新模块/staged.h\"\nint main() { return 0; }\n");
        RunGit(repo, "add", "src/新模块/staged.h", "src/应用/main.cpp");

        // 工作区未暂存：删除 use_old.cpp，并新增未跟踪文件
        File.Delete(Path.Combine(repo, "src", "应用", "use_old.cpp"));
        WriteRepoFile(repo, "src/应用/untracked.cpp", "#include \"../核心 模块/lib header.h\"\n");

        using var pipeline = new DependencyExtractionPipeline(_git);

        // 已暂存快照（HEAD -> Index）：看到 staged.h 的新增边，看不到未跟踪 untracked.cpp，保留 use_old.cpp
        var stagedSnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new WorkingTreeTarget(StagedOnly: true), WorkingTreeGeneration: 1));
        Assert.Contains(stagedSnap.AllFiles, f => f.Path == "src/新模块/staged.h");
        Assert.Contains(stagedSnap.AllFiles, f => f.Path == "src/应用/use_old.cpp");
        Assert.DoesNotContain(stagedSnap.AllFiles, f => f.Path == "src/应用/untracked.cpp");
        Assert.Contains(stagedSnap.FileEvidences,
            e => e.TargetFile == "src/新模块/staged.h" && e.DiffKind == DependencyDiffKind.Added);

        // 未暂存快照（Index -> Disk）：含未跟踪 untracked.cpp，剔除已删 use_old.cpp 并在旧侧保留删除证据
        var unstagedSnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new WorkingTreeTarget(StagedOnly: false), WorkingTreeGeneration: 1));
        Assert.Contains(unstagedSnap.AllFiles, f => f.Path == "src/应用/untracked.cpp" && f.IsUntracked);
        Assert.DoesNotContain(unstagedSnap.AllFiles, f => f.Path == "src/应用/use_old.cpp");
        Assert.Contains(unstagedSnap.FileEvidences,
            e => e.SourceFile == "src/应用/use_old.cpp" && e.DiffKind == DependencyDiffKind.Removed && e.Side == DiffSide.Left);

        // 构造真实合并冲突分阶段项（stage 1/2/3）验证冲突标记
        var conflictRepo = CreateRepo("wt-conflict");
        WriteRepoFile(conflictRepo, "a.cpp", "#include \"x.h\"\nint a = 1;\n");
        WriteRepoFile(conflictRepo, "x.h", "int x();\n");
        RunGit(conflictRepo, "add", "--", ".");
        RunGit(conflictRepo, "commit", "-qm", "base");
        RunGit(conflictRepo, "checkout", "-qb", "feature");
        WriteRepoFile(conflictRepo, "a.cpp", "#include \"x.h\"\nint a = 2;\n");
        RunGit(conflictRepo, "commit", "-qam", "feature");
        RunGit(conflictRepo, "checkout", "-q", "main");
        WriteRepoFile(conflictRepo, "a.cpp", "#include \"x.h\"\nint a = 3;\n");
        RunGit(conflictRepo, "commit", "-qam", "main");
        // 触发合并冲突（允许非零退出码）
        await _runner.RunAsync(conflictRepo, ["merge", "feature"]);

        var conflictSnap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            conflictRepo, new WorkingTreeTarget(StagedOnly: true), WorkingTreeGeneration: 1));
        Assert.Equal(ProjectMapBuildStatus.Partial, conflictSnap.Coverage.Status);
        Assert.Contains(conflictSnap.UnresolvedReferences,
            u => u.SourceFile == "a.cpp" && u.Reason == UnresolvedReason.ConflictedIndex);
    }

    [Fact]
    public async Task AllFiveAdapters_ShouldHandleCppJsTsPackageJsonAndCSharpCandidatesAccurately()
    {
        var repo = CreateRepo("multi-lang");

        // 1. package.json: workspaces 成员资格不构成依赖；file: 与唯一 workspace: 构成依赖；重名 workspace 标 Ambiguous
        WriteRepoFile(repo, "package.json", """
            {
              "name": "monorepo-root",
              "private": true,
              "workspaces": ["packages/*"]
            }
            """);
        WriteRepoFile(repo, "packages/shared/package.json", """
            { "name": "@acme/shared", "version": "1.0.0" }
            """);
        WriteRepoFile(repo, "packages/shared/index.ts", "export interface SharedType { id: string; }\nexport const sharedVal = 1;\n");
        WriteRepoFile(repo, "packages/dup1/package.json", """
            { "name": "@acme/dup", "version": "1.0.0" }
            """);
        WriteRepoFile(repo, "packages/dup2/package.json", """
            { "name": "@acme/dup", "version": "1.0.0" }
            """);
        WriteRepoFile(repo, "packages/web/package.json", """
            {
              "name": "@acme/web",
              "dependencies": {
                "@acme/shared": "workspace:*",
                "local-util": "file:../util",
                "@acme/dup": "workspace:*"
              }
            }
            """);
        WriteRepoFile(repo, "packages/util/package.json", """
            { "name": "@acme/util", "version": "1.0.0" }
            """);

        // 2. JS/TS: 相对扩展名补全、目录入口 index.ts、type-only、动态导入、遮蔽 require、别名
        WriteRepoFile(repo, "packages/web/src/types.ts", "export type User = { name: string };\n");
        WriteRepoFile(repo, "packages/web/src/helpers/index.ts", "export const fmt = (s: string) => s;\n");
        WriteRepoFile(repo, "packages/web/src/app.ts", """
            import type { User } from './types';
            export { fmt } from './helpers';
            import '@/alias/missing';
            const dyn = import('./dyn/' + name);
            function isolated(require: (x: string) => void) {
                require('./types');
            }
            const realReq = require('./helpers');
            """);

        // 3. C/C++: 相对路径、条件编译、系统 <...>、宏包含
        WriteRepoFile(repo, "native/core/math.h", "int add(int a, int b);\n");
        WriteRepoFile(repo, "native/engine/run.cpp", """
            #include <vector>
            #include "../core/math.h"
            #ifdef USE_EXTRA
            #include "../core/math.h"
            #endif
            #include MACRO_HEADER
            int run() { return add(1, 2); }
            """);

        // 4. C# using 候选层 + global/static/alias/conditional 单列 + 局部语法错误容错
        WriteRepoFile(repo, "dotnet/Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        WriteRepoFile(repo, "dotnet/Lib/Widget.cs", "namespace Acme.Lib;\npublic class Widget {}\n");
        WriteRepoFile(repo, "dotnet/Svc/Svc.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        WriteRepoFile(repo, "dotnet/Svc/Service.cs", """
            using Acme.Lib;
            using static System.Math;
            using W = Acme.Lib.Widget;
            #if DEBUG
            using Acme.Lib;
            #endif
            namespace Acme.Svc;
            public class Service { public void Broken( }
            """);

        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "multi-lang repo");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));

        // package.json 检查
        Assert.Contains(snap.FileEvidences, e =>
            e.Kind == DependencyReferenceKind.PackageWorkspace &&
            e.SourceFile == "packages/web/package.json" &&
            e.TargetFile == "packages/shared/package.json");
        Assert.Contains(snap.FileEvidences, e =>
            e.Kind == DependencyReferenceKind.PackageFile &&
            e.SourceFile == "packages/web/package.json" &&
            e.TargetFile == "packages/util/package.json");
        // workspaces 成员资格不产生 root -> shared 边
        Assert.DoesNotContain(snap.FileEvidences, e => e.SourceFile == "package.json");
        // 重名 workspace 包标 Ambiguous
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "packages/web/package.json" && u.Reason == UnresolvedReason.Ambiguous);

        // JS/TS 检查
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "packages/web/src/app.ts" &&
            e.TargetFile == "packages/web/src/types.ts" &&
            e.IsTypeOnly);
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "packages/web/src/app.ts" &&
            e.TargetFile == "packages/web/src/helpers/index.ts" &&
            e.Kind == DependencyReferenceKind.JsTsExportFrom);
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "packages/web/src/app.ts" &&
            e.TargetFile == "packages/web/src/helpers/index.ts" &&
            e.Kind == DependencyReferenceKind.JsTsRequire);
        // 遮蔽 require 与动态 import 记为 DynamicOrMacro，不误连边
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "packages/web/src/app.ts" &&
            u.Reason == UnresolvedReason.DynamicOrMacro &&
            u.Detail!.Contains("Shadowed", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "packages/web/src/app.ts" &&
            u.Reason == UnresolvedReason.DynamicOrMacro &&
            u.Detail!.Contains("Dynamic import", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "packages/web/src/app.ts" &&
            u.RawText.Contains("@/alias/missing"));

        // C/C++ 检查
        var cppEvs = snap.FileEvidences.Where(e => e.SourceFile == "native/engine/run.cpp").ToArray();
        Assert.Equal(2, cppEvs.Length);
        Assert.Contains(cppEvs, e => !e.IsConditional && e.TargetFile == "native/core/math.h");
        Assert.Contains(cppEvs, e => e.IsConditional && e.ConditionExpression!.Contains("USE_EXTRA"));
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "native/engine/run.cpp" && u.Reason == UnresolvedReason.External && u.RawText.Contains("<vector>"));
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "native/engine/run.cpp" && u.Reason == UnresolvedReason.DynamicOrMacro && u.RawText.Contains("MACRO_HEADER"));

        // C# 候选虚线层 + 语法错误局部保留检查
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "dotnet/Svc/Service.cs" &&
            e.Layer == DependencyLayer.Candidate &&
            e.CandidateDirectories is ["dotnet/Lib"]);
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "dotnet/Svc/Service.cs" && u.Reason == UnresolvedReason.ConditionalOrVariable);
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "dotnet/Svc/Service.cs" && u.Reason == UnresolvedReason.SyntaxErrorPartial);
        Assert.Equal(ProjectMapBuildStatus.Partial, snap.Coverage.Status);
    }

    [Fact]
    public void GraphBuilderAndLayoutEngine_ShouldDrillSingleCppRepoContractSccAndStayDeterministic()
    {
        // 1. 单项目无清单 C/C++ 仓库：仅有 src/ 顶层，应自动下钻为 src/core 与 src/net 而不压成单节点自环
        var files = new[]
        {
            new ProjectSnapshotFileEntry("CMakeLists.txt", null),
            new ProjectSnapshotFileEntry("src/core/a.cpp", null),
            new ProjectSnapshotFileEntry("src/net/b.cpp", null),
            new ProjectSnapshotFileEntry("src/ui/c.cpp", null)
        };
        var partition = ProjectMapGraphBuilder.BuildModulePartition(
            files,
            new Dictionary<string, FileChangeItem>(),
            new Dictionary<string, bool>());
        Assert.Contains(partition.Modules, m => m.Path == "src/core");
        Assert.Contains(partition.Modules, m => m.Path == "src/net");
        Assert.Contains(partition.Modules, m => m.Path == "src/ui");
        Assert.Contains(partition.Modules, m => m.Id == ProjectMapGraphBuilder.RootModuleId);

        // 2. SCC 收缩与确定性分层（A <-> B 形成环，B -> C；候选虚线 C -> A 不得计入循环）
        ProjectMapNode Mk(string id) => new(id, id, id, ProjectMapNodeKind.Module, 3, "C#", 0, 0, FileChangeStatus.Unchanged);
        var nodes = new[] { Mk("A"), Mk("B"), Mk("C") };
        DependencyEdge MkEdge(string s, string t, DependencyLayer layer) =>
            new($"{layer}:{s}->{t}", s, t, layer, DependencyDiffKind.Unchanged, 1, 0, 0, false, []);

        var edges = new[]
        {
            MkEdge("A", "B", DependencyLayer.Verified),
            MkEdge("B", "A", DependencyLayer.Verified),
            MkEdge("B", "C", DependencyLayer.Verified),
            MkEdge("C", "A", DependencyLayer.Candidate)
        };

        var layout1 = ProjectMapLayoutEngine.ComputeLayout(nodes, edges);
        var layout2 = ProjectMapLayoutEngine.ComputeLayout(nodes.Reverse().ToArray(), edges.Reverse().ToArray());

        Assert.Equal(1, layout1.CycleCount);
        var nodeA = layout1.Nodes.Single(n => n.Node.Id == "A");
        var nodeB = layout1.Nodes.Single(n => n.Node.Id == "B");
        var nodeC = layout1.Nodes.Single(n => n.Node.Id == "C");
        Assert.True(nodeA.IsInCycle);
        Assert.True(nodeB.IsInCycle);
        Assert.False(nodeC.IsInCycle); // Candidate 虚线边未将 C 卷入循环
        Assert.True(nodeC.LayerIndex > nodeB.LayerIndex);

        // 确定性：输入顺序打乱后坐标完全一致
        for (var i = 0; i < layout1.Nodes.Count; i++)
        {
            Assert.Equal(layout1.Nodes[i].Node.Id, layout2.Nodes[i].Node.Id);
            Assert.Equal(layout1.Nodes[i].X, layout2.Nodes[i].X);
            Assert.Equal(layout1.Nodes[i].Y, layout2.Nodes[i].Y);
        }
    }

    [Fact]
    public async Task BudgetsEvictionAndCancellation_ShouldRespectLimitsAndReportPartialCoverage()
    {
        var repo = CreateRepo("budgets");
        for (var i = 0; i < 12; i++)
        {
            WriteRepoFile(repo, $"src/Mod{i:D2}/f{i:D2}.cpp", $"#include \"../Mod{(i + 1) % 12:D2}/f{(i + 1) % 12:D2}.h\"\n");
            WriteRepoFile(repo, $"src/Mod{i:D2}/f{i:D2}.h", $"int fn_{i}();\n");
        }

        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "many files");

        // 1. 路径条数预算截断 -> Partial 且 TotalFiles == null（总数未知）
        var tightPathBudgets = new ProjectMapBudgets(MaxPathEntriesTotal: 6);
        using (var pathPipe = new DependencyExtractionPipeline(_git, tightPathBudgets))
        {
            var snap = await pathPipe.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));
            Assert.Equal(ProjectMapBuildStatus.Partial, snap.Coverage.Status);
            Assert.Null(snap.Coverage.TotalFiles);
            Assert.Null(snap.Coverage.EligibleFiles);
            Assert.False(snap.Coverage.ReverseScanComplete);
            Assert.False(snap.Coverage.CanShowNoDirectDependenciesMessage);
        }

        // 2. 解析数量上限 + LRU 缓存淘汰
        var tightCacheBudgets = new ProjectMapBudgets(MaxDistinctContents: 4, MaxCacheEntries: 3);
        using (var cachePipe = new DependencyExtractionPipeline(_git, tightCacheBudgets))
        {
            var snap = await cachePipe.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));
            Assert.Equal(ProjectMapBuildStatus.Partial, snap.Coverage.Status);
            Assert.True(cachePipe.CachedExtractionCount <= 3);
        }

        // 3. 取消令牌立即中止建图
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var cancelPipe = new DependencyExtractionPipeline(_git);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelPipe.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)), cts.Token));
    }

    [Fact]
    public void NavigationHistoryKeybindingsAndCanvasGuardrails_ShouldMeetContracts()
    {
        // 1. 跨地图、下钻与代码的 NavigationHistory 回放
        var history = new NavigationHistory();
        var session = Guid.NewGuid();
        var wt = new WorkingTreeTarget(false);
        var fileA = new FileChangeItem("src/App/Program.cs", null, FileChangeStatus.Modified, false);

        var locCode = NavigationLocation.ForFile(session, wt, fileA, CodeViewMode.Diff, 10);
        var locMapRoot = NavigationLocation.ForProjectMap(session, wt, new ProjectMapNavigation("", null, null, true));
        var locMapDrill = NavigationLocation.ForProjectMap(session, wt, new ProjectMapNavigation("src/App", "file:src/App/Program.cs", null, false));

        history.Push(locCode);
        history.Push(locMapRoot);
        history.Push(locMapDrill);

        Assert.Equal(locMapRoot, history.GoBack());
        Assert.Equal(locCode, history.GoBack());
        Assert.Equal(locMapRoot, history.GoForward());
        Assert.Equal(locMapDrill, history.GoForward());

        // 2. 新快捷键无冲突注册与解析
        var kbDir = Path.Combine(_tempRoot, "kb");
        Directory.CreateDirectory(kbDir);
        var store = new VonSense.Storage.KeybindingStore(new VonSense.Storage.AppPaths(kbDir));
        Assert.Equal(AppCommandIds.ToggleProjectMap, store.ResolveCommand("Primary+M"));
        Assert.Equal(AppCommandIds.LocateInProjectTree, store.ResolveCommand("Primary+Shift+E"));
        Assert.Equal(AppCommandIds.ToggleRelationsDrawer, store.ResolveCommand("Primary+Shift+R"));

        // 3. 画布软上限（24/48）与硬上限（48/96）护栏
        var nodes55 = Enumerable.Range(0, 55)
            .Select(i => new ProjectMapNode($"mod:m{i:D2}", $"m{i:D2}", $"Mod{i:D2}", ProjectMapNodeKind.Module, 2, "C#", i == 0 ? 1 : 0, 0, i == 0 ? FileChangeStatus.Modified : FileChangeStatus.Unchanged))
            .ToArray();
        var emptyDict = new Dictionary<string, FileChangeItem>();
        var emptyRev = new Dictionary<string, bool>();
        var emptyMap = new Dictionary<string, string>();
        var coverageComplete = new MapCoverageReport(ProjectMapBuildStatus.Complete, 55, 55, 55, 1024, 0, true, true, [], null, false);

        var snap55 = new ProjectMapSnapshot(null, wt, coverageComplete, [], [], emptyDict, emptyRev, nodes55, emptyMap, [], [], []);
        var overHard = ProjectMapGraphBuilder.BuildViewGraph(snap55, new ProjectMapViewFilter());
        Assert.True(overHard.ExceedsHardCanvasLimit);

        var ring = snap55 with { Modules = nodes55.Take(30).ToArray(),
            Edges = Enumerable.Range(0, 30).Select(i => CycleEdge(nodes55[i].Id, nodes55[(i+1)%30].Id)).ToArray() };
        var trimmed = ProjectMapGraphBuilder.BuildViewGraph(ring, new ProjectMapViewFilter());
        Assert.Empty(new ProjectMapCycleDetails(trimmed.Nodes, trimmed.Edges).Members(nodes55[0].Id));
        var full = ProjectMapGraphBuilder.BuildViewGraph(ring, new ProjectMapViewFilter(MaxCanvasNodes: 48));
        Assert.Equal(30, new ProjectMapCycleDetails(full.Nodes, full.Edges).Members(nodes55[0].Id).Count);
        var diff = ProjectMapGraphBuilder.BuildViewGraph(ring, new ProjectMapViewFilter(DiffEdgesOnly: true));
        Assert.Empty(new ProjectMapCycleDetails(diff.Nodes, diff.Edges).Members(nodes55[0].Id));

        var snap30 = snap55 with { Modules = nodes55.Take(30).ToArray() };
        var overSoft = ProjectMapGraphBuilder.BuildViewGraph(snap30, new ProjectMapViewFilter(MaxCanvasNodes: 24, HardMaxCanvasNodes: 48));
        Assert.False(overSoft.ExceedsHardCanvasLimit);
        Assert.True(overSoft.WasCollapsedToLimit);
        Assert.True(overSoft.CanExpandToHardLimit);
        Assert.Equal(24, overSoft.Nodes.Count);
        Assert.Contains(overSoft.Nodes, n => n.Id == "mod:m00"); // 变更节点优先保留

        var expanded30 = ProjectMapGraphBuilder.BuildViewGraph(snap30, new ProjectMapViewFilter(MaxCanvasNodes: 48, HardMaxCanvasNodes: 48));
        Assert.False(expanded30.WasCollapsedToLimit);
        Assert.Equal(30, expanded30.Nodes.Count);

        // 4. 仅全覆盖且无待定仓内未解析引用时允许展示“无直接仓内依赖”
        Assert.True(coverageComplete.CanShowNoDirectDependenciesMessage);
        var coverageWithUnresolved = coverageComplete with { HasPendingInRepoUnresolved = true };
        Assert.False(coverageWithUnresolved.CanShowNoDirectDependenciesMessage);
    }

    [Fact]
    public async Task ReadBlobsBatchAsync_ShouldReadMultipleHistoricalBlobsAndSkipOversizedOnes()
    {
        var repo = CreateRepo("batch-blobs");
        WriteRepoFile(repo, "small.txt", "hello world\n");
        WriteRepoFile(repo, "中文 路径.txt", "你好，世界\n");
        WriteRepoFile(repo, "big.txt", new string('A', 2048));
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "three blobs");
        var sha = RunGit(repo, "rev-parse", "HEAD");

        var list = await _git.ListSnapshotFilesAsync(repo, ProjectMapSnapshotSideKind.Commit, sha);
        Assert.Equal(ProjectSnapshotListStatus.Success, list.Status);
        Assert.Equal(3, list.Files.Count);

        var oids = list.Files.Select(f => f.BlobId!).ToArray();
        var batch = await _git.ReadBlobsBatchAsync(repo, oids, maxFileBytes: 1024);
        Assert.Equal(2, batch.Count); // big.txt 超过 1024 字节被跳过
        var smallOid = list.Files.Single(f => f.Path == "small.txt").BlobId!;
        var cnOid = list.Files.Single(f => f.Path == "中文 路径.txt").BlobId!;
        Assert.Equal("hello world\n", Encoding.UTF8.GetString(batch[smallOid]));
        Assert.Equal("你好，世界\n", Encoding.UTF8.GetString(batch[cnOid]));
    }

    [Fact]
    public async Task CppBareInclude_ShouldNotGuessUniqueHeaderInUnrelatedDirectory()
    {
        var repo = CreateRepo("cpp-no-guess");
        WriteRepoFile(repo, "other/dir/only_elsewhere.h", "int unrelated();\n");
        WriteRepoFile(repo, "src/app/main.cpp", "#include \"only_elsewhere.h\"\nint main() { return 0; }\n");
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "cpp bare include");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));

        Assert.DoesNotContain(snap.FileEvidences, e =>
            e.SourceFile == "src/app/main.cpp" && e.Layer == DependencyLayer.Verified);
        var unresolved = Assert.Single(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/app/main.cpp" && u.RawText.Contains("only_elsewhere.h"));
        Assert.Equal(UnresolvedReason.NotFound, unresolved.Reason);
        Assert.NotNull(unresolved.Candidates);
        Assert.Contains("other/dir/only_elsewhere.h", unresolved.Candidates!);
    }

    [Fact]
    public async Task BaseSnapshotTruncationOrFailure_ShouldMarkCoveragePartialAndNonComparable()
    {
        var repo = CreateRepo("base-partial");
        WriteRepoFile(repo, "src/A/a.h", "int a();\n");
        WriteRepoFile(repo, "src/A/a.cpp", "#include \"a.h\"\n");
        WriteRepoFile(repo, "src/B/b.h", "int b();\n");
        WriteRepoFile(repo, "src/B/b.cpp", "#include \"b.h\"\n");
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init");

        // 1. Head 有 4 个文件，总路径预算设为 5 -> Head 完整枚举（4 条），Base 剩余预算 1 触发截断
        var baseTruncBudgets = new ProjectMapBudgets(MaxPathEntriesTotal: 5);
        using (var truncPipeline = new DependencyExtractionPipeline(_git, baseTruncBudgets))
        {
            var snap = await truncPipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));
            Assert.Equal(ProjectMapBuildStatus.Partial, snap.Coverage.Status);
            Assert.False(snap.Coverage.ComparableDiffAvailable);
        }

        // 2. 模拟基线侧枚举失败 -> 返回 Partial 且 ComparableDiffAvailable == false
        var failingBaseGit = new BaseFailureGitWrapper(_git);
        using (var failPipeline = new DependencyExtractionPipeline(failingBaseGit))
        {
            var snap = await failPipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));
            Assert.Equal(ProjectMapBuildStatus.Partial, snap.Coverage.Status);
            Assert.False(snap.Coverage.ComparableDiffAvailable);
            Assert.Contains(snap.Coverage.SkipReasons, r => r.Contains("Base snapshot enumeration failed", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task CachedSnapshotReuse_ShouldRefreshReviewedFilesWithoutReEnumeratingOrReparsing()
    {
        var repo = CreateRepo("cache-review-refresh");
        WriteRepoFile(repo, "src/Core/Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        WriteRepoFile(repo, "src/Core/Model.cs", "namespace Demo.Core;\npublic class Model {}\n");
        WriteRepoFile(repo, "src/App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><ProjectReference Include="..\Core\Core.csproj" /></ItemGroup>
            </Project>
            """);
        WriteRepoFile(repo, "src/App/Program.cs", "namespace Demo.App;\npublic class Program {}\n");
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init");
        WriteRepoFile(repo, "src/Core/Model.cs", "namespace Demo.Core;\npublic class Model { public int X => 1; }\n");

        var countingGit = new CountingGitWrapper(_git);
        using var pipeline = new DependencyExtractionPipeline(countingGit);
        var changed = new[] { new FileChangeItem("src/Core/Model.cs", null, FileChangeStatus.Modified, false) };

        var first = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo,
            new WorkingTreeTarget(false),
            WorkingTreeGeneration: 1,
            ChangedFiles: changed,
            ReviewedFiles: new Dictionary<string, bool> { ["src/Core/Model.cs"] = false }));

        var listCallsAfterFirst = countingGit.ListSnapshotCalls;
        var batchCallsAfterFirst = countingGit.ReadBlobsBatchCalls;
        Assert.Equal(0, first.Modules.Single(m => m.Path == "src/Core").ReviewedFileCount);

        var second = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo,
            new WorkingTreeTarget(false),
            WorkingTreeGeneration: 1,
            ChangedFiles: changed,
            ReviewedFiles: new Dictionary<string, bool> { ["src/Core/Model.cs"] = true }));

        Assert.Equal(listCallsAfterFirst, countingGit.ListSnapshotCalls);
        Assert.Equal(batchCallsAfterFirst, countingGit.ReadBlobsBatchCalls);
        Assert.Equal(1, second.Modules.Single(m => m.Path == "src/Core").ReviewedFileCount);
        Assert.True(pipeline.ActiveSnapshot!.Modules.Single(m => m.Path == "src/Core").ReviewedFileCount == 1);
    }

    [Fact]
    public async Task Cpp20Modules_ShouldExtractAndBindPrimaryImplPartitionsHeaderUnitsReExportsAndConditionals()
    {
        var repo = CreateRepo("cpp20-modules");
        WriteRepoFile(repo, "CMakeLists.txt", "cmake_minimum_required(VERSION 3.28)\nproject(Mushroom)\n");
        WriteRepoFile(repo, "src/core/local_cfg.hpp", "#pragma once\ninline constexpr int kCfg = 1'000'000;\n");
        WriteRepoFile(repo, "src/core/core_math.ixx", """
            export module mushroom.core:math.vec [[maybe_unused]];
            export struct Vec3 { float x, y, z; };
            """);
        WriteRepoFile(repo, "src/core/core_internal.ixx", """
            module mushroom.core:internal.util;
            int InternalMagic() { return 0xFF'AA; }
            """);
        WriteRepoFile(repo, "src/core/core.ixx", """
            module;
            #include <vector>
            export module mushroom.core;
            export
            import :math.vec;
            import :internal.util;
            import "local_cfg.hpp";
            import <string>;
            import std;
            import std.compat;
            #define FAKE_IMPORT import fake.macro;
            const char* rawTxt = R"delim(
                import fake.raw;
                export module fake.raw;
            )delim";
            module :private;
            export module ignored.after.private;
            int module = 1;
            int FakeUse() {
                int import = 2;
                return module + import;
            }
            """);
        WriteRepoFile(repo, "src/core/core_impl.cpp", """
            module mushroom.core;
            import :internal.util;
            void CoreInit() {}
            """);
        WriteRepoFile(repo, "src/simd/simd.ixx", """
            export module mushroom.simd;
            export int SimdWidth() { return 8; }
            """);
        WriteRepoFile(repo, "src/dup/a.ixx", "export module dup.mod;\n");
        WriteRepoFile(repo, "src/dup/b.ixx", "export module dup.mod;\n");
        WriteRepoFile(repo, "src/render/render.ixx", """
            export module mushroom.render;
            export import mushroom.core;
            #ifdef USE_SIMD
            import mushroom.simd;
            #endif
            import missing.external;
            import dup.mod;
            struct S { int import; };
            void dummy() {
                S s{};
                s.import = 1;
            }
            """);
        WriteRepoFile(repo, "src/main.cpp", """
            import mushroom.render;
            import :orphan;
            int main() { return 0; }
            """);
        WriteRepoFile(repo, "tests/unit.cpp", "import mushroom.core;\nint run() { return 0; }\n");

        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init cpp20 modules");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));

        Assert.Equal(ProjectMapBuildStatus.Complete, snap.Coverage.Status);
        Assert.DoesNotContain(snap.UnresolvedReferences, u => u.Reason == UnresolvedReason.SyntaxErrorPartial);

        // 1. 主模块导入与再导出：render.ixx -> core.ixx
        var renderToCore = Assert.Single(snap.FileEvidences, e =>
            e.SourceFile == "src/render/render.ixx" &&
            e.TargetFile == "src/core/core.ixx" &&
            e.Kind == DependencyReferenceKind.CppModuleImport);
        Assert.True(renderToCore.IsReExport);

        // 2. #ifdef 条件模块导入：render.ixx -> simd.ixx
        var renderToSimd = Assert.Single(snap.FileEvidences, e =>
            e.SourceFile == "src/render/render.ixx" &&
            e.TargetFile == "src/simd/simd.ixx" &&
            e.Kind == DependencyReferenceKind.CppModuleImport);
        Assert.True(renderToSimd.IsConditional);
        Assert.Contains("#ifdef USE_SIMD", renderToSimd.ConditionExpression);

        // 3. 点分分区导入（导出分区 + 内部实现分区）：core.ixx -> core_math.ixx / core_internal.ixx
        var coreToMathPart = Assert.Single(snap.FileEvidences, e =>
            e.SourceFile == "src/core/core.ixx" &&
            e.TargetFile == "src/core/core_math.ixx" &&
            e.Kind == DependencyReferenceKind.CppModulePartitionImport);
        Assert.True(coreToMathPart.IsReExport);
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "src/core/core.ixx" &&
            e.TargetFile == "src/core/core_internal.ixx" &&
            e.Kind == DependencyReferenceKind.CppModulePartitionImport &&
            !e.IsReExport);

        // 4. 内部实现分区绝不反向连边主模块接口（防虚假环）
        Assert.DoesNotContain(snap.FileEvidences, e =>
            e.SourceFile == "src/core/core_internal.ixx" &&
            e.TargetFile == "src/core/core.ixx");

        // 5. 模块实现单元自动连边指向主模块接口：core_impl.cpp -> core.ixx（且能解析同模块 :internal.util）
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "src/core/core_impl.cpp" &&
            e.TargetFile == "src/core/core.ixx" &&
            e.Kind == DependencyReferenceKind.CppModuleImplementationOf);
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "src/core/core_impl.cpp" &&
            e.TargetFile == "src/core/core_internal.ixx" &&
            e.Kind == DependencyReferenceKind.CppModulePartitionImport);

        // 6. 本地与系统头文件单元
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "src/core/core.ixx" &&
            e.TargetFile == "src/core/local_cfg.hpp" &&
            e.Kind == DependencyReferenceKind.CppHeaderUnitImport);
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/core/core.ixx" &&
            u.RawText.Contains("<string>", StringComparison.Ordinal) &&
            u.Reason == UnresolvedReason.External);

        // 7. 标准库模块 std / std.compat 归 External；未知模块归 NotFound；重复声明归 Ambiguous；无所属模块的 :orphan 归 NotFound
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/core/core.ixx" && u.RawText.Contains("import std;", StringComparison.Ordinal) && u.Reason == UnresolvedReason.External);
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/core/core.ixx" && u.RawText.Contains("import std.compat;", StringComparison.Ordinal) && u.Reason == UnresolvedReason.External);
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/render/render.ixx" && u.RawText.Contains("missing.external", StringComparison.Ordinal) && u.Reason == UnresolvedReason.NotFound);
        var dupUnresolved = Assert.Single(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/render/render.ixx" && u.RawText.Contains("dup.mod", StringComparison.Ordinal));
        Assert.Equal(UnresolvedReason.Ambiguous, dupUnresolved.Reason);
        Assert.Equal(2, dupUnresolved.Candidates!.Count);
        Assert.Contains(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/main.cpp" && u.RawText.Contains(":orphan", StringComparison.Ordinal) && u.Reason == UnresolvedReason.NotFound);

        // 8. 原始字符串、宏体与普通变量/字段零假阳性
        Assert.DoesNotContain(snap.UnresolvedReferences, u =>
            u.RawText.Contains("fake.raw", StringComparison.Ordinal) ||
            u.RawText.Contains("fake.macro", StringComparison.Ordinal));
        Assert.DoesNotContain(snap.FileEvidences, e =>
            e.RawText.Contains("fake.raw", StringComparison.Ordinal) ||
            e.RawText.Contains("fake.macro", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cpp20Modules_Stage1CacheHit_ShouldPreserveDeclaredModuleAndReExportAcrossRebuilds()
    {
        var repo = CreateRepo("cpp20-cache-roundtrip");
        WriteRepoFile(repo, "src/core/part.ixx", "export module demo.core:part;\nexport int p() { return 1; }\n");
        WriteRepoFile(repo, "src/core/core.ixx", "export module demo.core;\nexport import :part;\n");
        WriteRepoFile(repo, "src/core/core.cpp", "module demo.core;\nimport :part;\n");
        WriteRepoFile(repo, "src/app/main.cpp", "import demo.core;\nint main() { return 0; }\n");
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init cache test");

        var countingExtractor = new CountingExtractorWrapper(new CppIncludeDependencyExtractor());
        using var pipeline = new DependencyExtractionPipeline(_git, extractors: [countingExtractor]);

        var first = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new WorkingTreeTarget(false), ForceRebuild: true));
        var callsAfterFirst = countingExtractor.ExtractCalls;
        Assert.InRange(callsAfterFirst, 4, 8);

        // ForceRebuild 跳过活动快照复用但命中阶段一 LRU 内容缓存：不得重复调用 Extract，且分区/主模块/实现边完全保留
        var second = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            repo, new WorkingTreeTarget(false), ForceRebuild: true));
        Assert.Equal(callsAfterFirst, countingExtractor.ExtractCalls);
        Assert.Equal(first.FileEvidences.Count, second.FileEvidences.Count);

        var reExportPart = Assert.Single(second.FileEvidences, e =>
            e.SourceFile == "src/core/core.ixx" &&
            e.TargetFile == "src/core/part.ixx" &&
            e.Kind == DependencyReferenceKind.CppModulePartitionImport);
        Assert.True(reExportPart.IsReExport);
        Assert.Contains(second.FileEvidences, e =>
            e.SourceFile == "src/core/core.cpp" &&
            e.TargetFile == "src/core/core.ixx" &&
            e.Kind == DependencyReferenceKind.CppModuleImplementationOf);
        Assert.Contains(second.FileEvidences, e =>
            e.SourceFile == "src/app/main.cpp" &&
            e.TargetFile == "src/core/core.ixx" &&
            e.Kind == DependencyReferenceKind.CppModuleImport);
    }

    [Fact]
    public void ProjectMapLayoutEngine_ShouldDifferentiateNodeHeightsByKind()
    {
        var nodes = new[]
        {
            new ProjectMapNode("mod:a", "src/A", "A", ProjectMapNodeKind.Module, 5, "C#", 0, 0, FileChangeStatus.Unchanged),
            new ProjectMapNode("dir:b", "src/B", "B", ProjectMapNodeKind.Directory, 3, "C/C++", 0, 0, FileChangeStatus.Unchanged),
            new ProjectMapNode("file:c", "src/c.ixx", "c.ixx", ProjectMapNodeKind.File, 1, "C/C++", 0, 0, FileChangeStatus.Modified)
        };
        var edges = new[]
        {
            new DependencyEdge("v:a->b", "mod:a", "dir:b", DependencyLayer.Verified, DependencyDiffKind.Unchanged, 1, 0, 0, false, []),
            new DependencyEdge("v:a->c", "mod:a", "file:c", DependencyLayer.Verified, DependencyDiffKind.Unchanged, 1, 0, 0, false, [])
        };

        var layout = ProjectMapLayoutEngine.ComputeLayout(nodes, edges);
        var modNode = layout.Nodes.Single(n => n.Node.Id == "mod:a");
        var dirNode = layout.Nodes.Single(n => n.Node.Id == "dir:b");
        var fileNode = layout.Nodes.Single(n => n.Node.Id == "file:c");

        Assert.Equal(68.0, modNode.Height);
        Assert.Equal(64.0, dirNode.Height);
        Assert.Equal(50.0, fileNode.Height);
        // 同列节点（dir:b 与 file:c 在右侧第 1 列）不得重叠且精确间隔 VerticalGap
        Assert.Equal(dirNode.X, fileNode.X);
        Assert.Equal(dirNode.Y + dirNode.Height + ProjectMapLayoutEngine.VerticalGap, fileNode.Y);
    }

    [Fact]
    public void ProjectMapGraphBuilder_ShouldExpandKnownSourceContainerWithMultipleTopDirsAndKeepDirectFiles()
    {
        var files = new[]
        {
            new ProjectSnapshotFileEntry("CMakeLists.txt", "b1"),
            new ProjectSnapshotFileEntry("src/main.cpp", "b2"),
            new ProjectSnapshotFileEntry("src/core/core.ixx", "b3"),
            new ProjectSnapshotFileEntry("src/render/render.ixx", "b4"),
            new ProjectSnapshotFileEntry("tests/unit.cpp", "b5"),
            new ProjectSnapshotFileEntry("cmake/deps.cmake", "b6")
        };

        var partition = ProjectMapGraphBuilder.BuildModulePartition(
            files,
            new Dictionary<string, FileChangeItem>(StringComparer.Ordinal),
            new Dictionary<string, bool>(StringComparer.Ordinal));

        Assert.False(partition.HasManifestBoundaries);
        Assert.Contains(partition.Modules, m => m.Id == "dir:src/core" && m.DisplayName == "core");
        Assert.Contains(partition.Modules, m => m.Id == "dir:src/render" && m.DisplayName == "render");
        // src 根下的直属文件 src/main.cpp 必须保留在 dir:src 中
        var srcDirectNode = Assert.Single(partition.Modules, m => m.Id == "dir:src");
        Assert.Equal("src", srcDirectNode.Path);
        Assert.Equal(1, srcDirectNode.FileCount);
        Assert.Equal("dir:src", partition.FileToModuleId["src/main.cpp"]);
        Assert.Contains(partition.Modules, m => m.Id == "dir:tests");
        Assert.Contains(partition.Modules, m => m.Id == "dir:cmake");
        Assert.Contains(partition.Modules, m => m.Id == ProjectMapGraphBuilder.RootModuleId);

        // 验证下钻到 src 目录时：展示 main.cpp（File）、core（Directory）、render（Directory）
        var dummySnap = new ProjectMapSnapshot(
            SnapshotKey: null,
            Target: new WorkingTreeTarget(false),
            Coverage: new MapCoverageReport(ProjectMapBuildStatus.Complete, files.Length, files.Length, files.Length, 1024, 0, true, true, []),
            AllFiles: files,
            BaseFiles: files,
            ChangedFiles: new Dictionary<string, FileChangeItem>(StringComparer.Ordinal),
            ReviewedFiles: new Dictionary<string, bool>(StringComparer.Ordinal),
            Modules: partition.Modules,
            FileToModuleId: partition.FileToModuleId,
            Edges: [],
            FileEvidences: [],
            UnresolvedReferences: []);

        var scoped = ProjectMapGraphBuilder.BuildViewGraph(dummySnap, new ProjectMapViewFilter(ScopePath: "src"));
        Assert.Contains(scoped.Nodes, n => n.Kind == ProjectMapNodeKind.File && n.Path == "src/main.cpp");
        Assert.Contains(scoped.Nodes, n => n.Kind == ProjectMapNodeKind.Directory && n.Path == "src/core");
        Assert.Contains(scoped.Nodes, n => n.Kind == ProjectMapNodeKind.Directory && n.Path == "src/render");

        DependencyEvidence Link(string source, string target) => new(source, target, "a", "b", 1, "import",
            DiffSide.Right, DependencyReferenceKind.CppModuleImport, DependencyLayer.Verified);
        var nested = ProjectMapGraphBuilder.BuildViewGraph(dummySnap with
        {
            FileEvidences = [Link(files[2].Path, files[3].Path), Link(files[3].Path, files[2].Path)]
        }, new ProjectMapViewFilter(ScopePath: "src"));
        Assert.Equal(2, new ProjectMapCycleDetails(nested.Nodes, nested.Edges)
            .Members(nested.Nodes.Single(n => n.Path == "src/core").Id).Count);
    }

    [Fact]
    public async Task Cpp20Modules_BomPrefixCharLiteralAndPrefixedRawStrings_ShouldNotBreakExtraction()
    {
        var extractor = new CppIncludeDependencyExtractor();

        // 1. UTF-8 BOM 开头的 .ixx 首行 export module、#include 与 #ifdef 正常提取
        var bomIxx = "\uFEFFexport module bom.core;\nimport bom.dep;\n";
        var bomRes = extractor.Extract("src/core/bom.ixx", bomIxx);
        Assert.NotNull(bomRes.DeclaredCppModule);
        Assert.Equal("bom.core", bomRes.DeclaredCppModule!.ModuleName);
        Assert.True(bomRes.DeclaredCppModule.IsExported);
        Assert.Contains(bomRes.Declarations, d => d.Kind == DependencyReferenceKind.CppModuleImport && d.Specifier == "bom.dep");

        var bomInclude = "\uFEFF#ifdef ENABLE_BOM\n#include \"cfg.hpp\"\nimport bom.cond;\n#endif\n";
        var bomIncRes = extractor.Extract("src/core/bom_inc.cpp", bomInclude);
        Assert.Contains(bomIncRes.Declarations, d => d.Kind == DependencyReferenceKind.CppInclude && d.Specifier == "cfg.hpp" && d.IsConditional);
        Assert.Contains(bomIncRes.Declarations, d => d.Kind == DependencyReferenceKind.CppModuleImport && d.Specifier == "bom.cond" && d.IsConditional);

        // 2. u8'{' / u8'a' 与数字分隔符 1'000'000 / 0xFF'AA / 0b1010'0101 并存时不破坏 braceDepth
        // 3. u8R"delim(...)delim" 与 LR"(...)" 多行原始字符串零假阳性
        var repo = CreateRepo("cpp20-lexer-edges");
        WriteRepoFile(repo, "src/core/base.ixx", "\uFEFFexport module edge.base;\nexport int BaseVal() { return 1; }\n");
        WriteRepoFile(repo, "src/app/app.ixx",
            "\uFEFFexport module edge.app;\n" +
            "const char8_t openBrace = u8'{';\n" +
            "const char8_t letterA = u8'a';\n" +
            "constexpr int decNum = 1'000'000;\n" +
            "constexpr int hexNum = 0xFF'AA;\n" +
            "constexpr int binNum = 0b1010'0101;\n" +
            "const char8_t* u8Raw = u8R\"delim(\n" +
            "import fake.u8raw;\n" +
            "export module fake.u8mod;\n" +
            ")delim\";\n" +
            "const wchar_t* wideRaw = LR\"(\n" +
            "import fake.wideraw;\n" +
            ")\";\n" +
            "import edge.base;\n");

        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init lexer edge cases");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));

        Assert.Equal(ProjectMapBuildStatus.Complete, snap.Coverage.Status);
        Assert.Contains(snap.FileEvidences, e =>
            e.SourceFile == "src/app/app.ixx" &&
            e.TargetFile == "src/core/base.ixx" &&
            e.Kind == DependencyReferenceKind.CppModuleImport);
        Assert.DoesNotContain(snap.UnresolvedReferences, u =>
            u.RawText.Contains("fake.u8raw", StringComparison.Ordinal) ||
            u.RawText.Contains("fake.wideraw", StringComparison.Ordinal));
        Assert.DoesNotContain(snap.FileEvidences, e =>
            e.RawText.Contains("fake.u8raw", StringComparison.Ordinal) ||
            e.RawText.Contains("fake.wideraw", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CppAndC_SameContentBlobAndRename_ShouldNotCrossContaminateCache()
    {
        var repo = CreateRepo("c-cpp-cache-variant");
        const string sharedContent = "import demo.core;\nint entry(void) { return 0; }\n";
        WriteRepoFile(repo, "src/core/core.ixx", "export module demo.core;\nexport int k = 1;\n");
        // 同内容同时以 .c（按字典序更靠前）与 .cpp 存在，且反序文件也共存
        WriteRepoFile(repo, "src/a_first.c", sharedContent);
        WriteRepoFile(repo, "src/z_second.cpp", sharedContent);
        WriteRepoFile(repo, "src/b_first.cpp", sharedContent);
        WriteRepoFile(repo, "src/y_second.c", sharedContent);
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init same blob c and cpp");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap1 = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));
        Assert.Contains(snap1.FileEvidences, e => e.SourceFile == "src/z_second.cpp" && e.TargetFile == "src/core/core.ixx");
        Assert.Contains(snap1.FileEvidences, e => e.SourceFile == "src/b_first.cpp" && e.TargetFile == "src/core/core.ixx");
        Assert.DoesNotContain(snap1.FileEvidences, e => e.SourceFile is "src/a_first.c" or "src/y_second.c");

        // 模拟 .c 改名为 .cpp 并命中同内容阶段一缓存：不得复用 "c" 变体的空结果
        RunGit(repo, "mv", "src/a_first.c", "src/a_first.cpp");
        RunGit(repo, "commit", "-qm", "rename c to cpp");
        var snap2 = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false), ForceRebuild: true));
        Assert.Contains(snap2.FileEvidences, e => e.SourceFile == "src/a_first.cpp" && e.TargetFile == "src/core/core.ixx");
        Assert.DoesNotContain(snap2.FileEvidences, e => e.SourceFile == "src/y_second.c");

        // 反向模拟 .cpp 改名为 .c 并命中同内容阶段一缓存：不得复用 "cpp" 变体给 .c 注入错误 C++20 边
        RunGit(repo, "mv", "src/b_first.cpp", "src/b_first.c");
        RunGit(repo, "commit", "-qm", "rename cpp back to c");
        var snap3 = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false), ForceRebuild: true));
        Assert.DoesNotContain(snap3.FileEvidences, e => e.SourceFile == "src/b_first.c");
        Assert.Contains(snap3.FileEvidences, e => e.SourceFile == "src/a_first.cpp" && e.TargetFile == "src/core/core.ixx");
    }

    [Fact]
    public void Cpp20Modules_DeepIfNesting_ShouldReuseConditionStringAndBoundEstimatedBytes()
    {
        var sb = new System.Text.StringBuilder();
        for (var d = 0; d < 128; d++)
        {
            sb.Append("#if FEATURE_DEPTH_").Append(d).Append('\n');
        }

        for (var k = 0; k < 256; k++)
        {
            sb.Append("import deep.mod_").Append(k).Append(";\n");
        }

        for (var d = 0; d < 128; d++)
        {
            sb.Append("#endif\n");
        }

        var extractor = new CppIncludeDependencyExtractor();
        var res = extractor.Extract("src/deep.cpp", sb.ToString());
        Assert.Equal(256, res.Declarations.Count);
        Assert.True(res.Declarations.All(d => d.IsConditional && d.ConditionExpression is { Length: <= 240 }));
        // 同条件栈深度下的声明复用同一字符串引用，零重复内存放大
        Assert.True(ReferenceEquals(res.Declarations[0].ConditionExpression, res.Declarations[1].ConditionExpression));
        Assert.True(ReferenceEquals(res.Declarations[0].ConditionExpression, res.Declarations[255].ConditionExpression));
        Assert.InRange(res.EstimatedBytes, 1024, 128 * 1024);
    }

    [Fact]
    public void Cpp20Modules_LineSplicesAndMultilinePreprocessorComments_ShouldBeAccurate()
    {
        var extractor = new CppIncludeDependencyExtractor();

        // 1. // 注释末尾反斜杠续行吞掉 Fake，仅提取 Real（第 3 行）
        var s1 = "// hidden \\\nimport Fake;\nimport Real;\n";
        var r1 = extractor.Extract("src/s1.cpp", s1);
        var d1 = Assert.Single(r1.Declarations);
        Assert.Equal("Real", d1.Specifier);
        Assert.Equal(3, d1.LineNumber);

        // 2. #define 含跨多行 /* ... */ 块注释：不提取 Fake 且正确提取后续第 4 行 Real
        var s2 = "#define X /*\nimport Fake;\n*/\nimport Real;\n";
        var r2 = extractor.Extract("src/s2.cpp", s2);
        var d2 = Assert.Single(r2.Declarations);
        Assert.Equal("Real", d2.Specifier);
        Assert.Equal(4, d2.LineNumber);

        // 3. import 反斜杠续行：正确提取 Real（第 2 行）
        var s3 = "export module M;\nimport \\\n Real;\n";
        var r3 = extractor.Extract("src/s3.ixx", s3);
        Assert.Equal("M", r3.DeclaredCppModule?.ModuleName);
        var d3 = Assert.Single(r3.Declarations);
        Assert.Equal("Real", d3.Specifier);
        Assert.Equal(2, d3.LineNumber);

        // 4. #include 续行与 #ifdef 跨行块注释
        var s4 = "#include \\\n\"cfg.hpp\"\n#ifdef FOO /*\nimport Fake;\n*/\nimport Real2;\n#endif\n";
        var r4 = extractor.Extract("src/s4.cpp", s4);
        Assert.Contains(r4.Declarations, d => d.Kind == DependencyReferenceKind.CppInclude && d.Specifier == "cfg.hpp" && d.LineNumber == 1);
        Assert.Contains(r4.Declarations, d => d.Kind == DependencyReferenceKind.CppModuleImport && d.Specifier == "Real2" && d.LineNumber == 6 && d.IsConditional);
        Assert.DoesNotContain(r4.Declarations, d => d.Specifier == "Fake");
    }

    [Fact]
    public async Task Cpp20Modules_ConditionalModuleDeclarations_ShouldPropagateConditionsAndDetectAmbiguousPartitions()
    {
        var repo = CreateRepo("cpp20-cond-modules");
        WriteRepoFile(repo, "src/multi/part_a.ixx", "export module ModA:Part;\nexport int a() { return 1; }\n");
        WriteRepoFile(repo, "src/multi/part_b.ixx", "export module ModB:Part;\nexport int b() { return 2; }\n");
        WriteRepoFile(repo, "src/multi/owner.ixx", """
            #if USE_A
            export module ModA;
            #else
            export module ModB;
            #endif
            import :Part;
            """);
        WriteRepoFile(repo, "src/multi/only_cond.ixx", """
            #ifdef FEATURE_X
            export module CondMod;
            export int c() { return 3; }
            #endif
            """);
        WriteRepoFile(repo, "src/app/user.cpp", """
            import ModA;
            import ModB;
            import CondMod;
            int main() { return 0; }
            """);
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init conditional modules");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));

        // user.cpp 导入 ModA / ModB 均命中 owner.ixx 且传播目标声明条件
        var toA = Assert.Single(snap.FileEvidences, e =>
            e.SourceFile == "src/app/user.cpp" && e.TargetFile == "src/multi/owner.ixx" && e.RawText.Contains("ModA", StringComparison.Ordinal));
        Assert.True(toA.IsConditional);
        Assert.Contains("#if USE_A", toA.ConditionExpression);

        var toB = Assert.Single(snap.FileEvidences, e =>
            e.SourceFile == "src/app/user.cpp" && e.TargetFile == "src/multi/owner.ixx" && e.RawText.Contains("ModB", StringComparison.Ordinal));
        Assert.True(toB.IsConditional);
        Assert.Contains("#else", toB.ConditionExpression);

        // 单 #ifdef 包裹的 CondMod 同样传播条件到无条件调用侧
        var toCond = Assert.Single(snap.FileEvidences, e =>
            e.SourceFile == "src/app/user.cpp" && e.TargetFile == "src/multi/only_cond.ixx");
        Assert.True(toCond.IsConditional);
        Assert.Contains("#ifdef FEATURE_X", toCond.ConditionExpression);

        // owner.ixx 的 import :Part; 面对 ModA:Part 与 ModB:Part 双候选必须报 Ambiguous，绝不静默选第一个
        var ambPart = Assert.Single(snap.UnresolvedReferences, u =>
            u.SourceFile == "src/multi/owner.ixx" && u.RawText.Contains(":Part", StringComparison.Ordinal));
        Assert.Equal(UnresolvedReason.Ambiguous, ambPart.Reason);
        Assert.True(ambPart.IsConditional);
        Assert.Equal(["src/multi/part_a.ixx", "src/multi/part_b.ixx"], ambPart.Candidates);
    }

    [Fact]
    public async Task CppIncludeAndHeaderUnit_AbsolutePaths_ShouldBeMarkedExternal()
    {
        var repo = CreateRepo("cpp-abs-headers");
        WriteRepoFile(repo, "sdk/x.hpp", "#pragma once\n");
        WriteRepoFile(repo, "src/sdk/x.hpp", "#pragma once\n");
        WriteRepoFile(repo, "src/app.cpp", """
            #include "/sdk/x.hpp"
            import "/sdk/x.hpp";
            #include "C:/sdk/x.hpp"
            import "\\server\\share\\x.hpp";
            int main() { return 0; }
            """);
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init absolute header paths");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));

        Assert.DoesNotContain(snap.FileEvidences, e => e.SourceFile == "src/app.cpp");
        var appUnresolved = snap.UnresolvedReferences.Where(u => u.SourceFile == "src/app.cpp").ToArray();
        Assert.Equal(4, appUnresolved.Length);
        Assert.All(appUnresolved, u => Assert.Equal(UnresolvedReason.External, u.Reason));
    }

    [Fact]
    public void Cpp20Modules_PreprocessorDigitSeparatorsRawStringsAnd8kSpaces_ShouldNotFailOrBlowMemory()
    {
        var extractor = new CppIncludeDependencyExtractor();

        // 1. 预处理行数字分隔符 1'000 不得误开字符字面量屏蔽后续 /* ... */ 块注释
        var s1 = "#define N 1'000 /*\nimport Fake;\n*/\nimport Real;\n";
        var r1 = extractor.Extract("src/pp1.cpp", s1);
        var d1 = Assert.Single(r1.Declarations);
        Assert.Equal("Real", d1.Specifier);
        Assert.Equal(4, d1.LineNumber);

        // 2. 预处理行内多行原始字符串 R"(...)" 不得在换行提前结束 #define 导致误提 Fake
        var s2 = "#define MSG R\"(text\nimport Fake;\n)\"\nimport Real;\n";
        var r2 = extractor.Extract("src/pp2.cpp", s2);
        var d2 = Assert.Single(r2.Declarations);
        Assert.Equal("Real", d2.Specifier);
        Assert.Equal(4, d2.LineNumber);

        // 3. # 后 8,000 空格 + include "x.h" 应 O(n) 正确提取无 O(n^2) 分配放大
        var s3 = "#" + new string(' ', 8000) + "include \"x.h\"\n";
        var r3 = extractor.Extract("src/pp3.cpp", s3);
        var d3 = Assert.Single(r3.Declarations);
        Assert.Equal(DependencyReferenceKind.CppInclude, d3.Kind);
        Assert.Equal("x.h", d3.Specifier);
        Assert.Equal(1, d3.LineNumber);
    }

    [Fact]
    public async Task Cpp20Modules_SingleFileModuleCapExactBoundaryAndMissingPartitionDetailBounds_ShouldHold()
    {
        var extractor = new CppIncludeDependencyExtractor();

        // A. 恰好 8,192 条 import 后跟末尾注释与换行不得误报 BudgetExceeded；第 8,193 条准确触发
        var exactSb = new System.Text.StringBuilder();
        for (var k = 0; k < CppIncludeDependencyExtractor.MaxSingleFileDeclarations; k++)
        {
            exactSb.Append("import m_").Append(k).Append(";\n");
        }
        exactSb.Append("// trailing comment\n\n");

        var exactRes = extractor.Extract("src/exact.cpp", exactSb.ToString());
        Assert.Equal(CppIncludeDependencyExtractor.MaxSingleFileDeclarations, exactRes.Declarations.Count);
        Assert.DoesNotContain(exactRes.Declarations, d => d.UnresolvedHint == UnresolvedReason.BudgetExceeded);

        exactSb.Append("import m_overflow;\n");
        var overRes = extractor.Extract("src/over.cpp", exactSb.ToString());
        Assert.Contains(overRes.Declarations, d => d.UnresolvedHint == UnresolvedReason.BudgetExceeded);

        // B. 超过 64 个条件 export module 触发 BudgetExceeded 并使全仓覆盖率标记 Partial
        var repoCap = CreateRepo("cpp20-module-cap");
        var capSb = new System.Text.StringBuilder();
        for (var k = 0; k < 65; k++)
        {
            capSb.Append("#if F_").Append(k).Append("\nexport module CapMod_").Append(k).Append(";\n#endif\n");
        }
        WriteRepoFile(repoCap, "src/cap.ixx", capSb.ToString());
        RunGit(repoCap, "add", "--", ".");
        RunGit(repoCap, "commit", "-qm", "init 65 conditional modules");

        using var pipelineCap = new DependencyExtractionPipeline(_git);
        var capSnap = await pipelineCap.BuildSnapshotAsync(new ProjectMapBuildRequest(repoCap, new WorkingTreeTarget(false)));
        Assert.Equal(ProjectMapBuildStatus.Partial, capSnap.Coverage.Status);
        Assert.Contains(capSnap.UnresolvedReferences, u => u.Reason == UnresolvedReason.BudgetExceeded);

        // C. 60 个长模块名条件所有者 + 多条未命中 import :MissingPart;，每条 Detail 严格 <= 240 字符且省略其余所有者
        var repoDetail = CreateRepo("cpp20-detail-bounds");
        var detailSb = new System.Text.StringBuilder();
        var longPrefix = new string('L', 90);
        for (var k = 0; k < 60; k++)
        {
            detailSb.Append("#if O_").Append(k).Append("\nexport module ").Append(longPrefix).Append('_').Append(k).Append(";\n#endif\n");
        }
        for (var p = 0; p < 10; p++)
        {
            detailSb.Append("import :MissingPart_").Append(p).Append(";\n");
        }
        WriteRepoFile(repoDetail, "src/many_owners.ixx", detailSb.ToString());
        RunGit(repoDetail, "add", "--", ".");
        RunGit(repoDetail, "commit", "-qm", "init many long owners");

        using var pipelineDetail = new DependencyExtractionPipeline(_git);
        var detailSnap = await pipelineDetail.BuildSnapshotAsync(new ProjectMapBuildRequest(repoDetail, new WorkingTreeTarget(false)));
        var missingParts = detailSnap.UnresolvedReferences.Where(u => u.RawText.Contains(":MissingPart_", StringComparison.Ordinal)).ToArray();
        Assert.Equal(10, missingParts.Length);
        Assert.All(missingParts, u =>
        {
            Assert.NotNull(u.Detail);
            Assert.True(u.Detail!.Length <= 240, $"Detail exceeded 240 chars: {u.Detail.Length}");
        });
    }

    [Fact]
    public async Task Cpp20Modules_AlternativeBranchesHittingSamePartition_ShouldJoinConditionWithOr()
    {
        var repo = CreateRepo("cpp20-or-conditions");
        WriteRepoFile(repo, "src/both.ixx", """
            #if USE_A
            export module A:Part;
            #else
            export module B:Part;
            #endif
            export int v() { return 1; }
            """);
        WriteRepoFile(repo, "src/owner.ixx", """
            #if USE_A
            export module A;
            #else
            export module B;
            #endif
            import :Part;
            """);
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init dual branch same partition");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));

        var edge = Assert.Single(snap.FileEvidences, e =>
            e.SourceFile == "src/owner.ixx" &&
            e.TargetFile == "src/both.ixx" &&
            e.Kind == DependencyReferenceKind.CppModulePartitionImport);
        Assert.True(edge.IsConditional);
        Assert.NotNull(edge.ConditionExpression);
        Assert.Contains("||", edge.ConditionExpression);
        Assert.DoesNotContain("&& #else", edge.ConditionExpression);
    }

    [Fact]
    public async Task Cpp20Modules_OversizedModuleIdentifier_ShouldRejectAtExtractionAndKeepStage2AllocationBounded()
    {
        var hugeName = "M" + new string('x', 390_000);
        var sb = new System.Text.StringBuilder(395_000);
        sb.Append("export module ").Append(hugeName).Append(";\n");
        for (var k = 0; k < 24; k++)
        {
            sb.Append("import :Part_").Append(k).Append(";\n");
        }

        // 1. 提取层：拒绝超长模块名，不产生假截断模块名，触发 BudgetExceeded 且 Coverage == Partial
        var extractor = new CppIncludeDependencyExtractor();
        var raw = extractor.Extract("src/huge.ixx", sb.ToString());
        Assert.Null(raw.DeclaredCppModule);
        Assert.Null(raw.DeclaredCppModules);
        var budgetDecl = Assert.Single(raw.Declarations);
        Assert.Equal(UnresolvedReason.BudgetExceeded, budgetDecl.UnresolvedHint);
        Assert.True(budgetDecl.RawText.Length <= 160);

        var repo = CreateRepo("cpp20-huge-mod");
        WriteRepoFile(repo, "src/huge.ixx", sb.ToString());
        RunGit(repo, "add", "--", ".");
        RunGit(repo, "commit", "-qm", "init huge module identifier");

        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(repo, new WorkingTreeTarget(false)));
        Assert.Equal(ProjectMapBuildStatus.Partial, snap.Coverage.Status);
        Assert.Contains(snap.UnresolvedReferences, u => u.Reason == UnresolvedReason.BudgetExceeded);

        // 2. 阶段二纵深防御：即使合成返回 39 万字符所有者 + 24 次未命中分区导入，绑定分配量也远低于 2 MiB
        var tinyRepo = CreateRepo("cpp20-huge-stage2");
        WriteRepoFile(tinyRepo, "src/a.ixx", "// synth\n");
        RunGit(tinyRepo, "add", "--", ".");
        RunGit(tinyRepo, "commit", "-qm", "init synth");

        var synthDecls = Enumerable.Range(0, 24)
            .Select(k => new RawDependencyDeclaration(
                DependencyReferenceKind.CppModulePartitionImport,
                DependencyLayer.Verified,
                $"import :Part_{k};",
                $"Part_{k}",
                k + 2))
            .ToArray();
        var synthResult = new RawExtractionResult(
            "synth.cpp",
            1,
            synthDecls,
            [],
            EstimatedBytes: 4096,
            DeclaredCppModule: new RawCppModuleDeclaration(hugeName, null, true, 1, "export module M...;"),
            DeclaredCppModules: [new RawCppModuleDeclaration(hugeName, null, true, 1, "export module M...;")]);
        var synthExtractor = new SyntheticResultExtractor(synthResult);
        var commitSha = RunGit(tinyRepo, "rev-parse", "HEAD").Trim();
        using var synthPipeline = new DependencyExtractionPipeline(_git, extractors: [synthExtractor]);

        var request = new ProjectMapBuildRequest(tinyRepo, new SingleCommitTarget(commitSha), ForceRebuild: true);
        _ = await synthPipeline.BuildSnapshotAsync(request);
        var synthSnap = await synthPipeline.BuildSnapshotAsync(request);
        AssertPartitionMisses(synthSnap.UnresolvedReferences);

        // 仅计量同步绑定，避免异步快照构建跨线程或混入其他测试的分配。
        const string path = "src/a.ixx";
        var extracted = new ConcurrentDictionary<string, (IDependencyExtractor Extractor, RawExtractionResult Result)>(
            StringComparer.Ordinal) { [path] = (synthExtractor, synthResult) };
        var paths = new HashSet<string>(StringComparer.Ordinal) { path };
        var pathsByCase = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { [path] = [path] };
        var modules = synthSnap.FileToModuleId;
        _ = DependencyExtractionPipeline.BindSide(extracted, paths, pathsByCase, modules, DiffSide.Right,
            [], false, new(StringComparer.Ordinal), 1, true, false, CancellationToken.None);

        var unresolved = new List<UnresolvedReference>();
        var skipReasons = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var bound = DependencyExtractionPipeline.BindSide(extracted, paths, pathsByCase, modules, DiffSide.Right,
            unresolved, false, skipReasons, 1, true, false, CancellationToken.None);
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();

        AssertPartitionMisses(bound.Unresolved);
        Assert.True(allocAfter - allocBefore < 2 * 1024 * 1024,
            $"Stage-2 binding allocated {(allocAfter - allocBefore) / 1024.0:F1} KiB, expected < 2048 KiB");

        void AssertPartitionMisses(IReadOnlyList<UnresolvedReference> misses)
        {
            Assert.Equal(24, misses.Count);
            Assert.All(misses, u =>
            {
                Assert.Equal(UnresolvedReason.NotFound, u.Reason);
                Assert.NotNull(u.Detail);
                Assert.Contains(hugeName[..32], u.Detail);
                Assert.True(u.Detail.Length <= 240);
            });
        }
    }

    [Fact]
    public async Task UnresolvedCap_ShouldApplyUniformlyToConflictedEntriesAndSyntaxErrors()
    {
        // A. >2,000 条 IsConflicted 索引冲突条目统一受 2,000 上限约束且 Coverage == Partial
        var conflictEntries = Enumerable.Range(0, 2150)
            .Select(i => new ProjectSnapshotFileEntry($"src/c_{i:D4}.cpp", null, IsConflicted: true))
            .ToArray();
        var conflictGit = new SyntheticListGitWrapper(
            _git,
            new ProjectSnapshotFileListResult(
                ProjectSnapshotListStatus.Success,
                conflictEntries,
                conflictEntries.Select(e => e.Path).ToArray(),
                TotalBytesRead: 64 * 1024));

        using var conflictPipeline = new DependencyExtractionPipeline(conflictGit);
        var conflictSnap = await conflictPipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            _tempRoot,
            new WorkingTreeTarget(StagedOnly: true),
            ChangedFiles: []));

        Assert.Equal(ProjectMapBuildStatus.Partial, conflictSnap.Coverage.Status);
        Assert.Equal(2000, conflictSnap.UnresolvedReferences.Count);
        Assert.All(conflictSnap.UnresolvedReferences, u => Assert.Equal(UnresolvedReason.ConflictedIndex, u.Reason));

        // B. >2,000 个 HasSyntaxErrors 文件统一受 2,000 上限约束且 Coverage == Partial
        var syntaxEntries = Enumerable.Range(0, 2100)
            .Select(i => new ProjectSnapshotFileEntry($"src/s_{i:D4}.cpp", "deadbeef00000000000000000000000000000001"))
            .ToArray();
        var syntaxGit = new SyntheticListGitWrapper(
            _git,
            new ProjectSnapshotFileListResult(
                ProjectSnapshotListStatus.Success,
                syntaxEntries,
                [],
                TotalBytesRead: 64 * 1024),
            blobBytes: System.Text.Encoding.UTF8.GetBytes("int broken(\n"));
        var syntaxExtractor = new SyntheticResultExtractor(
            new RawExtractionResult("synth.syntax", 1, [], [], HasSyntaxErrors: true, EstimatedBytes: 128));

        using var syntaxPipeline = new DependencyExtractionPipeline(syntaxGit, extractors: [syntaxExtractor]);
        var syntaxSnap = await syntaxPipeline.BuildSnapshotAsync(new ProjectMapBuildRequest(
            _tempRoot,
            new SingleCommitTarget("headsha"),
            ChangedFiles: []));

        Assert.Equal(ProjectMapBuildStatus.Partial, syntaxSnap.Coverage.Status);
        Assert.Equal(2100, syntaxSnap.Coverage.SyntaxErrorFileCount);
        Assert.Equal(2100, syntaxSnap.Coverage.EligibleFiles);
        Assert.Equal(2000, syntaxSnap.UnresolvedReferences.Count);
        Assert.All(syntaxSnap.UnresolvedReferences, u => Assert.Equal(UnresolvedReason.SyntaxErrorPartial, u.Reason));
    }

    private sealed class SyntheticResultExtractor(RawExtractionResult fixedResult) : IDependencyExtractor
    {
        public string Id => fixedResult.ExtractorId;
        public int RuleVersion => fixedResult.RuleVersion;
        public bool CanExtract(string filePath) => filePath.EndsWith(".ixx", StringComparison.OrdinalIgnoreCase) || filePath.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase);
        public RawExtractionResult Extract(string filePath, string content, CancellationToken ct = default) => fixedResult;
    }

    private sealed class SyntheticListGitWrapper(
        IGitService inner,
        ProjectSnapshotFileListResult headList,
        byte[]? blobBytes = null) : IGitService
    {
        public void SetCustomGitPath(string? gitPath) => inner.SetCustomGitPath(gitPath);
        public Task<bool> IsGitRepositoryAsync(string path, CancellationToken ct = default) => inner.IsGitRepositoryAsync(path, ct);
        public Task<string?> GetRepositoryRootAsync(string path, CancellationToken ct = default) => inner.GetRepositoryRootAsync(path, ct);
        public Task<WorkingTreeStatus> GetWorkingTreeStatusAsync(string repoPath, CancellationToken ct = default) => inner.GetWorkingTreeStatusAsync(repoPath, ct);
        public Task<IReadOnlyList<GitCommit>> GetLogAsync(string repoPath, int skip = 0, int take = 200, string? searchQuery = null, CancellationToken ct = default) => inner.GetLogAsync(repoPath, skip, take, searchQuery, ct);
        public Task<IReadOnlyList<FileChangeItem>> GetCommitFilesAsync(string repoPath, string sha, CancellationToken ct = default) => inner.GetCommitFilesAsync(repoPath, sha, ct);
        public Task<FileDiff> GetFileDiffAsync(string repoPath, ReviewTarget target, FileChangeItem file, bool ignoreWhitespace = false, CancellationToken ct = default) => inner.GetFileDiffAsync(repoPath, target, file, ignoreWhitespace, ct);
        public Task<FilePreview> GetFilePreviewAsync(string repoPath, ReviewTarget target, FileChangeItem file, bool ignoreWhitespace = false, DiffSide? sourceSide = null, CancellationToken ct = default, bool allowDeferredContext = false) => inner.GetFilePreviewAsync(repoPath, target, file, ignoreWhitespace, sourceSide, ct, allowDeferredContext);
        public Task<string> GetFileContentAsync(string repoPath, ReviewTarget target, string filePath, DiffSide side = DiffSide.Right, CancellationToken ct = default) => inner.GetFileContentAsync(repoPath, target, filePath, side, ct);
        public Task<BlameDocument> GetBlameAsync(string repoPath, string? revision, string filePath, CancellationToken ct = default) => inner.GetBlameAsync(repoPath, revision, filePath, ct);
        public Task StageFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default) => inner.StageFileAsync(repoPath, file, ct);
        public Task UnstageFileAsync(string repoPath, string filePath, CancellationToken ct = default) => inner.UnstageFileAsync(repoPath, filePath, ct);
        public Task DiscardFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default) => inner.DiscardFileAsync(repoPath, file, ct);
        public Task StageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.StageHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task UnstageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.UnstageHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task DiscardHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.DiscardHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task CommitAsync(string repoPath, string message, bool amend = false, CancellationToken ct = default) => inner.CommitAsync(repoPath, message, amend, ct);
        public Task<IReadOnlyList<string>> ListRepositoryFilesAsync(string repoPath, string? revision = null, CancellationToken ct = default, bool indexOnly = false) => inner.ListRepositoryFilesAsync(repoPath, revision, ct, indexOnly);
        public Task<IReadOnlyList<TextSearchMatch>> SearchTextAsync(string repoPath, string query, string? revision = null, int maxResults = 100, CancellationToken ct = default, bool indexOnly = false) => inner.SearchTextAsync(repoPath, query, revision, maxResults, ct, indexOnly);
        public Task<IReadOnlyList<FileChangeItem>> GetTargetFilesAsync(string repoPath, ReviewTarget target, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<FileChangeItem>>([]);
        public Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repoPath, CancellationToken ct = default) => inner.GetBranchesAsync(repoPath, ct);
        public Task SwitchBranchAsync(string repoPath, string branchName, CancellationToken ct = default) => inner.SwitchBranchAsync(repoPath, branchName, ct);
        public Task<IReadOnlyList<GitStash>> GetStashesAsync(string repoPath, CancellationToken ct = default) => inner.GetStashesAsync(repoPath, ct);
        public Task CreateStashAsync(string repoPath, string? message = null, bool includeUntracked = true, CancellationToken ct = default) => inner.CreateStashAsync(repoPath, message, includeUntracked, ct);
        public Task ApplyStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.ApplyStashAsync(repoPath, stash, ct);
        public Task PopStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.PopStashAsync(repoPath, stash, ct);
        public Task DropStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.DropStashAsync(repoPath, stash, ct);
        public Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(string repoPath, FileDiff diff, CancellationToken ct = default) => inner.GetSubmoduleDiffSummaryAsync(repoPath, diff, ct);
        public Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(string repoPath, ReviewTarget target, FileChangeItem file, CancellationToken ct = default) => inner.GetSubmoduleDiffSummaryAsync(repoPath, target, file, ct);
        public Task<ReviewTarget> GetLookupTargetAsync(string repoPath, ReviewTarget target, DiffSide side, CancellationToken ct = default) => inner.GetLookupTargetAsync(repoPath, target, side, ct);

        public Task<ProjectMapSnapshotKey?> ResolveProjectMapSnapshotKeyAsync(string repoPath, ReviewTarget target, long workingTreeGeneration = 0, CancellationToken ct = default) =>
            Task.FromResult<ProjectMapSnapshotKey?>(new ProjectMapSnapshotKey(
                repoPath,
                target.TargetKey,
                ProjectMapSnapshotSideKind.Empty,
                null,
                target is SingleCommitTarget ? ProjectMapSnapshotSideKind.Commit : ProjectMapSnapshotSideKind.Index,
                target is SingleCommitTarget s ? s.Sha : null,
                workingTreeGeneration));

        public Task<ProjectSnapshotFileListResult> ListSnapshotFilesAsync(string repoPath, ProjectMapSnapshotSideKind sideKind, string? revision, int maxEntries = 50000, long maxBytes = 8388608, CancellationToken ct = default) =>
            Task.FromResult(headList);

        public Task<IReadOnlyDictionary<string, byte[]>> ReadBlobsBatchAsync(string repoPath, IReadOnlyList<string> objectIds, int maxFileBytes = 524288, long maxTotalBytes = 67108864, CancellationToken ct = default)
        {
            var dict = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var payload = blobBytes ?? [];
            foreach (var oid in objectIds) dict[oid] = payload;
            return Task.FromResult<IReadOnlyDictionary<string, byte[]>>(dict);
        }
    }

    private sealed class CountingExtractorWrapper(IDependencyExtractor inner) : IDependencyExtractor
    {
        private int _extractCalls;
        public int ExtractCalls => Volatile.Read(ref _extractCalls);
        public string Id => inner.Id;
        public int RuleVersion => inner.RuleVersion;
        public bool CanExtract(string filePath) => inner.CanExtract(filePath);
        public string GetCacheVariant(string filePath) => inner.GetCacheVariant(filePath);
        public RawExtractionResult Extract(string filePath, string content, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _extractCalls);
            return inner.Extract(filePath, content, ct);
        }
    }

    private sealed class BaseFailureGitWrapper(IGitService inner) : IGitService
    {
        public void SetCustomGitPath(string? gitPath) => inner.SetCustomGitPath(gitPath);
        public Task<bool> IsGitRepositoryAsync(string path, CancellationToken ct = default) => inner.IsGitRepositoryAsync(path, ct);
        public Task<string?> GetRepositoryRootAsync(string path, CancellationToken ct = default) => inner.GetRepositoryRootAsync(path, ct);
        public Task<WorkingTreeStatus> GetWorkingTreeStatusAsync(string repoPath, CancellationToken ct = default) => inner.GetWorkingTreeStatusAsync(repoPath, ct);
        public Task<IReadOnlyList<GitCommit>> GetLogAsync(string repoPath, int skip = 0, int take = 200, string? searchQuery = null, CancellationToken ct = default) => inner.GetLogAsync(repoPath, skip, take, searchQuery, ct);
        public Task<IReadOnlyList<FileChangeItem>> GetCommitFilesAsync(string repoPath, string sha, CancellationToken ct = default) => inner.GetCommitFilesAsync(repoPath, sha, ct);
        public Task<FileDiff> GetFileDiffAsync(string repoPath, ReviewTarget target, FileChangeItem file, bool ignoreWhitespace = false, CancellationToken ct = default) => inner.GetFileDiffAsync(repoPath, target, file, ignoreWhitespace, ct);
        public Task<FilePreview> GetFilePreviewAsync(string repoPath, ReviewTarget target, FileChangeItem file, bool ignoreWhitespace = false, DiffSide? sourceSide = null, CancellationToken ct = default, bool allowDeferredContext = false) => inner.GetFilePreviewAsync(repoPath, target, file, ignoreWhitespace, sourceSide, ct, allowDeferredContext);
        public Task<string> GetFileContentAsync(string repoPath, ReviewTarget target, string filePath, DiffSide side = DiffSide.Right, CancellationToken ct = default) => inner.GetFileContentAsync(repoPath, target, filePath, side, ct);
        public Task<BlameDocument> GetBlameAsync(string repoPath, string? revision, string filePath, CancellationToken ct = default) => inner.GetBlameAsync(repoPath, revision, filePath, ct);
        public Task StageFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default) => inner.StageFileAsync(repoPath, file, ct);
        public Task UnstageFileAsync(string repoPath, string filePath, CancellationToken ct = default) => inner.UnstageFileAsync(repoPath, filePath, ct);
        public Task DiscardFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default) => inner.DiscardFileAsync(repoPath, file, ct);
        public Task StageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.StageHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task UnstageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.UnstageHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task DiscardHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.DiscardHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task CommitAsync(string repoPath, string message, bool amend = false, CancellationToken ct = default) => inner.CommitAsync(repoPath, message, amend, ct);
        public Task<IReadOnlyList<string>> ListRepositoryFilesAsync(string repoPath, string? revision = null, CancellationToken ct = default, bool indexOnly = false) => inner.ListRepositoryFilesAsync(repoPath, revision, ct, indexOnly);
        public Task<IReadOnlyList<TextSearchMatch>> SearchTextAsync(string repoPath, string query, string? revision = null, int maxResults = 100, CancellationToken ct = default, bool indexOnly = false) => inner.SearchTextAsync(repoPath, query, revision, maxResults, ct, indexOnly);
        public Task<IReadOnlyList<FileChangeItem>> GetTargetFilesAsync(string repoPath, ReviewTarget target, CancellationToken ct = default) => inner.GetTargetFilesAsync(repoPath, target, ct);
        public Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repoPath, CancellationToken ct = default) => inner.GetBranchesAsync(repoPath, ct);
        public Task SwitchBranchAsync(string repoPath, string branchName, CancellationToken ct = default) => inner.SwitchBranchAsync(repoPath, branchName, ct);
        public Task<IReadOnlyList<GitStash>> GetStashesAsync(string repoPath, CancellationToken ct = default) => inner.GetStashesAsync(repoPath, ct);
        public Task CreateStashAsync(string repoPath, string? message = null, bool includeUntracked = true, CancellationToken ct = default) => inner.CreateStashAsync(repoPath, message, includeUntracked, ct);
        public Task ApplyStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.ApplyStashAsync(repoPath, stash, ct);
        public Task PopStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.PopStashAsync(repoPath, stash, ct);
        public Task DropStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.DropStashAsync(repoPath, stash, ct);
        public Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(string repoPath, FileDiff diff, CancellationToken ct = default) => inner.GetSubmoduleDiffSummaryAsync(repoPath, diff, ct);
        public Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(string repoPath, ReviewTarget target, FileChangeItem file, CancellationToken ct = default) => inner.GetSubmoduleDiffSummaryAsync(repoPath, target, file, ct);
        public Task<ReviewTarget> GetLookupTargetAsync(string repoPath, ReviewTarget target, DiffSide side, CancellationToken ct = default) => inner.GetLookupTargetAsync(repoPath, target, side, ct);
        public Task<ProjectMapSnapshotKey?> ResolveProjectMapSnapshotKeyAsync(string repoPath, ReviewTarget target, long workingTreeGeneration = 0, CancellationToken ct = default) => inner.ResolveProjectMapSnapshotKeyAsync(repoPath, target, workingTreeGeneration, ct);
        public Task<IReadOnlyDictionary<string, byte[]>> ReadBlobsBatchAsync(string repoPath, IReadOnlyList<string> objectIds, int maxFileBytes = 524288, long maxTotalBytes = 67108864, CancellationToken ct = default) => inner.ReadBlobsBatchAsync(repoPath, objectIds, maxFileBytes, maxTotalBytes, ct);

        public Task<ProjectSnapshotFileListResult> ListSnapshotFilesAsync(string repoPath, ProjectMapSnapshotSideKind sideKind, string? revision, int maxEntries = 50000, long maxBytes = 8388608, CancellationToken ct = default)
        {
            if (sideKind == ProjectMapSnapshotSideKind.Index)
            {
                return Task.FromResult(new ProjectSnapshotFileListResult(ProjectSnapshotListStatus.Failed, [], [], 0, "simulated base index failure"));
            }

            return inner.ListSnapshotFilesAsync(repoPath, sideKind, revision, maxEntries, maxBytes, ct);
        }
    }

    private sealed class CountingGitWrapper(IGitService inner) : IGitService
    {
        public int ListSnapshotCalls { get; private set; }
        public int ReadBlobsBatchCalls { get; private set; }

        public void SetCustomGitPath(string? gitPath) => inner.SetCustomGitPath(gitPath);
        public Task<bool> IsGitRepositoryAsync(string path, CancellationToken ct = default) => inner.IsGitRepositoryAsync(path, ct);
        public Task<string?> GetRepositoryRootAsync(string path, CancellationToken ct = default) => inner.GetRepositoryRootAsync(path, ct);
        public Task<WorkingTreeStatus> GetWorkingTreeStatusAsync(string repoPath, CancellationToken ct = default) => inner.GetWorkingTreeStatusAsync(repoPath, ct);
        public Task<IReadOnlyList<GitCommit>> GetLogAsync(string repoPath, int skip = 0, int take = 200, string? searchQuery = null, CancellationToken ct = default) => inner.GetLogAsync(repoPath, skip, take, searchQuery, ct);
        public Task<IReadOnlyList<FileChangeItem>> GetCommitFilesAsync(string repoPath, string sha, CancellationToken ct = default) => inner.GetCommitFilesAsync(repoPath, sha, ct);
        public Task<FileDiff> GetFileDiffAsync(string repoPath, ReviewTarget target, FileChangeItem file, bool ignoreWhitespace = false, CancellationToken ct = default) => inner.GetFileDiffAsync(repoPath, target, file, ignoreWhitespace, ct);
        public Task<FilePreview> GetFilePreviewAsync(string repoPath, ReviewTarget target, FileChangeItem file, bool ignoreWhitespace = false, DiffSide? sourceSide = null, CancellationToken ct = default, bool allowDeferredContext = false) => inner.GetFilePreviewAsync(repoPath, target, file, ignoreWhitespace, sourceSide, ct, allowDeferredContext);
        public Task<string> GetFileContentAsync(string repoPath, ReviewTarget target, string filePath, DiffSide side = DiffSide.Right, CancellationToken ct = default) => inner.GetFileContentAsync(repoPath, target, filePath, side, ct);
        public Task<BlameDocument> GetBlameAsync(string repoPath, string? revision, string filePath, CancellationToken ct = default) => inner.GetBlameAsync(repoPath, revision, filePath, ct);
        public Task StageFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default) => inner.StageFileAsync(repoPath, file, ct);
        public Task UnstageFileAsync(string repoPath, string filePath, CancellationToken ct = default) => inner.UnstageFileAsync(repoPath, filePath, ct);
        public Task DiscardFileAsync(string repoPath, FileChangeItem file, CancellationToken ct = default) => inner.DiscardFileAsync(repoPath, file, ct);
        public Task StageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.StageHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task UnstageHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.UnstageHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task DiscardHunkAsync(string repoPath, FileDiff fileDiff, DiffHunk hunk, CancellationToken ct = default) => inner.DiscardHunkAsync(repoPath, fileDiff, hunk, ct);
        public Task CommitAsync(string repoPath, string message, bool amend = false, CancellationToken ct = default) => inner.CommitAsync(repoPath, message, amend, ct);
        public Task<IReadOnlyList<string>> ListRepositoryFilesAsync(string repoPath, string? revision = null, CancellationToken ct = default, bool indexOnly = false) => inner.ListRepositoryFilesAsync(repoPath, revision, ct, indexOnly);
        public Task<IReadOnlyList<TextSearchMatch>> SearchTextAsync(string repoPath, string query, string? revision = null, int maxResults = 100, CancellationToken ct = default, bool indexOnly = false) => inner.SearchTextAsync(repoPath, query, revision, maxResults, ct, indexOnly);
        public Task<IReadOnlyList<FileChangeItem>> GetTargetFilesAsync(string repoPath, ReviewTarget target, CancellationToken ct = default) => inner.GetTargetFilesAsync(repoPath, target, ct);
        public Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repoPath, CancellationToken ct = default) => inner.GetBranchesAsync(repoPath, ct);
        public Task SwitchBranchAsync(string repoPath, string branchName, CancellationToken ct = default) => inner.SwitchBranchAsync(repoPath, branchName, ct);
        public Task<IReadOnlyList<GitStash>> GetStashesAsync(string repoPath, CancellationToken ct = default) => inner.GetStashesAsync(repoPath, ct);
        public Task CreateStashAsync(string repoPath, string? message = null, bool includeUntracked = true, CancellationToken ct = default) => inner.CreateStashAsync(repoPath, message, includeUntracked, ct);
        public Task ApplyStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.ApplyStashAsync(repoPath, stash, ct);
        public Task PopStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.PopStashAsync(repoPath, stash, ct);
        public Task DropStashAsync(string repoPath, GitStash stash, CancellationToken ct = default) => inner.DropStashAsync(repoPath, stash, ct);
        public Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(string repoPath, FileDiff diff, CancellationToken ct = default) => inner.GetSubmoduleDiffSummaryAsync(repoPath, diff, ct);
        public Task<SubmoduleDiffSummary?> GetSubmoduleDiffSummaryAsync(string repoPath, ReviewTarget target, FileChangeItem file, CancellationToken ct = default) => inner.GetSubmoduleDiffSummaryAsync(repoPath, target, file, ct);
        public Task<ReviewTarget> GetLookupTargetAsync(string repoPath, ReviewTarget target, DiffSide side, CancellationToken ct = default) => inner.GetLookupTargetAsync(repoPath, target, side, ct);
        public Task<ProjectMapSnapshotKey?> ResolveProjectMapSnapshotKeyAsync(string repoPath, ReviewTarget target, long workingTreeGeneration = 0, CancellationToken ct = default) => inner.ResolveProjectMapSnapshotKeyAsync(repoPath, target, workingTreeGeneration, ct);

        public Task<ProjectSnapshotFileListResult> ListSnapshotFilesAsync(string repoPath, ProjectMapSnapshotSideKind sideKind, string? revision, int maxEntries = 50000, long maxBytes = 8388608, CancellationToken ct = default)
        {
            ListSnapshotCalls++;
            return inner.ListSnapshotFilesAsync(repoPath, sideKind, revision, maxEntries, maxBytes, ct);
        }

        public Task<IReadOnlyDictionary<string, byte[]>> ReadBlobsBatchAsync(string repoPath, IReadOnlyList<string> objectIds, int maxFileBytes = 524288, long maxTotalBytes = 67108864, CancellationToken ct = default)
        {
            ReadBlobsBatchCalls++;
            return inner.ReadBlobsBatchAsync(repoPath, objectIds, maxFileBytes, maxTotalBytes, ct);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            foreach (var f in Directory.EnumerateFiles(_tempRoot, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SignalScopeAndManifestLinesAreSnapshotBound()
    {
        var repo = CreateRepo("signals");
        Directory.CreateDirectory(Path.Combine(repo,"tests"));
        File.WriteAllText(Path.Combine(repo,"package.json"),"{\n \"name\":\"中文\",\n \"bin\":\"./cli.js\"\n}");
        File.WriteAllText(Path.Combine(repo,"cli.js"),"console.log(1);");
        File.WriteAllText(Path.Combine(repo,"tests","test.ts"),"new Worker('x');");
        using var pipeline = new DependencyExtractionPipeline(_git);
        var request = new ProjectMapBuildRequest(repo,new WorkingTreeTarget());
        var snapshot = await pipeline.BuildSnapshotAsync(request);
        Assert.Equal(1,snapshot.Signals!.Excluded);
        Assert.Contains(snapshot.Signals.Get(new SignalSubject(ProjectMapNodeKind.File,"cli.js")).Evidence,e => e.Line == 3);
        var full = await pipeline.BuildSnapshotAsync(request with { IncludeAllSignals = true });
        Assert.Equal(0,full.Signals!.Excluded);
        Assert.Equal(SignalKind.Risk,full.Signals.Get(new SignalSubject(ProjectMapNodeKind.File,"tests/test.ts")).Icons);
    }

    [Fact]
    public async Task DuplicateImportsCountOnceAndAggregate()
    {
        var repo = CreateRepo("signal-links");
        Directory.CreateDirectory(Path.Combine(repo,"lib"));
        File.WriteAllText(Path.Combine(repo,"lib","core.ts"),"export const x = 1; new Worker('worker');");
        foreach (var file in new[] { "a","b","c" })
            File.WriteAllText(Path.Combine(repo,file+".ts"),"import './lib/core'; import './lib/core';");
        using var pipeline = new DependencyExtractionPipeline(_git);
        var snap = await pipeline.BuildSnapshotAsync(new(repo,new WorkingTreeTarget()));
        var index = ProjectSignalProjection.WithMarks(snap,snap.Signals!,[]);
        var fileSignals = index.Get(new SignalSubject(ProjectMapNodeKind.File,"lib/core.ts"));
        Assert.Equal(3,fileSignals.Evidence.Count(e => e.Kind == SignalKind.Hub));
        var folder = index.Get(new SignalSubject(ProjectMapNodeKind.Directory,"lib"));
        Assert.Equal(1,folder.Affected);
        Assert.True(folder.Matches.HasFlag(SignalKind.Risk));
    }

    private static DependencyEdge CycleEdge(string a, string b) =>
        new($"{a}>{b}", a, b, DependencyLayer.Verified, DependencyDiffKind.Unchanged, 1, 0, 0, false, []);

    private static ProjectMapNode CycleNode(string id) =>
        new(id, $"src/{id}", id, ProjectMapNodeKind.Module, 1, "C#", 0, 0, FileChangeStatus.Unchanged);

    [Fact]
    public void CyclesMatchLayoutAndResolveTiesByTargetThenEdgeId()
    {
        var nodes = "ABCDEFG".Select(ch => CycleNode(ch.ToString())).ToArray();
        nodes[2] = nodes[2] with { DisplayName = "B" };
        var ab = CycleEdge("A","B");
        DependencyEdge[] edges = [CycleEdge("A","C"), CycleEdge("C","A"), ab, ab,
            ab with { Id = "0", DiffKind = DependencyDiffKind.Removed }, CycleEdge("B","A"),
            CycleEdge("C","D"), CycleEdge("D","E"), CycleEdge("E","F"), CycleEdge("F","D"),
            CycleEdge("G","G"), CycleEdge("F","G"), CycleEdge("G","A") with { Layer = DependencyLayer.Candidate }];
        var index = new ProjectMapCycleDetails(nodes, edges.Reverse().ToArray());
        foreach (var item in ProjectMapLayoutEngine.ComputeLayout(nodes, edges).Nodes)
        {
            Assert.Equal(item.IsInCycle, index.IsInCycle(item.Node.Id));
            Assert.Equal(item.SccId, index.Component(item.Node.Id));
        }
        Assert.Equal(["A","B","C"], index.Members("A").Select(n => n.Id));
        Assert.Contains("src/C", index.Label("C"));
        Assert.Equal(5, index.Edges("A").Count);
        Assert.Equal(["0","B>A"], index.ShortestCycle("A").Select(e => e.Id));
        Assert.Equal(["D>E","E>F","F>D"], index.ShortestCycle("D").Select(e => e.Id));
        Assert.Empty(index.ShortestCycle("G"));
    }

    [Fact]
    public void LargeCycleIsStackSafeAndCancellable()
    {
        const int count = 20000;
        var nodes = Enumerable.Range(0, count).Select(i => CycleNode(i.ToString())).ToArray();
        var edges = Enumerable.Range(0, count).Select(i => CycleEdge(nodes[i].Id, nodes[(i+1)%count].Id)).ToArray();
        var index = new ProjectMapCycleDetails(nodes, edges);
        Assert.Equal(count, index.ShortestCycle("0").Count);
        Assert.Throws<OperationCanceledException>(() => new ProjectMapCycleDetails(nodes, edges, new CancellationToken(true)));
    }

    [Fact]
    public async Task PythonFactsRespectScopeAndCacheWithoutDeclarations()
    {
        var repo = CreateRepo("pyfacts");
        Directory.CreateDirectory(Path.Combine(repo, "tests"));
        File.WriteAllText(Path.Combine(repo, "main.py"), "import os\nif __name__ == '__main__': os.close(1)\ndef f(x):\n" +
            string.Concat(Enumerable.Repeat("    if x: pass\n", 29)));
        File.WriteAllText(Path.Combine(repo, "tests", "sample.py"), "threading.Lock()");
        using var pipeline = new DependencyExtractionPipeline(_git, new ProjectMapBudgets(MaxDeclarations: 0));
        var request = new ProjectMapBuildRequest(repo, new WorkingTreeTarget(), ForceRebuild: true);
        var snapshot = await pipeline.BuildSnapshotAsync(request);
        Assert.Empty(snapshot.Edges);
        Assert.Empty(snapshot.FileEvidences);
        Assert.Equal(0, snapshot.Coverage.CollectedDeclarations);
        Assert.Equal(SignalKind.Entry | SignalKind.Risk | SignalKind.Complexity,
            snapshot.Signals!.Get(new SignalSubject(ProjectMapNodeKind.File, "main.py")).Icons);
        var test = new SignalSubject(ProjectMapNodeKind.File, "tests/sample.py");
        Assert.Empty(snapshot.Signals.Get(test).Evidence);
        Assert.Equal(1, snapshot.Coverage.EligibleFiles);
        var hits = Intelligence.Signals.SignalDiagnostics.Hits;
        var full = await pipeline.BuildSnapshotAsync(request with { IncludeAllSignals = true });
        Assert.True(Intelligence.Signals.SignalDiagnostics.Hits > hits);
        Assert.Equal(SignalKind.Risk, full.Signals!.Get(test).Icons);
        Assert.Equal(2, full.Coverage.EligibleFiles);

        RunGit(repo, "add", "--", "main.py");
        var staged = request with { Target = new WorkingTreeTarget(true) };
        var cold = await pipeline.BuildSnapshotAsync(staged);
        Assert.Empty(cold.Edges);
        Assert.True(cold.Coverage.TotalBytesRead > 0);
        var hot = await pipeline.BuildSnapshotAsync(staged);
        Assert.Equal(0, hot.Coverage.TotalBytesRead);
        Assert.Equal(hot.Coverage.ScannedFiles, hot.Coverage.EligibleFiles);
        Assert.Equal(0, hot.Coverage.CollectedDeclarations);
        Assert.Equal(cold.Signals!.Nodes.Count, hot.Signals!.Nodes.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdenticalPythonFilesShareOneColdAnalysis(bool staged)
    {
        var repo = CreateRepo("python-duplicates");
        var paths = Enumerable.Range(0, 24).Select(n => $"pkg{n}/__init__.py").ToArray();
        var source = string.Concat(Enumerable.Repeat("x = 1\n", 1000)) + "threading.Lock()\n";
        foreach (var path in paths) WriteRepoFile(repo, path, source);
        if (staged) RunGit(repo, "add", "--", ".");
        using var pipeline = new DependencyExtractionPipeline(_git);
        var reads = Intelligence.Signals.SignalDiagnostics.Reads;
        var parses = Intelligence.Signals.SignalDiagnostics.Parses;
        var snapshot = await pipeline.BuildSnapshotAsync(new(repo, new WorkingTreeTarget(staged)));
        Assert.Equal(1, Intelligence.Signals.SignalDiagnostics.Reads - reads);
        Assert.Equal(1, Intelligence.Signals.SignalDiagnostics.Parses - parses);
        foreach (var path in paths)
        {
            var signals = snapshot.Signals!.Get(new SignalSubject(ProjectMapNodeKind.File, path));
            Assert.Equal(SignalKind.Risk, signals.Icons);
            Assert.Equal(path, Assert.Single(signals.Evidence).Path);
        }
    }

    [Theory]
    [InlineData("class 中文 { int[] a = []; int[] F() => []; }", false)]
    [InlineData("class C { int[] a = []; int x = ; }", true)]
    [InlineData("class C { int[] a = []; int x = 1 }", true)]
    public void EmptyCollectionOnlyIgnoresTheKnownParserRecovery(string source, bool partialExpected)
    {
        var extractor = new CSharpUsingCandidateExtractor();
        var result = extractor.ExtractWithFacts("C.cs", source, out var facts, default);
        Assert.Equal(partialExpected, result.HasSyntaxErrors);
        Assert.Equal(partialExpected, facts.Partial);
        Assert.Equal(partialExpected, Intelligence.Signals.SyntaxSignalWalker.Analyze("C.cs", source).Partial);
    }

    [Fact]
    public async Task UsingNotesDoNotReduceCoverageOrInvalidateWarmCaches()
    {
        var repo = CreateRepo("using-notes");
        WriteRepoFile(repo, "Example.cs", """
            global using System;
            using static System.Math;
            using Alias = System.Text;
            #if DEBUG
            using System.IO;
            #endif
            class Example { int[] Values = []; }
            """);
        WriteRepoFile(repo, "README.md", "Example");
        WriteRepoFile(repo, "Example.csproj", "<Project />");
        RunGit(repo, "add", ".");
        using var pipeline = new DependencyExtractionPipeline(_git);
        var request = new ProjectMapBuildRequest(repo, new WorkingTreeTarget(), ForceRebuild: true);
        var first = await pipeline.BuildSnapshotAsync(request);
        Assert.Equal(3, first.Coverage.TotalFiles);
        Assert.Equal(2, first.Coverage.EligibleFiles);
        Assert.Equal(2, first.Coverage.ScannedFiles);
        Assert.Equal(0, first.Coverage.SyntaxErrorFileCount);
        Assert.Equal(ProjectMapBuildStatus.Complete, first.Coverage.Status);
        Assert.False(first.Coverage.HasPendingInRepoUnresolved);
        Assert.False(first.Signals!.Partial);
        Assert.Equal(4, first.UnresolvedReferences.Count);
        Assert.All(first.UnresolvedReferences, u =>
        {
            Assert.Equal(DependencyReferenceKind.CSharpUsingCandidate, u.ReferenceKind);
            Assert.Equal(UnresolvedReason.ConditionalOrVariable, u.Reason);
            Assert.False(u.IsPendingInRepo);
        });
        var hits = Intelligence.Signals.SignalDiagnostics.Hits;
        var warm = await pipeline.BuildSnapshotAsync(request);
        Assert.True(Intelligence.Signals.SignalDiagnostics.Hits > hits);
        Assert.False(warm.Signals!.Partial);

        WriteRepoFile(repo, "Example.csproj", "<Project><ItemGroup><ProjectReference Include='$(Other)' /></ItemGroup></Project>");
        WriteRepoFile(repo, "Example.cs", "class Example { int[] a = []; int x = ; }");
        var broken = await pipeline.BuildSnapshotAsync(request);
        Assert.Contains(broken.UnresolvedReferences, u => u.ReferenceKind == DependencyReferenceKind.ProjectReference &&
            u.Reason == UnresolvedReason.ConditionalOrVariable && u.IsPendingInRepo);
        Assert.True(broken.Signals!.Partial);
        Assert.Equal(1, broken.Coverage.SyntaxErrorFileCount);
        Assert.Contains(broken.UnresolvedReferences, u => u.Reason == UnresolvedReason.SyntaxErrorPartial);
        var summary = MapCoverageSummary.Format(broken.Coverage);
        Assert.Contains("2 / 2", summary);
        Assert.Contains(Core.Localization.AppLocalization.Format("Map_SyntaxCount", 1), summary);
    }

    [Fact]
    public void CoverageSummaryGroupsLimitsAndHandlesUnknownFileCounts()
    {
        var report = new MapCoverageReport(ProjectMapBuildStatus.Partial, 3, null, 3, 100, 2, false, false,
            ["Head snapshot path limit reached", "Base snapshot enumeration failed: error", "Unmerged index entries.",
             "Read byte budget reached", "Skipped file over 512 KiB: a.cs", "Skipped file over 512 KiB: b.cs"]);
        var text = MapCoverageSummary.Format(report);
        foreach (var key in new[] { "Map_TotalUnknown", "Map_PathLimit", "Map_BaseFailed", "Map_Conflict", "Map_ReadLimit", "Map_ReadFailed" })
        {
            var label = Core.Localization.AppLocalization.GetString(key);
            Assert.Contains(label, text);
            Assert.Equal(text.IndexOf(label, StringComparison.Ordinal), text.LastIndexOf(label, StringComparison.Ordinal));
        }
        Assert.Contains("3 / 4", MapCoverageSummary.Format(report with { TotalFiles = 4 }));
    }

    [Theory]
    [InlineData("Sample.cs", "class C {\n int[] a = [];\n int x = ;\n int y = ;\n}", 3)]
    [InlineData("sample.js", "const a = 1;\nconst b = 2;\nconst c = ;\nconst d = ;", 3)]
    [InlineData("sample.ts", "const a: number = 1;\nconst b: number = ;", 2)]
    [InlineData("Sample.csproj", "<Project>\n<ItemGroup>\n</Project>", 3)]
    [InlineData("package.json", "{\n  \"name\": \"hello\",\n  \"bad\": ]\n}", 3)]
    public async Task SyntaxDetailsPointToFirstRealError(string path, string content, int expected)
    {
        var repo = CreateRepo("first-error");
        WriteRepoFile(repo, path, content);
        using var pipeline = new DependencyExtractionPipeline(_git);
        var request = new ProjectMapBuildRequest(repo, new WorkingTreeTarget(), ForceRebuild: true);
        for (var pass = 0; pass < 2; pass++)
        {
            var snapshot = await pipeline.BuildSnapshotAsync(request);
            var error = Assert.Single(snapshot.UnresolvedReferences, item => item.Reason == UnresolvedReason.SyntaxErrorPartial);
            Assert.Equal(expected, error.LineNumber);
            Assert.Equal(path, error.SourceFile);
        }
    }
}
