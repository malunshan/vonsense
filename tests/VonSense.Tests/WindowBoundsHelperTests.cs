using VonSense.Core.Helpers;
using VonSense.Core.Models;
using Xunit;

namespace VonSense.Tests;

public sealed class WindowBoundsHelperTests
{
    private static void AssertInsideScreen(ScreenWorkArea screen, int x, int y, double width, double height)
    {
        var outerPhysW = (int)Math.Ceiling((width + WindowBoundsHelper.ChromeMarginHorizontal) * screen.SafeScaling);
        var outerPhysH = (int)Math.Ceiling((height + WindowBoundsHelper.ChromeMarginVertical) * screen.SafeScaling);

        Assert.InRange(x, screen.X, Math.Max(screen.X, screen.Right - outerPhysW));
        Assert.InRange(y, screen.Y, Math.Max(screen.Y, screen.Bottom - outerPhysH));
        Assert.True(x + outerPhysW <= screen.Right, $"Right edge {x + outerPhysW} exceeds screen right {screen.Right}");
        Assert.True(y + outerPhysH <= screen.Bottom, $"Bottom edge {y + outerPhysH} exceeds screen bottom {screen.Bottom}");
    }

    [Theory]
    [InlineData(1920, 1008, 1.5)]  // 1080p @ 150% -> 逻辑 1280x672
    [InlineData(1920, 1008, 1.75)] // 1080p @ 175% -> 逻辑 ~1097x576
    public void ResolveMainWindowPlacement_FirstLaunchOnScaledLaptop_ShouldMaximizeWithSafeRestoreBounds(
        int physW,
        int physH,
        double scaling)
    {
        var screen = new ScreenWorkArea(0, 0, physW, physH, scaling);
        var placement = WindowBoundsHelper.ResolveMainWindowPlacement([screen], saved: null);

        Assert.True(placement.IsMaximized);
        Assert.True(placement.MinWidth <= placement.Width);
        Assert.True(placement.MinHeight <= placement.Height);
        Assert.True(placement.Width < screen.LogicalWidth);
        Assert.True(placement.Height < screen.LogicalHeight);
        AssertInsideScreen(screen, placement.X, placement.Y, placement.Width, placement.Height);
    }

    [Fact]
    public void ResolveMainWindowPlacement_FirstLaunchOn4K150Percent_ShouldOpenNormalCenteredAtDefaultSize()
    {
        // 3840x2088 @ 150% -> 逻辑 2560x1392
        var screen = new ScreenWorkArea(0, 0, 3840, 2088, 1.5);
        var placement = WindowBoundsHelper.ResolveMainWindowPlacement([screen], saved: null);

        Assert.False(placement.IsMaximized);
        Assert.Equal(WindowBoundsHelper.DefaultMainWidth, placement.Width);
        Assert.Equal(WindowBoundsHelper.DefaultMainHeight, placement.Height);
        Assert.Equal(WindowBoundsHelper.SafeMainMinWidth, placement.MinWidth);
        Assert.Equal(WindowBoundsHelper.SafeMainMinHeight, placement.MinHeight);
        AssertInsideScreen(screen, placement.X, placement.Y, placement.Width, placement.Height);
    }

    [Fact]
    public void ResolveMainWindowPlacement_SavedValidBounds_ShouldRestoreExactSizeAndPosition()
    {
        var screen = new ScreenWorkArea(0, 0, 2560, 1392, 1.0);
        var saved = new WindowBoundsState(120, 90, 1400, 900, IsMaximized: false);

        var placement = WindowBoundsHelper.ResolveMainWindowPlacement([screen], saved);

        Assert.False(placement.IsMaximized);
        Assert.Equal(120, placement.X);
        Assert.Equal(90, placement.Y);
        Assert.Equal(1400, placement.Width);
        Assert.Equal(900, placement.Height);
    }

    [Fact]
    public void ResolveMainWindowPlacement_SavedOversizedOrOffScreenAfterScaleChange_ShouldClampInsideScreen()
    {
        // 缩放升到 175%（逻辑 1097x576），且副屏断开后旧坐标位于 2300,-120
        var laptop = new ScreenWorkArea(0, 0, 1920, 1008, 1.75);
        var saved = new WindowBoundsState(2300, -120, 1360, 860, IsMaximized: false);

        var placement = WindowBoundsHelper.ResolveMainWindowPlacement([laptop], saved);

        Assert.False(placement.IsMaximized);
        Assert.True(placement.Width <= laptop.LogicalWidth - WindowBoundsHelper.ChromeMarginHorizontal);
        Assert.True(placement.Height <= laptop.LogicalHeight - WindowBoundsHelper.ChromeMarginVertical);
        AssertInsideScreen(laptop, placement.X, placement.Y, placement.Width, placement.Height);
    }

    [Fact]
    public void ResolveMainWindowPlacement_MultiMonitor_ShouldPickBestScreenAndKeepInside()
    {
        var primary = new ScreenWorkArea(0, 0, 1920, 1008, 1.5);
        var external = new ScreenWorkArea(1920, 0, 2560, 1400, 1.0);
        var saved = new WindowBoundsState(2100, 100, 1360, 860, IsMaximized: false);

        var placement = WindowBoundsHelper.ResolveMainWindowPlacement([primary, external], saved);

        Assert.Equal(2100, placement.X);
        Assert.Equal(100, placement.Y);
        AssertInsideScreen(external, placement.X, placement.Y, placement.Width, placement.Height);
    }

