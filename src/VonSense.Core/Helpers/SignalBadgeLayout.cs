using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class SignalBadgeLayout
{
    public static int Right(ProjectMapNodeKind kind) => kind switch
    {
        ProjectMapNodeKind.File => 182, ProjectMapNodeKind.Directory => 169, _ => 172
    };
    public static int Top(ProjectMapNodeKind kind) => kind switch
    {
        ProjectMapNodeKind.File => 7, ProjectMapNodeKind.Directory => 14, _ => 11
    };
    public static int Left(ProjectMapNodeKind kind, int count) => Right(kind) - 16 * count;

    private static readonly SignalKind[] Priority =
        [SignalKind.Risk, SignalKind.Complexity, SignalKind.Entry, SignalKind.Hub];

    public static IEnumerable<SignalKind> CompactKinds(SignalKind icons) =>
        Priority.Where(kind => (kind & icons) != 0).Take(3);

    public static string CompactTip(SignalKind icons, Func<SignalKind, string> describe) =>
        string.Join("\n", Priority.Where(kind => (kind & icons) != 0).Select(describe));
}
