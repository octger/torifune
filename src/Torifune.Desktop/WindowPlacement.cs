using System;
using Avalonia;

namespace Torifune.Desktop;

internal readonly record struct WindowSizeLimits(double MinWidth, double MinHeight, double MaxWidth, double MaxHeight);

internal static class WindowPlacement
{
    private const double ScreenMargin = 24;

    internal static WindowSizeLimits FitClientSize(Size designMinimum, PixelRect workingArea, double scaling, Size frame)
    {
        // Screen.WorkingArea is in physical pixels, while window sizes are in DIPs.
        var area = workingArea.ToRect(scaling);
        var maxWidth = Math.Max(1, area.Width - frame.Width - ScreenMargin);
        var maxHeight = Math.Max(1, area.Height - frame.Height - ScreenMargin);
        return new WindowSizeLimits(
            Math.Min(designMinimum.Width, maxWidth),
            Math.Min(designMinimum.Height, maxHeight),
            maxWidth,
            maxHeight);
    }

    // SizeToContent grows the window downward, so pull it back up when its bottom leaves the working area.
    internal static PixelPoint KeepBottomInside(PixelRect window, PixelRect workingArea) =>
        new(window.X, Math.Max(workingArea.Y, Math.Min(window.Y, workingArea.Bottom - window.Height)));
}
