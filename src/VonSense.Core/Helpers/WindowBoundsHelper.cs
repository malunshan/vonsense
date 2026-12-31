using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

/// <summary>
/// 屏幕可用工作区信息（物理像素位置/尺寸与逻辑 DPI 缩放比）。
/// </summary>
public sealed record ScreenWorkArea(int X, int Y, int Width, int Height, double Scaling)
{
    public double SafeScaling => double.IsFinite(Scaling) && Scaling > 0 ? Scaling : 1.0;
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public double LogicalWidth => Width / SafeScaling;
    public double LogicalHeight => Height / SafeScaling;
}

/// <summary>
/// 主窗口初始化/恢复后的安全位置与尺寸决策结果。
/// </summary>
public sealed record WindowPlacement(
    int X,
    int Y,
    double Width,
    double Height,
    double MinWidth,
    double MinHeight,
    bool IsMaximized);

/// <summary>
/// 弹窗限幅与防越界定位决策结果。
/// </summary>
public sealed record DialogPlacement(
    int X,
    int Y,
    double Width,
    double Height,
    double MinWidth,
    double MinHeight);

/// <summary>
/// 高 DPI 缩放及多显示器环境下的窗口边界限幅、纠偏与响应式抽屉计算助手。
/// </summary>
public static class WindowBoundsHelper
{
    public const double DefaultMainWidth = 1360.0;
    public const double DefaultMainHeight = 860.0;
    public const double SafeMainMinWidth = 760.0;
    public const double SafeMainMinHeight = 480.0;
    public const double ChromeMarginHorizontal = 24.0;
    public const double ChromeMarginVertical = 48.0;
    public const double CommentsOverlayWindowWidthThreshold = 1280.0;
    public const double CommentsOverlayHostWidthThreshold = 960.0;

    public static WindowPlacement ResolveMainWindowPlacement(
        IReadOnlyList<ScreenWorkArea> screens,
        WindowBoundsState? saved)
    {
        if (screens.Count == 0)
        {
            return new WindowPlacement(0, 0, 1180, 720, SafeMainMinWidth, SafeMainMinHeight, false);
        }

        if (saved is null)
        {
            var primary = screens[0];
            var (maxClientW, maxClientH, minW, minH) = ComputeBoundsLimits(primary);
            var shouldMaximize = DefaultMainWidth > maxClientW || DefaultMainHeight > maxClientH;

            double w;
            double h;
            if (shouldMaximize)
            {
                w = Math.Clamp(Math.Floor(maxClientW * 0.92), minW, Math.Min(DefaultMainWidth, maxClientW));
                h = Math.Clamp(Math.Floor(maxClientH * 0.90), minH, Math.Min(DefaultMainHeight, maxClientH));
            }
            else
            {
                w = DefaultMainWidth;
                h = DefaultMainHeight;
            }

            var (outerPhysW, outerPhysH) = ComputeOuterPhysicalSize(w, h, primary.SafeScaling);
            var centeredX = primary.X + (primary.Width - outerPhysW) / 2;
            var centeredY = primary.Y + (primary.Height - outerPhysH) / 2;
            var (x, y) = ClampPhysicalPosition(primary, centeredX, centeredY, outerPhysW, outerPhysH);

            return new WindowPlacement(x, y, w, h, minW, minH, shouldMaximize);
        }

        var target = FindBestScreen(screens, saved);
        var (tMaxW, tMaxH, tMinW, tMinH) = ComputeBoundsLimits(target);
        var rawW = double.IsFinite(saved.Width) && saved.Width > 0 ? saved.Width : DefaultMainWidth;
        var rawH = double.IsFinite(saved.Height) && saved.Height > 0 ? saved.Height : DefaultMainHeight;

        var width = Math.Clamp(rawW, tMinW, tMaxW);
        var height = Math.Clamp(rawH, tMinH, tMaxH);
        var (tOuterW, tOuterH) = ComputeOuterPhysicalSize(width, height, target.SafeScaling);
        var (clampedX, clampedY) = ClampPhysicalPosition(target, saved.X, saved.Y, tOuterW, tOuterH);

        return new WindowPlacement(clampedX, clampedY, width, height, tMinW, tMinH, saved.IsMaximized);
    }

    public static DialogPlacement ResolveDialogPlacement(
        ScreenWorkArea screen,
        double desiredWidth,
        double desiredHeight,
        double minWidth,
        double minHeight,
        (int X, int Y, int Width, int Height)? ownerPhysicalRect = null)
    {
        var maxW = Math.Max(300.0, Math.Floor((screen.LogicalWidth - ChromeMarginHorizontal) * 0.94));
        var maxH = Math.Max(220.0, Math.Floor((screen.LogicalHeight - ChromeMarginVertical) * 0.92));
        var w = Math.Min(desiredWidth, maxW);
        var h = Math.Min(desiredHeight, maxH);
        var minW = Math.Min(minWidth, w);
        var minH = Math.Min(minHeight, h);

        var (outerPhysW, outerPhysH) = ComputeOuterPhysicalSize(w, h, screen.SafeScaling);

        int rawX;
        int rawY;
        if (ownerPhysicalRect is { Width: > 0, Height: > 0 } owner)
        {
            rawX = owner.X + (owner.Width - outerPhysW) / 2;
            rawY = owner.Y + (owner.Height - outerPhysH) / 2;
        }
        else
        {
            rawX = screen.X + (screen.Width - outerPhysW) / 2;
            rawY = screen.Y + (screen.Height - outerPhysH) / 2;
        }

        var (x, y) = ClampPhysicalPosition(screen, rawX, rawY, outerPhysW, outerPhysH);
        return new DialogPlacement(x, y, w, h, minW, minH);
    }

