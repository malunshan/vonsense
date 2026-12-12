namespace VonSense.Core.Models;

/// <summary>
/// 统一抽象 Git 审查目标上下文（工作区 / 单提交 / 区间 / 分支对比 / Stash）。
/// </summary>
public abstract record ReviewTarget
{
    public abstract string TargetKey { get; }
    public abstract string DisplayTitle { get; }
}

public sealed record WorkingTreeTarget(bool StagedOnly = false) : ReviewTarget
{
    public override string TargetKey => StagedOnly ? "working-tree:staged" : "working-tree:unstaged";
    public override string DisplayTitle => StagedOnly ? "工作区（已暂存）" : "工作区（未暂存）";
}

public sealed record SingleCommitTarget(string Sha, string? ShortTitle = null) : ReviewTarget
{
    public override string TargetKey => $"commit:{Sha}";

    public override string DisplayTitle =>
        string.IsNullOrWhiteSpace(ShortTitle)
            ? $"提交 {ShortSha}"
            : $"{ShortSha} {ShortTitle}";

    public string ShortSha => Sha.Length > 7 ? Sha[..7] : Sha;
}

public sealed record CommitRangeTarget(string BaseSha, string HeadSha) : ReviewTarget
{
    public override string TargetKey => $"range:{BaseSha}..{HeadSha}";
    public override string DisplayTitle => $"{Short(BaseSha)}..{Short(HeadSha)}";

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}

public sealed record BranchCompareTarget(string BaseRef, string TargetRef, bool ThreeDot = true) : ReviewTarget
{
    public override string TargetKey => $"compare:{BaseRef}{(ThreeDot ? "..." : "..")}{TargetRef}";
    public override string DisplayTitle => $"{BaseRef} {(ThreeDot ? "..." : "..")} {TargetRef}";
}

public sealed record StashTarget(string StashRef, string? Message = null) : ReviewTarget
{
    public override string TargetKey => $"stash:{StashRef}";
    public override string DisplayTitle => string.IsNullOrWhiteSpace(Message) ? StashRef : $"{StashRef}: {Message}";
}
