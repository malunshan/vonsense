using System.Globalization;
using VonSense.Core.Localization;

namespace VonSense.Core.Models;

/// <summary>
/// 统一抽象 Git 审查目标上下文（工作区 / 单提交 / 区间 / 分支对比 / Stash）。
/// </summary>
public abstract record ReviewTarget
{
    public abstract string TargetKey { get; }
    public abstract string DisplayTitle { get; }

    public virtual string GetDisplayTitle(CultureInfo? culture = null) => DisplayTitle;
}

public sealed record WorkingTreeTarget(bool StagedOnly = false) : ReviewTarget
{
    public override string TargetKey => StagedOnly ? "working-tree:staged" : "working-tree:unstaged";
    public override string DisplayTitle => GetDisplayTitle();

    public override string GetDisplayTitle(CultureInfo? culture = null) => StagedOnly
        ? AppLocalization.GetString("Target_WorkingTreeStaged", culture)
        : AppLocalization.GetString("Target_WorkingTreeUnstaged", culture);
}

public sealed record SingleCommitTarget(string Sha, string? ShortTitle = null) : ReviewTarget
{
    public override string TargetKey => $"commit:{Sha}";

    public override string DisplayTitle => GetDisplayTitle();

    public override string GetDisplayTitle(CultureInfo? culture = null) =>
        string.IsNullOrWhiteSpace(ShortTitle)
            ? AppLocalization.FormatForCulture(culture ?? AppLocalization.CurrentCulture, "Target_CommitShort", ShortSha)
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

public sealed record StashTarget(string StashRef, string? Message = null, string? CommitSha = null) : ReviewTarget
{
    // 旧库的序号键无法证明原对象身份，保留原记录，已知 SHA 时绝不回查或迁移序号键。
    public string Revision => string.IsNullOrWhiteSpace(CommitSha) ? StashRef : CommitSha;
    public override string TargetKey => $"stash:{Revision}";
    public override string DisplayTitle => string.IsNullOrWhiteSpace(Message) ? StashRef : $"{StashRef}: {Message}";
}
