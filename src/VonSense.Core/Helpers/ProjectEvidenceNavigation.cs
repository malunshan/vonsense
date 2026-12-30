using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class ProjectEvidenceNavigation
{
    public static ReviewTarget Resolve(ProjectMapSnapshotKey key) => key.HeadKind switch
    {
        ProjectMapSnapshotSideKind.WorkingDisk => new WorkingTreeTarget(false),
        ProjectMapSnapshotSideKind.Index => new WorkingTreeTarget(true),
        ProjectMapSnapshotSideKind.Commit when key.HeadRevision is { Length: > 0 } head =>
            key.TargetKey.StartsWith("range", StringComparison.Ordinal) && key.BaseRevision is { } start
                ? new CommitRangeTarget(start, head) : new SingleCommitTarget(head),
        _ => throw new InvalidOperationException()
    };
}
