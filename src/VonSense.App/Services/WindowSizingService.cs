using Avalonia;
using Avalonia.Controls;
using VonSense.Core.Helpers;

namespace VonSense.App.Services;

internal static class WindowSizingService
{
    public static IReadOnlyList<ScreenWorkArea> GetScreenWorkAreas(Window window)
    {
        try
        {
            var all = window.Screens.All;
            if (all.Count > 0)
            {
                return all
                    .Select(s => new ScreenWorkArea(
                        s.WorkingArea.X,
                        s.WorkingArea.Y,
                        s.WorkingArea.Width,
                        s.WorkingArea.Height,
                        s.Scaling))
                    .ToList();
            }

            if (window.Screens.Primary is { } primary)
            {
                return
                [
                    new ScreenWorkArea(
                        primary.WorkingArea.X,
                        primary.WorkingArea.Y,
                        primary.WorkingArea.Width,
                        primary.WorkingArea.Height,
                        primary.Scaling)
                ];
            }
        }
        catch
        {
            // 部分无头或测试环境中 Screens 可能不可用
        }

        return [];
    }

    public static ScreenWorkArea? GetCurrentScreenWorkArea(Window referenceWindow)
    {
        try
        {
            var screen = referenceWindow.Screens.ScreenFromWindow(referenceWindow)
                         ?? referenceWindow.Screens.Primary
                         ?? referenceWindow.Screens.All.FirstOrDefault();
            if (screen is not null)
            {
                return new ScreenWorkArea(
                    screen.WorkingArea.X,
                    screen.WorkingArea.Y,
                    screen.WorkingArea.Width,
                    screen.WorkingArea.Height,
                    screen.Scaling);
            }
        }
        catch
        {
            // ignore
        }

        return null;
    }

    public static void ApplyDialogBounds(
        Window dialog,
        Window? owner,
        double desiredWidth,
        double desiredHeight,
        double minWidth,
        double minHeight,
        bool sizeToContentHeight = false)
    {
        var refWindow = owner ?? dialog;
        var screen = GetCurrentScreenWorkArea(refWindow);
        if (screen is null)
        {
            return;
        }

        (int X, int Y, int Width, int Height)? ownerRect = null;
        if (owner is not null)
        {
            var ow = owner.ClientSize.Width > 0 ? owner.ClientSize.Width : owner.Width;
            var oh = owner.ClientSize.Height > 0 ? owner.ClientSize.Height : owner.Height;
            if (double.IsFinite(ow) && ow > 0 && double.IsFinite(oh) && oh > 0)
            {
                var scale = screen.SafeScaling;
                ownerRect = (
                    owner.Position.X,
                    owner.Position.Y,
                    (int)Math.Ceiling((ow + WindowBoundsHelper.ChromeMarginHorizontal) * scale),
                    (int)Math.Ceiling((oh + WindowBoundsHelper.ChromeMarginVertical) * scale));
            }
        }

        var placement = WindowBoundsHelper.ResolveDialogPlacement(
            screen,
            desiredWidth,
            desiredHeight,
            minWidth,
            minHeight,
            ownerRect);

        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.MinWidth = placement.MinWidth;
        dialog.Width = placement.Width;

        if (sizeToContentHeight)
        {
            dialog.MaxHeight = placement.Height;
            dialog.Position = new PixelPoint(placement.X, placement.Y);
            dialog.Opened += (_, _) => ClampDialogAfterOpen(dialog, screen, ownerRect);
        }
        else
        {
            dialog.MinHeight = placement.MinHeight;
            dialog.Height = placement.Height;
            dialog.Position = new PixelPoint(placement.X, placement.Y);
        }
    }

    private static void ClampDialogAfterOpen(
        Window dialog,
        ScreenWorkArea screen,
        (int X, int Y, int Width, int Height)? ownerRect)
    {
        var actualW = dialog.ClientSize.Width > 0 ? dialog.ClientSize.Width : dialog.Width;
        var actualH = dialog.ClientSize.Height > 0 ? dialog.ClientSize.Height : dialog.Bounds.Height;
        if (!double.IsFinite(actualW) || actualW <= 0 || !double.IsFinite(actualH) || actualH <= 0)
        {
            return;
        }

        var placement = WindowBoundsHelper.ResolveDialogPlacement(
            screen,
            actualW,
            actualH,
            Math.Min(dialog.MinWidth, actualW),
            Math.Min(dialog.MinHeight, actualH),
            ownerRect);
        dialog.Position = new PixelPoint(placement.X, placement.Y);
    }
}
