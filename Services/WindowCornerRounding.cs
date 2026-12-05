using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace SNNUAutoLogin.Services;

/// <summary>
/// Windows 10 原生没有 DWM 窗口圆角：使用物理像素圆角区域（SetWindowRgn）裁剪窗口，
/// 同时通过 InputNonClientPointerSource 保留左 / 右 / 下边缘的缩放拖拽热区。
/// 最大化时自动恢复直角；Windows 11（Build &gt;= 22000）不启用。
/// </summary>
internal sealed class WindowCornerRounding
{
    private const uint DwmwaExtendedFrameBounds = 9;

    private readonly IntPtr _hwnd;
    private bool _regionInitialized;
    private RoundedWindowRegion? _lastRegion;
    private bool _bordersInitialized;
    private ResizeBorderRects _lastBorders;

    public bool Enabled { get; }
    public bool IsRoundedActive { get; private set; }

    public WindowCornerRounding(IntPtr hwnd)
    {
        _hwnd = hwnd;
        Enabled = WindowCornerGeometry.ShouldUseCustomRounding(Environment.OSVersion.Version.Build);
    }

    public void Update(AppWindow? appWindow, int titleBarHeightPx)
    {
        if (!Enabled || _hwnd == IntPtr.Zero || !IsWindow(_hwnd) || IsIconic(_hwnd))
            return;

        try
        {
            bool maximized = IsZoomed(_hwnd)
                || (appWindow?.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Maximized);

            if (!GetWindowRect(_hwnd, out var raw))
                return;

            DockRect? extendedFrame = DwmGetWindowAttribute(_hwnd, DwmwaExtendedFrameBounds, out var frame, Marshal.SizeOf<Rect>()) == 0
                ? frame.ToRect()
                : null;

            double scale = Math.Max(96u, GetDpiForWindow(_hwnd)) / 96.0;
            var region = WindowCornerGeometry.ComputeRegion(raw.ToRect(), extendedFrame, scale, maximized);

            if (!_regionInitialized || _lastRegion != region)
            {
                ApplyRegion(region);
                _regionInitialized = true;
                _lastRegion = region;
                IsRoundedActive = region is not null;
            }

            if (appWindow is not null)
            {
                var clientSize = appWindow.ClientSize;
                var borders = WindowCornerGeometry.ComputeResizeBorders(
                    clientSize.Width, clientSize.Height, titleBarHeightPx, scale, maximized);

                if (!_bordersInitialized || _lastBorders != borders)
                {
                    ApplyResizeBorders(appWindow, borders);
                    _bordersInitialized = true;
                    _lastBorders = borders;
                }
            }
        }
        catch
        {
        }
    }

    private void ApplyRegion(RoundedWindowRegion? region)
    {
        if (region is not { } r)
        {
            SetWindowRgn(_hwnd, IntPtr.Zero, true);
            return;
        }

        // GDI CreateRoundRectRgn 的 right/bottom 为开区间偏移，+1 才能保留完整右/下 1px 描边
        IntPtr hrgn = CreateRoundRectRgn(r.Left, r.Top, r.Right + 1, r.Bottom + 1, r.Diameter, r.Diameter);
        if (hrgn == IntPtr.Zero) return;

        if (SetWindowRgn(_hwnd, hrgn, true) == 0)
            DeleteObject(hrgn);
    }

    private static void ApplyResizeBorders(AppWindow appWindow, ResizeBorderRects borders)
    {
        var src = InputNonClientPointerSource.GetForWindowId(appWindow.Id);
        if (borders.Valid)
        {
            src.SetRegionRects(NonClientRegionKind.LeftBorder, new[] { ToRectInt32(borders.Left) });
            src.SetRegionRects(NonClientRegionKind.RightBorder, new[] { ToRectInt32(borders.Right) });
            src.SetRegionRects(NonClientRegionKind.BottomBorder, new[] { ToRectInt32(borders.Bottom) });
        }
        else
        {
            var empty = Array.Empty<RectInt32>();
            src.SetRegionRects(NonClientRegionKind.LeftBorder, empty);
            src.SetRegionRects(NonClientRegionKind.RightBorder, empty);
            src.SetRegionRects(NonClientRegionKind.BottomBorder, empty);
        }
    }

    private static RectInt32 ToRectInt32(DockRect r) => new(r.X, r.Y, r.Width, r.Height);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public DockRect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(
        int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, uint attribute, out Rect rect, int size);
}
