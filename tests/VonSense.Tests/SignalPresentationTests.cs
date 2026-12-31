using VonSense.Core.Helpers;
using VonSense.Core.Models;
using VonSense.Intelligence.Signals;
using Xunit;

namespace VonSense.Tests;

public sealed class SignalPresentationTests
{
    [Theory]
    [InlineData(ProjectMapNodeKind.File, 4, 118, 7)]
    [InlineData(ProjectMapNodeKind.Directory, 3, 121, 14)]
    [InlineData(ProjectMapNodeKind.Module, 3, 124, 11)]
    public void Slots(ProjectMapNodeKind kind, int count, int x, int y)
    {
        Assert.Equal(x, SignalBadgeLayout.Left(kind, count));
        Assert.Equal(y, SignalBadgeLayout.Top(kind));
    }

    [Fact]
    public void BusinessOverridesSuppression()
    {
        var n = NodeSignals.Empty with { Automatic = true, Mark = new(new(ProjectMapNodeKind.File, "P.cs"), ManualRole.Business, true) };
        Assert.True(n.IsEntry);
        Assert.False((n with { Mark = n.Mark with { Role = ManualRole.None } }).IsEntry);
    }

    [Fact]
    public void SummaryFlagIsIndependentFromComplexityAndRisk()
    {
        Assert.Equal(0, (int)(SignalKind.Summary & SignalKind.Complexity));
        Assert.Equal(0, (int)(SignalKind.Summary & SignalKind.Risk));
        Assert.Equal(SignalKind.Complexity | SignalKind.Risk, ProjectSignalProjection.SummarySources);
    }