    public static bool ShouldOverlayCommentsDrawer(double windowWidth, double codeHostWidth)
        => windowWidth <= CommentsOverlayWindowWidthThreshold || codeHostWidth < CommentsOverlayHostWidthThreshold;

    public static double ComputeOverlayDrawerWidth(double codeHostWidth)
    {
        if (codeHostWidth <= 0)
        {
            return 270.0;
        }

        if (codeHostWidth < 256.0)
        {
            return Math.Max(180.0, codeHostWidth - 16.0);
        }

        return Math.Clamp(codeHostWidth - 36.0, 220.0, 300.0);
    }

    public static double ClampSidebarWidth(double desiredWidth, double workspaceWidth)
    {
        if (workspaceWidth <= 0)
        {
            return Math.Clamp(desiredWidth, 180.0, 420.0);
        }

        var maxW = Math.Min(420.0, Math.Max(180.0, Math.Floor(workspaceWidth * 0.42)));
        return Math.Clamp(desiredWidth, 180.0, maxW);
    }

    public static double BlameGutterWidth(double editorWidth) =>
        editorWidth switch { > 0 and < 620 => 132, >= 620 and < 780 => 170, _ => 248 };

    // 先预留仓库、分支及右侧操作的宽度，再决定是否能放下完整的搜索框。
    public static double QuickOpenWidth(double availableTitleWidth) =>
        availableTitleWidth < 760 ? 32 : Math.Min(340, availableTitleWidth - 590);

    private static (double MaxClientW, double MaxClientH, double MinW, double MinH) ComputeBoundsLimits(ScreenWorkArea screen)
    {
        var maxClientW = Math.Max(320.0, Math.Floor(screen.LogicalWidth - ChromeMarginHorizontal));
        var maxClientH = Math.Max(240.0, Math.Floor(screen.LogicalHeight - ChromeMarginVertical));
        var minW = Math.Min(SafeMainMinWidth, maxClientW);
        var minH = Math.Min(SafeMainMinHeight, maxClientH);
        return (maxClientW, maxClientH, minW, minH);
    }

    private static (int OuterPhysW, int OuterPhysH) ComputeOuterPhysicalSize(double width, double height, double scaling)
    {
        var outerPhysW = (int)Math.Ceiling((width + ChromeMarginHorizontal) * scaling);
        var outerPhysH = (int)Math.Ceiling((height + ChromeMarginVertical) * scaling);
        return (outerPhysW, outerPhysH);
    }

    private static (int X, int Y) ClampPhysicalPosition(
        ScreenWorkArea screen,
        int rawX,
        int rawY,
        int outerPhysW,
        int outerPhysH)
    {
        var maxX = Math.Max(screen.X, screen.Right - outerPhysW);
        var maxY = Math.Max(screen.Y, screen.Bottom - outerPhysH);
        return (Math.Clamp(rawX, screen.X, maxX), Math.Clamp(rawY, screen.Y, maxY));
    }

    private static ScreenWorkArea FindBestScreen(IReadOnlyList<ScreenWorkArea> screens, WindowBoundsState saved)
    {
        var bestScreen = screens[0];
        long bestArea = 0;

        var validW = double.IsFinite(saved.Width) && saved.Width > 0 ? saved.Width : DefaultMainWidth;
        var validH = double.IsFinite(saved.Height) && saved.Height > 0 ? saved.Height : DefaultMainHeight;

        foreach (var screen in screens)
        {
            var (physW, physH) = ComputeOuterPhysicalSize(validW, validH, screen.SafeScaling);
            var intersectW = Math.Max(0, Math.Min(screen.Right, saved.X + physW) - Math.Max(screen.X, saved.X));
            var intersectH = Math.Max(0, Math.Min(screen.Bottom, saved.Y + physH) - Math.Max(screen.Y, saved.Y));
            var area = (long)intersectW * intersectH;
            if (area > bestArea)
            {
                bestArea = area;
                bestScreen = screen;
            }
        }

        return bestScreen;
    }

    public const double DefaultProjectDrawerWidth = 300;
    public const double MinProjectDrawerWidth = 240;
    public const double MaxPersistedProjectDrawerWidth = 1280;
    private const double MaxDockedProjectDrawerWidth = 520;
    private const double MinDockedCodeWidth = 600;
    private const double OverlayBackdropWidth = 36;

    public static double NormalizeProjectDrawerWidth(double width) =>
        width is > 0 and <= MaxPersistedProjectDrawerWidth
            ? Math.Max(MinProjectDrawerWidth, width)
            : DefaultProjectDrawerWidth;

    public static double ClampProjectDrawerWidth(double desiredWidth, double hostWidth, bool overlay)
    {
        var desired = NormalizeProjectDrawerWidth(desiredWidth);
        if (!double.IsFinite(hostWidth) || hostWidth <= 0)
            return Math.Min(MaxDockedProjectDrawerWidth, desired);

        var maximum = overlay
            ? hostWidth - OverlayBackdropWidth
            : Math.Min(MaxDockedProjectDrawerWidth, hostWidth - MinDockedCodeWidth);
        return Math.Min(desired, Math.Max(0, maximum));
    }
}
