namespace VonSense.Core.Models;

public static class AppCommandIds
{
    public const string ViewSource = "view.source";
    public const string ViewDiff = "view.diff";
    public const string ViewBlame = "view.blame";
    public const string ToggleDiffLayout = "diff.toggleLayout";
    public const string ToggleWhitespace = "diff.toggleWhitespace";
    public const string NextHunk = "diff.nextHunk";
    public const string PrevHunk = "diff.prevHunk";
    public const string JumpDiffToSource = "diff.jumpToSource";
    public const string NavigateBack = "nav.back";
    public const string NavigateForward = "nav.forward";
    public const string FindInFile = "code.find";
    public const string GoToDefinition = "code.goToDefinition";
    public const string ToggleSidebar = "app.toggleSidebar";
    public const string RefreshRepo = "git.refresh";
    public const string OpenSettings = "app.openSettings";
    public const string CloseTab = "tab.close";
    public const string QuickOpen = "app.quickOpen";
    public const string AddReviewComment = "review.addComment";
    public const string CloseOtherTabs = "tab.closeOthers";
    public const string CloseTabsToLeft = "tab.closeLeft";
    public const string CloseTabsToRight = "tab.closeRight";
    public const string CloseAllTabs = "tab.closeAll";
    public const string RecentTab = "tab.recent";
    public const string ReverseRecentTab = "tab.recentReverse";
    public const string PreviousTab = "tab.previous";
    public const string NextTab = "tab.next";
    public const string PinTab = "tab.pin";
    public const string NextUnreviewed = "review.nextUnreviewed";
    public const string ToggleProjectMap = "map.toggle";
    public const string LocateInProjectTree = "map.locateFile";
    public const string ToggleRelationsDrawer = "map.toggleRelations";
}

public sealed record KeybindingDefinition(
    string CommandId,
    string DisplayName,
    string Category,
    string DefaultGesture,
    string CurrentGesture);