    [Fact]
    public void ContainerAggregation_DoesNotPolluteEvidenceOrDoubleCountOrAliasSummary()
    {
        var files = new ProjectSnapshotFileEntry[]
        {
            new("src/App/App.csproj", null),
            new("src/App/sub/deep/complex.cpp", null),
            new("src/App/sub/deep/helper.cpp", null),
            new("src/App/sub/other/hub_dir.cpp", null),
            new("src/App/sub/other/hub_dir2.cpp", null),
            new("src/App/caller1.cpp", null),
            new("src/App/caller2.cpp", null),
            new("vendor/Ext/Ext.csproj", null),
            new("vendor/Ext/ext.cs", null)
        };
        var partition = ProjectMapGraphBuilder.BuildModulePartition(
            files,
            new Dictionary<string, FileChangeItem>(),
            new Dictionary<string, bool>());
        var coverage = new MapCoverageReport(ProjectMapBuildStatus.Complete, files.Length, files.Length, files.Length, 1024, 0, true, true, [], null, false);
        var snapshot = new ProjectMapSnapshot(null, new WorkingTreeTarget(false), coverage, files, [],
            new Dictionary<string, FileChangeItem>(), new Dictionary<string, bool>(),
            partition.Modules, partition.FileToModuleId, [], [], []);

        var appModId = partition.FileToModuleId["src/App/App.csproj"];
        var vendorModId = partition.FileToModuleId["vendor/Ext/Ext.csproj"];

        var facts = new Dictionary<string, ContentFacts>(StringComparer.Ordinal)
        {
            ["src/App/sub/deep/complex.cpp"] = new([
                new(SignalKind.Complexity, "src/App/sub/deep/complex.cpp", 10, "Complexity", End: 80, Score: 35, Strong: true),
                new(SignalKind.Entry, "src/App/sub/deep/complex.cpp", 1, "Auto", Detail: "function_definition", Strong: true)
            ]),
            ["src/App/sub/deep/helper.cpp"] = new([
                new(SignalKind.Complexity, "src/App/sub/deep/helper.cpp", 5, "Complexity", End: 25, Score: 22, Strong: false)
            ])
        };

        var headEdges = new DependencyEvidence[]
        {
            // Two external callers into src/App/sub/other make sub/other a Directory Hub
            new("src/App/caller1.cpp", "src/App/sub/other/hub_dir.cpp", appModId, appModId, 1, "#include", DiffSide.Right, DependencyReferenceKind.CppInclude, DependencyLayer.Verified),
            new("src/App/caller2.cpp", "src/App/sub/other/hub_dir2.cpp", appModId, appModId, 1, "#include", DiffSide.Right, DependencyReferenceKind.CppInclude, DependencyLayer.Verified),
            new("src/App/sub/deep/complex.cpp", "src/App/sub/other/hub_dir.cpp", appModId, appModId, 2, "#include", DiffSide.Right, DependencyReferenceKind.CppInclude, DependencyLayer.Verified),
            // Project-level edge (TargetFile == null) to excluded vendor module
            new("src/App/App.csproj", null, appModId, vendorModId, 4, "using Vendor;", DiffSide.Right, DependencyReferenceKind.CSharpUsingCandidate, DependencyLayer.Candidate)
        };

        var rawExcluded = ProjectSignalProjection.Build(snapshot, facts, headEdges, includeAll: false, partial: false);
        Assert.DoesNotContain(rawExcluded.Links, l => l.TargetModuleId == vendorModId);

        var rawIncluded = ProjectSignalProjection.Build(snapshot, facts, headEdges, includeAll: true, partial: false);
        Assert.Contains(rawIncluded.Links, l => l.TargetModuleId == vendorModId);

        var marks = new ProjectMark[]
        {
            new(new(ProjectMapNodeKind.Directory, "src/App/sub/other"), ManualRole.Key, SuppressAuto: false)
        };
        var projected = ProjectSignalProjection.WithMarks(snapshot, rawExcluded, marks);

        // Deep directory with only Complexity file: Summary bit must NOT imply Risk
        var deep = projected.Get(new SignalSubject(ProjectMapNodeKind.Directory, "src/App/sub/deep"));
        Assert.True(deep.Icons.HasFlag(SignalKind.Summary));
        Assert.False(deep.Icons.HasFlag(SignalKind.Risk));
        Assert.False(deep.Icons.HasFlag(SignalKind.Complexity));
        Assert.True(deep.Matches.HasFlag(SignalKind.Complexity));
        Assert.False(deep.Matches.HasFlag(SignalKind.Risk));
        Assert.Equal(1, deep.Affected);
        Assert.Single(deep.Evidence);
        Assert.Equal(SignalKind.Complexity, deep.Evidence[0].Kind);

        // Parent dir src/App/sub must NOT double-count affected files or inherit child directory Hub/Key or child file Entry into Icons/Evidence
        var sub = projected.Get(new SignalSubject(ProjectMapNodeKind.Directory, "src/App/sub"));
        Assert.Equal(1, sub.Affected);
        Assert.True(sub.Icons.HasFlag(SignalKind.Summary));
        Assert.False(sub.Icons.HasFlag(SignalKind.Hub));
        Assert.False(sub.Icons.HasFlag(SignalKind.Entry));
        Assert.True(sub.Matches.HasFlag(SignalKind.Complexity));
        Assert.True(sub.Matches.HasFlag(SignalKind.Entry));
        Assert.True(sub.Matches.HasFlag(SignalKind.Hub));
        Assert.Single(sub.Evidence);
        Assert.DoesNotContain(sub.Evidence, e => e.Kind is SignalKind.Hub or SignalKind.Entry);

        // Owning module src/App: exact file count (1), no duplicated evidence, retains drill-down Matches
        var appMod = projected.Get(new SignalSubject(ProjectMapNodeKind.Module, "src/App"));
        Assert.Equal(1, appMod.Affected);
        Assert.True(appMod.Icons.HasFlag(SignalKind.Summary));
        Assert.False(appMod.Icons.HasFlag(SignalKind.Risk));
        Assert.True(appMod.Matches.HasFlag(SignalKind.Entry));
        Assert.True(appMod.Matches.HasFlag(SignalKind.Hub));
        Assert.Single(appMod.Evidence);
        Assert.DoesNotContain(appMod.Evidence, e => e.Kind is SignalKind.Hub or SignalKind.Entry);
    }

