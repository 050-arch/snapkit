using System.Runtime.InteropServices;
using Ta.Core.Capture;
using Ta.LongSession.Win32;

namespace Ta.LongSession;

/// <summary>
/// 选区外围的细框：告诉用户正在截（录）哪一块。鼠标穿透，不进画面。
/// 用窗口区域（外框减内框）做成空心框，内部是真的「没有窗口」，不挡任何点击。
/// </summary>
public class RegionFrameWindow : UiThreadWindow
{
    private const int Thickness = 2;
    private readonly RectD _region;
    private readonly uint _bgrColor;

    public RegionFrameWindow(string className, RectD region, uint bgrColor) : base(className)
    {
        _region = region;
        _bgrColor = bgrColor;
    }

    protected override string ThreadName => "选区边框";

    protected override uint Style => Native.WS_POPUP;

    protected override uint ExStyle =>
        Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_LAYERED | WS_EX_TRANSPARENT;

    protected override (int Left, int Top, int Width, int Height) Placement
    {
        get
        {
            var left = (int)Math.Floor(_region.X) - Thickness;
            var top = (int)Math.Floor(_region.Y) - Thickness;
            var right = (int)Math.Ceiling(_region.MaxX) + Thickness;
            var bottom = (int)Math.Ceiling(_region.MaxY) + Thickness;
            return (left, top, right - left, bottom - top);
        }
    }

    protected override void OnCreated()
    {
        var (_, _, width, height) = Placement;
        var outer = Native.CreateRectRgn(0, 0, width, height);
        var inner = Native.CreateRectRgn(Thickness, Thickness, width - Thickness, height - Thickness);
        Native.CombineRgn(outer, outer, inner, RGN_DIFF);
        Native.DeleteObject(inner);
        SetWindowRgn(Hwnd, outer, true); // 系统接管区域句柄，不再释放

        Native.SetLayeredWindowAttributes(Hwnd, 0, 230, Native.LWA_ALPHA);
        Native.SetWindowDisplayAffinity(Hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        Native.ShowWindow(Hwnd, Native.SW_SHOWNOACTIVATE);
    }

    protected override IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case Native.WM_PAINT:
                var dc = Native.BeginPaint(hwnd, out var ps);
                Native.GetClientRect(hwnd, out var client);
                var brush = Native.CreateSolidBrush(_bgrColor);
                Native.FillRect(dc, in client, brush);
                Native.DeleteObject(brush);
                Native.EndPaint(hwnd, in ps);
                return IntPtr.Zero;

            case Native.WM_NCHITTEST:
                return new IntPtr(HTTRANSPARENT);
        }

        return Native.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private const uint WS_EX_TRANSPARENT = 0x0000_0020;
    private const int RGN_DIFF = 4;
    private const int HTTRANSPARENT = -1;

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
}
