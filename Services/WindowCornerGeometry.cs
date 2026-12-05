using System;

namespace SNNUAutoLogin.Services;

internal readonly record struct RoundedWindowRegion(int Left, int Top, int Right, int Bottom, int Diameter);

internal readonly record struct ResizeBorderRects(DockRect Left, DockRect Right, DockRect Bottom, bool Valid);

internal static class WindowCornerGeometry
{
    public const int LogicalCornerRadius = 8;
    public const int LogicalResizeBorder = 5;

    public static bool ShouldUseCustomRounding(int osBuild) => osBuild > 0 && osBuild < 22000;

    public static RoundedWindowRegion? ComputeRegion(
        DockRect windowRect,
        DockRect? extendedFrameRect,
        double dpiScale,
        bool isMaximized)
    {
        if (isMaximized || windowRect.Width <= 0 || windowRect.Height <= 0)
            return null;

        int left = 0;
        int top = 0;
        int right = windowRect.Width;
        int bottom = windowRect.Height;

        if (extendedFrameRect is { Width: > 0, Height: > 0 } frame
            && frame.X >= windowRect.X - 1
            && frame.Y >= windowRect.Y - 1
            && frame.Right <= windowRect.Right + 1
            && frame.Bottom <= windowRect.Bottom + 1)
        {
            left = Math.Max(0, frame.X - windowRect.X);
            top = Math.Max(0, frame.Y - windowRect.Y);
            right = Math.Min(windowRect.Width, frame.Right - windowRect.X);
            bottom = Math.Min(windowRect.Height, frame.Bottom - windowRect.Y);
        }

        int width = right - left;
        int height = bottom - top;
        if (width <= 0 || height <= 0)
            return null;

        double scale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        int radius = Math.Max(4, (int)Math.Round(LogicalCornerRadius * scale));
        int diameter = Math.Min(radius * 2, Math.Min(width, height));
        return new RoundedWindowRegion(left, top, right, bottom, diameter);
    }

    public static ResizeBorderRects ComputeResizeBorders(
        int clientWidth,
        int clientHeight,
        int titleBarHeightPx,
        double dpiScale,
        bool isMaximized)
    {
        if (isMaximized)
            return new ResizeBorderRects(default, default, default, false);

        double scale = dpiScale > 0 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        int border = Math.Max(4, (int)Math.Round(LogicalResizeBorder * scale));
        int top = Math.Max(0, titleBarHeightPx);

        if (clientWidth <= border * 2 || clientHeight <= top + border)
            return new ResizeBorderRects(default, default, default, false);

        var leftRect = new DockRect(0, top, border, clientHeight - top);
        var rightRect = new DockRect(clientWidth - border, top, border, clientHeight - top);
        var bottomRect = new DockRect(border, clientHeight - border, clientWidth - border * 2, border);
        return new ResizeBorderRects(leftRect, rightRect, bottomRect, true);
    }
}