    [Fact]
    public void SuppressedAutoEntry_RemainsVisibleInDetailWithoutSettingStrongEntryFlag()
    {
        var files = new ProjectSnapshotFileEntry[]
        {
            new("src/App/App.csproj", null),
            new("src/App/Program.cs", null)
        };
        var partition = ProjectMapGraphBuilder.BuildModulePartition(
            files,
            new Dictionary<string, FileChangeItem>(),
            new Dictionary<string, bool>());
        var coverage = new MapCoverageReport(ProjectMapBuildStatus.Complete, 2, 2, 2, 128, 0, true, true, [], null, false);
        var snapshot = new ProjectMapSnapshot(null, new WorkingTreeTarget(false), coverage, files, [],
            new Dictionary<string, FileChangeItem>(), new Dictionary<string, bool>(),
            partition.Modules, partition.FileToModuleId, [], [], []);

        var facts = new Dictionary<string, ContentFacts>(StringComparer.Ordinal)
        {
            ["src/App/Program.cs"] = new([
                new(SignalKind.Entry, "src/App/Program.cs", 5, "Auto", Detail: "method_declaration", Strong: true)
            ])
        };
        var raw = ProjectSignalProjection.Build(snapshot, facts, [], includeAll: false, partial: false);
        var fileSubject = new SignalSubject(ProjectMapNodeKind.File, "src/App/Program.cs");

        var suppressedOnly = ProjectSignalProjection.WithMarks(snapshot, raw, [new(fileSubject, ManualRole.None, SuppressAuto: true)]);
        var suppressedNode = suppressedOnly.Get(fileSubject);
        Assert.False(suppressedNode.Icons.HasFlag(SignalKind.Entry));
        Assert.False(suppressedNode.IsEntry);
        var detail = Assert.Single(suppressedNode.Evidence);
        Assert.Equal("SuppressedAuto", detail.Rule);
        Assert.False(detail.Strong);
        Assert.Equal(5, detail.Line);

        var suppressedPlusBusiness = ProjectSignalProjection.WithMarks(snapshot, raw, [new(fileSubject, ManualRole.Business, SuppressAuto: true)]);
        var overriddenNode = suppressedPlusBusiness.Get(fileSubject);
        Assert.True(overriddenNode.Icons.HasFlag(SignalKind.Entry));
        Assert.True(overriddenNode.IsEntry);
        Assert.Contains(overriddenNode.Evidence, e => e.Rule == "SuppressedAuto" && !e.Strong);
        Assert.Contains(overriddenNode.Evidence, e => e.Rule == "Business" && e.Strong);
    }

    [Fact]
    public void CompactBadgesKeepAllDimensionsInTooltip()
    {
        const SignalKind icons = SignalKind.Hub | SignalKind.Entry | SignalKind.Complexity | SignalKind.Risk;
        Assert.Equal([SignalKind.Risk, SignalKind.Complexity, SignalKind.Entry], SignalBadgeLayout.CompactKinds(icons));
        Assert.Equal("Risk\nComplexity\nEntry\nHub", SignalBadgeLayout.CompactTip(icons, kind => kind.ToString()));
        Assert.Equal([SignalKind.Hub], SignalBadgeLayout.CompactKinds(SignalKind.Hub));
        Assert.Empty(SignalBadgeLayout.CompactKinds(SignalKind.All));
    }

