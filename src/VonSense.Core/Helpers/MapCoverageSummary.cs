using VonSense.Core.Localization;
using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class MapCoverageSummary
{
    public static string Format(MapCoverageReport report, bool rescanned = false)
    {
        var text = report.Status switch
        {
            ProjectMapBuildStatus.Partial => PartialSummary(report),
            ProjectMapBuildStatus.Failed => AppLocalization.GetString("Map_BuildFailedTitle"),
            ProjectMapBuildStatus.UnsupportedTarget => AppLocalization.GetString("Map_UnsupportedTitle"),
            ProjectMapBuildStatus.EmptyRepository => AppLocalization.GetString("Map_EmptyRepo"),
            _ => AppLocalization.GetString("Map_Complete")
        };
        return rescanned && report.Status is ProjectMapBuildStatus.Complete or ProjectMapBuildStatus.Partial
            ? AppLocalization.Format("Map_Rescanned", text) : text;
    }

    private static string PartialSummary(MapCoverageReport report)
    {
        var total = (report.EligibleFiles ?? report.TotalFiles)?.ToString() ?? AppLocalization.GetString("Map_TotalUnknown");
        var reasons = new List<string>();
        if (report.SyntaxErrorFileCount > 0)
            reasons.Add(AppLocalization.Format("Map_SyntaxCount", report.SyntaxErrorFileCount));
        foreach (var key in report.SkipReasons.Select(ReasonKey).Distinct())
            reasons.Add(AppLocalization.GetString(key));
        return reasons.Count == 0
            ? AppLocalization.Format("Map_PartialCoverageBanner", report.ScannedFiles, total)
            : AppLocalization.Format("Map_PartialCoverageBannerWithReasons", report.ScannedFiles, total, string.Join(" · ", reasons));
    }

    // Preserve the pipeline diagnostics (including paths and limits) for callers.
    private static string ReasonKey(string reason)
    {
        if (reason.StartsWith("Base snapshot enumeration", StringComparison.Ordinal)) return "Map_BaseFailed";
        if (reason.StartsWith("Unmerged", StringComparison.Ordinal)) return "Map_Conflict";
        if (reason.StartsWith("Changed files", StringComparison.Ordinal)) return "Map_ChangesFailed";
        if (reason.Contains("snapshot path limit", StringComparison.Ordinal)) return "Map_PathLimit";
        if (reason.StartsWith("Read byte", StringComparison.Ordinal)) return "Map_ReadLimit";
        if (reason.StartsWith("Skipped", StringComparison.Ordinal) || reason.StartsWith("Unable to read", StringComparison.Ordinal))
            return "Map_ReadFailed";
        if (reason.StartsWith("Active graph", StringComparison.Ordinal) || reason.StartsWith("Unresolved reference", StringComparison.Ordinal))
            return "Map_DetailLimit";
        return "Map_AnalysisLimit";
    }
}
