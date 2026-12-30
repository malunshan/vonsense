using VonSense.Core.Helpers;
using VonSense.Core.Models;
using VonSense.Intelligence.Signals;
using Xunit;

namespace VonSense.Tests;

public sealed class ProjectSignalGraphTests
{
    [Fact]
    public void ChainIncludesCycleAndAllHops()
    {
        var edges = Enumerable.Range(0,50).Select(i => (i.ToString(),(i+1).ToString())).Append(("50","0"));
        Assert.Equal(51, ProjectSignalGraph.Downstream(edges, ["0"]).Count);
    }

    [Fact]
    public void RankedThreshold()
    {
        Assert.Equal(3,ProjectSignalGraph.Threshold([],true,false));
        Assert.Equal(2,ProjectSignalGraph.Threshold([99],false,false));
        Assert.Equal(18,ProjectSignalGraph.Threshold(Enumerable.Range(1,20),true,false));
        Assert.Equal(3,ProjectSignalGraph.Threshold(Enumerable.Range(1,20),true,true));
    }

    [Fact]
    public void CandidateDoesNotIdentifyFile() =>
        Assert.False(ProjectSignalGraph.FileLink(new("x.cs","y.cs","m1","m2",2,"",DiffSide.Right,
            DependencyReferenceKind.CSharpUsingCandidate,DependencyLayer.Candidate)));

    [Fact]
    public void CSharpEntryFile_SelfHighlightsWhileChainEvidenceStaysProjectLevel()
    {
        var files = new ProjectSnapshotFileEntry[]
        {
            new("src/App/App.csproj", null),
            new("src/App/Program.cs", null),
            new("src/Mid/Mid.csproj", null),
            new("src/Mid/Mid.cs", null),
            new("src/Core/Core.csproj", null),
            new("src/Core/Core.cs", null)
        };
        var partition = ProjectMapGraphBuilder.BuildModulePartition(
            files,
            new Dictionary<string, FileChangeItem>(),
            new Dictionary<string, bool>());
        var appMod = partition.FileToModuleId["src/App/Program.cs"];
        var midMod = partition.FileToModuleId["src/Mid/Mid.cs"];
        var coreMod = partition.FileToModuleId["src/Core/Core.cs"];
        var coverage = new MapCoverageReport(ProjectMapBuildStatus.Complete, files.Length, files.Length, files.Length, 1024, 0, true, true, [], null, false);
        var links = new DependencyEvidence[]
        {
            // App --(Candidate)--> Mid --(Verified)--> Core
            new("src/App/Program.cs", null, appMod, midMod, 1, "using Mid;", DiffSide.Right, DependencyReferenceKind.CSharpUsingCandidate, DependencyLayer.Candidate),
            new("src/Mid/Mid.csproj", "src/Core/Core.csproj", midMod, coreMod, 3, "ProjectReference", DiffSide.Right, DependencyReferenceKind.ProjectReference, DependencyLayer.Verified, IsProjectLevelOnly: true)
        };
        var index = new SignalIndex(false, 0, false, new Dictionary<SignalSubject, NodeSignals>(), links);
        var snapshot = new ProjectMapSnapshot(null, new WorkingTreeTarget(false), coverage, files, [],
            new Dictionary<string, FileChangeItem>(), new Dictionary<string, bool>(),
            partition.Modules, partition.FileToModuleId, [], [], [], Signals: index);

        var root = new SignalSubject(ProjectMapNodeKind.File, "src/App/Program.cs");
        var verified = ProjectSignalGraph.Reach(snapshot, root, candidates: false);
        Assert.Contains("file:src/App/Program.cs", verified);
        Assert.Contains(appMod, verified);
        Assert.DoesNotContain(midMod, verified);
        Assert.DoesNotContain(coreMod, verified);

        var withCandidates = ProjectSignalGraph.Reach(snapshot, root, candidates: true);
        Assert.Contains("file:src/App/Program.cs", withCandidates);
        Assert.Contains(appMod, withCandidates);
        Assert.Contains(midMod, withCandidates);
        Assert.Contains(coreMod, withCandidates);

        var chain = ProjectSignalGraph.ChainEvidence(snapshot, root, candidates: true);
        Assert.Equal(2, chain.Count);
        Assert.All(chain, e => Assert.Equal("Possible", e.Rule));
        Assert.Contains(chain, e => e.Detail == "→ " + midMod);
        Assert.Contains(chain, e => e.Detail == "→ " + coreMod);
    }
}