    [Fact]
    public void RiskFiltersCountWeakEvidenceAndOnlyNarrowPureRisk()
    {
        SignalEvidence[] source =
        [
            new(SignalKind.Risk, "A.cs", 3, "Risk", Risk: RiskKind.Resource),
            new(SignalKind.Risk, "A.cs", 4, "Risk", Risk: RiskKind.Transaction),
            new(SignalKind.Risk, "A.cs", 1, "Risk", Risk: RiskKind.Concurrency, Strong: false),
            new(SignalKind.Risk, "A.cs", 2, "Risk", Risk: RiskKind.Concurrency),
            new(SignalKind.Entry, "A.cs", 5, "Auto"),
            new(SignalKind.Complexity, "A.cs", 6, "Complexity")
        ];
        int[] Lines(SignalKind kind, RiskKind risk) =>
            SignalEvidenceFilter.Filter(source, kind, risk).Select(e => e.Line).ToArray();

        Assert.Equal(new SignalRiskCounts(4, 2, 1, 1), SignalEvidenceFilter.CountRisks(source));
        Assert.Equal([2, 1], Lines(SignalKind.Risk, RiskKind.Concurrency));
        Assert.Equal([3], Lines(SignalKind.Risk, RiskKind.Resource));
        Assert.Equal([4], Lines(SignalKind.Risk, RiskKind.Transaction));
        Assert.Equal([2, 1, 3, 4], Lines(SignalKind.Risk, RiskKind.None));
        Assert.Equal([5, 6, 2, 1, 3, 4], Lines(SignalKind.All, RiskKind.Resource));
        Assert.Equal([6, 2, 1, 3, 4], Lines(ProjectSignalProjection.SummarySources, RiskKind.Resource));
        Assert.Equal([6, 2, 1, 3, 4], Lines(SignalKind.Summary, RiskKind.Transaction));
    }

    [Fact]
    public void RiskOrderingUsesStrengthScoreOrdinalPathLineAndStableTies()
    {
        var first = new SignalEvidence(SignalKind.Risk, "Z.cs", 2, "Risk", Score: 2, Risk: RiskKind.Resource);
        var tied = first with { Detail = "second" };
        var later = first with { Line = 3 };
        var lowercase = first with { Path = "a.cs", Line = 1 };
        var low = first with { Score = 1, Line = 1 };
        var weak = first with { Score = 10, Strong = false };
        var result = SignalEvidenceFilter.Filter([weak, low, lowercase, later, first, tied], SignalKind.Risk, RiskKind.Resource);
        Assert.Equal([first, tied, later, lowercase, low, weak], result);
    }

    [Fact]
    public void RiskCountsReflectTruncatedContainerEvidence()
    {
        const string path = "src/App/A.cs";
        // Two manifests enable module boundaries in addition to directory aggregation.
        ProjectSnapshotFileEntry[] files = [new("src/App/App.csproj", null), new(path, null), new("src/Core/Core.csproj", null)];
        var partition = ProjectMapGraphBuilder.BuildModulePartition(files,
            new Dictionary<string, FileChangeItem>(), new Dictionary<string, bool>());
        var snapshot = new ProjectMapSnapshot(null, new WorkingTreeTarget(false),
            new(ProjectMapBuildStatus.Complete, files.Length, files.Length, files.Length, 128, 0, true, true, [], null, false), files, [],
            new Dictionary<string, FileChangeItem>(), new Dictionary<string, bool>(),
            partition.Modules, partition.FileToModuleId, [], [], []);
        var risks = Enumerable.Range(1, 260).Select(line =>
            new SignalEvidence(SignalKind.Risk, path, line, "Risk", Risk: RiskKind.Resource)).ToArray();
        var raw = ProjectSignalProjection.Build(snapshot, new Dictionary<string, ContentFacts> { [path] = new(risks) },
            [], includeAll: false, partial: false);
        var projected = ProjectSignalProjection.WithMarks(snapshot, raw, []);
        Assert.Equal(260, SignalEvidenceFilter.CountRisks(projected.Get(new SignalSubject(ProjectMapNodeKind.File, path)).Evidence).Total);
        foreach (var kind in new[] { ProjectMapNodeKind.Directory, ProjectMapNodeKind.Module })
        {
            var node = projected.Get(new SignalSubject(kind, "src/App"));
            Assert.Equal(1, node.Affected);
            Assert.Equal(new SignalRiskCounts(256, 0, 256, 0), SignalEvidenceFilter.CountRisks(node.Evidence));
            Assert.Equal(256, SignalEvidenceFilter.Filter(node.Evidence, SignalKind.Risk, RiskKind.Resource).Length);
        }
    }
}