    [Fact]
    public void ResolveDialogPlacement_SmallScaledScreen_ShouldShrinkDialogAndClampIntoWorkArea()
    {
        // 1080p @ 175% -> 逻辑 ~1097x576
        var screen = new ScreenWorkArea(0, 0, 1920, 1008, 1.75);
        var ownerRect = (X: 1600, Y: 700, Width: 900, Height: 600);

        var dialog = WindowBoundsHelper.ResolveDialogPlacement(
            screen,
            desiredWidth: 800,
            desiredHeight: 580,
            minWidth: 520,
            minHeight: 380,
            ownerPhysicalRect: ownerRect);

        Assert.True(dialog.Width <= 800);
        Assert.True(dialog.Height < 580);
        Assert.True(dialog.MinWidth <= dialog.Width);
        Assert.True(dialog.MinHeight <= dialog.Height);
        AssertInsideScreen(screen, dialog.X, dialog.Y, dialog.Width, dialog.Height);
    }

    [Theory]
    [InlineData(1280, 1000, true)]
    [InlineData(1100, 840, true)]
    [InlineData(1440, 950, true)]
    [InlineData(1440, 960, false)]
    [InlineData(1600, 1200, false)]
    public void ShouldOverlayCommentsDrawer_ShouldRespectWindowAndHostThresholds(
        double windowWidth,
        double codeHostWidth,
        bool expectedOverlay)
    {
        Assert.Equal(expectedOverlay, WindowBoundsHelper.ShouldOverlayCommentsDrawer(windowWidth, codeHostWidth));
    }

    [Theory]
    [InlineData(0, 270)]
    [InlineData(200, 184)]
    [InlineData(240, 224)]
    [InlineData(280, 244)]
    [InlineData(400, 300)]
    public void ComputeOverlayDrawerWidth_ShouldStayWithinSafeRange(double codeHostWidth, double expected)
    {
        Assert.Equal(expected, WindowBoundsHelper.ComputeOverlayDrawerWidth(codeHostWidth));
    }

    [Theory]
    [InlineData(256, 0, 256)]
    [InlineData(120, 1000, 180)]
    [InlineData(450, 1200, 420)]
    [InlineData(360, 760, 319)]
    [InlineData(256, 760, 256)]
    public void ClampSidebarWidth_ShouldRespectMinMaxAndRatio(double desired, double workspace, double expected)
    {
        Assert.Equal(expected, WindowBoundsHelper.ClampSidebarWidth(desired, workspace));
    }

    [Theory]
    [InlineData(500, 132)]
    [InlineData(619, 132)]
    [InlineData(620, 170)]
    [InlineData(779, 170)]
    [InlineData(780, 248)]
    public void BlameGutterShrinksWithEditor(double editorWidth, double expected)
    {
        Assert.Equal(expected, WindowBoundsHelper.BlameGutterWidth(editorWidth));
    }

    [Theory]
    [InlineData(622, 32)]
    [InlineData(759, 32)]
    [InlineData(760, 170)]
    [InlineData(850, 260)]
    [InlineData(1400, 340)]
    public void QuickOpenReservesSpaceForRepositoryAndBranch(double available, double expected)
    {
        Assert.Equal(expected, WindowBoundsHelper.QuickOpenWidth(available));
    }

    [Theory]
    [InlineData(100, 960, false, 240)]
    [InlineData(600, 960, false, 360)]
    [InlineData(600, 1200, false, 520)]
    [InlineData(300, 750, false, 150)]
    [InlineData(100, 959, true, 240)]
    [InlineData(999, 959, true, 923)]
    [InlineData(300, 250, true, 214)]
    [InlineData(300, 30, true, 0)]
    [InlineData(410.5, 0, true, 410.5)]
    [InlineData(670.25, 0, false, 520)]
    [InlineData(100, -1, true, 240)]
    [InlineData(300, double.NaN, true, 300)]
    [InlineData(1280, 1500, true, 1280)]
    [InlineData(1281, 1500, true, 300)]
    [InlineData(300, double.PositiveInfinity, false, 300)]
    [InlineData(double.NaN, 960, false, 300)]
    [InlineData(double.NegativeInfinity, 900, true, 300)]
    public void ProjectDrawerWidthRespectsHost(double desired, double host, bool overlay, double expected)
    {
        Assert.Equal(expected, WindowBoundsHelper.ClampProjectDrawerWidth(desired, host, overlay));
    }

    [Fact]
    public void ProjectDrawerRestoresDesiredWidthAcrossModes()
    {
        var desired = WindowBoundsHelper.NormalizeProjectDrawerWidth(480);
        Assert.Equal(300, WindowBoundsHelper.DefaultProjectDrawerWidth);
        Assert.Equal(360, WindowBoundsHelper.ClampProjectDrawerWidth(desired, 960, false));
        Assert.Equal(264, WindowBoundsHelper.ClampProjectDrawerWidth(desired, 300, true));
        Assert.Equal(480, WindowBoundsHelper.ClampProjectDrawerWidth(desired, 1200, false));
    }
}
