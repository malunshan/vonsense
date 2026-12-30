namespace VonSense.Core.Models;

[Flags]
public enum SignalKind { All = 0, Hub = 1, Entry = 2, Complexity = 4, Risk = 8, Summary = 16 }
public enum RiskKind { None, Concurrency, Resource, Transaction }
public enum ProjectMarkAction { SetBusiness, SetKey, ClearManual, Suppress, Restore }
public enum ManualRole { None, Business, Key }
public readonly record struct SignalSubject(ProjectMapNodeKind Kind, string Path);
public sealed record ProjectMark(SignalSubject Subject, ManualRole Role, bool SuppressAuto);
public sealed record SignalEvidence(SignalKind Kind, string Path, int Line, string Rule,
    int End = 0, int Score = 0, RiskKind Risk = RiskKind.None, string? Detail = null, bool Strong = true);
public sealed record ContentFacts(IReadOnlyList<SignalEvidence> Items, bool Partial = false);
public sealed record NodeSignals(SignalKind Icons, SignalKind Matches, IReadOnlyList<SignalEvidence> Evidence,
    int Affected = 0, ProjectMark? Mark = null, bool Automatic = false)
{
    public static readonly NodeSignals Empty = new(0, 0, []);
    public bool IsEntry => Mark?.Role == ManualRole.Business || Automatic && Mark?.SuppressAuto != true;
}
public sealed record SignalIndex(bool IncludeAll, int Excluded, bool Partial,
    IReadOnlyDictionary<SignalSubject, NodeSignals> Nodes, IReadOnlyList<DependencyEvidence> Links)
{
    public NodeSignals Get(SignalSubject subject) => Nodes.GetValueOrDefault(subject) ?? NodeSignals.Empty;
    public NodeSignals Get(ProjectMapNode node) => Get(new SignalSubject(node.Kind, node.Path));
}
