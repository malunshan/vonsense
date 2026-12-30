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
}
