using System.Runtime.InteropServices;
using Ta.Core.Capture;
using Ta.LongSession.Win32;

namespace Ta.Recording;

/// <summary>录屏控制条上的按钮。</summary>
public enum RecordingHudButton
{
    Pause,
    Finish,
    Cancel,
}

/// <summary>录屏控制条的摆放（纯函数，可单测）。</summary>
public static class RecordingHudLayout
{
    public const int Width = 300;
    public const int Height = 40;
    public const int Margin = 10;

    /// <summary>
    /// 选区下方居中；下方放不下放上方；上下都放不下（接近全屏）时放进选区底部内侧。
    /// 水平方向夹在工作区内。控制条本身不会被录进去（排除捕获），放在选区内侧也不影响视频。
    /// </summary>
    public static (int X, int Y) Place(RectD selection, RectD workArea)
    {
        var x = selection.X + (selection.Width - Width) / 2;
        x = Math.Clamp(x, workArea.X + 4, Math.Max(workArea.X + 4, workArea.MaxX - Width - 4));

        var below = selection.MaxY + Margin;
        var above = selection.Y - Margin - Height;
        double y;
        if (below + Height <= workArea.MaxY)
        {
            y = below;
        }
        else if (above >= workArea.Y)
        {
            y = above;
        }
        else
        {
            y = Math.Min(selection.MaxY, workArea.MaxY) - Margin - Height;
        }

        return ((int)Math.Round(x), (int)Math.Round(y));
    }
}

/// <summary>
/// 录屏控制条：红点 + 计时 + 暂停/继续 + 完成 + 取消（snapkit V2）。
/// 深色圆角小条，与长截图 HUD 同一套绘制；不抢焦点，不进录屏画面。
/// </summary>
public sealed class RecordingHud : UiThreadWindow
{
    private const int CornerRadius = 10;
    private const int ButtonHeight = 28;
    private static readonly IntPtr TickTimer = new(1);

    private readonly CaptureSelection _selection;
    private readonly Func<(TimeSpan Elapsed, bool Paused)> _state;
    private PixelCanvas? _canvas;
    private IntPtr _fontTime;
    private IntPtr _fontButton;
    private int _hover = -1;
    private bool _blink;

    private readonly Native.RECT _pauseButton;
    private readonly Native.RECT _finishButton;
    private readonly Native.RECT _cancelButton;

    public RecordingHud(CaptureSelection selection, Func<(TimeSpan Elapsed, bool Paused)> state)
        : base("SnapkitRecordingHud")
    {
        _selection = selection;
        _state = state;

        var top = (RecordingHudLayout.Height - ButtonHeight) / 2;
        var right = RecordingHudLayout.Width - 6;
        _cancelButton = new Native.RECT(right - 52, top, right, top + ButtonHeight);
        _finishButton = new Native.RECT(_cancelButton.left - 6 - 64, top, _cancelButton.left - 6, top + ButtonHeight);
        _pauseButton = new Native.RECT(_finishButton.left - 6 - 56, top, _finishButton.left - 6, top + ButtonHeight);
    }

    public event Action<RecordingHudButton>? ButtonPressed;

    protected override string ThreadName => "录屏控制条";

    protected override uint Style => Native.WS_POPUP;

    protected override uint ExStyle =>
        Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_LAYERED;

    protected override (int Left, int Top, int Width, int Height) Placement
    {
        get
        {
            var (x, y) = RecordingHudLayout.Place(_selection.GlobalRect, WorkAreaFor(_selection.GlobalRect));
            return (x, y, RecordingHudLayout.Width, RecordingHudLayout.Height);
        }
    }

    /// <summary>计时、暂停状态变化后刷新（任意线程可调）。</summary>
    public void Refresh() => Post(Native.WM_APP_UPDATE);

    protected override void OnCreated()
    {
        _canvas = new PixelCanvas();
        _canvas.Resize(RecordingHudLayout.Width, RecordingHudLayout.Height);
        _fontTime = MakeFont(15, 600);
        _fontButton = MakeFont(12, 500);

        Render();
        Native.SetWindowDisplayAffinity(Hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        Native.ShowWindow(Hwnd, Native.SW_SHOWNOACTIVATE);
        Native.SetTimer(Hwnd, TickTimer, 500, IntPtr.Zero);
    }

    protected override void OnClosing()
    {
        Native.KillTimer(Hwnd, TickTimer);
        foreach (var font in new[] { _fontTime, _fontButton })
        {
            if (font != IntPtr.Zero)
            {
                Native.DeleteObject(font);
            }
        }

        _fontTime = _fontButton = IntPtr.Zero;
        _canvas?.Dispose();
        _canvas = null;
    }

    protected override IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case Native.WM_TIMER:
                _blink = !_blink;
                Render();
                return IntPtr.Zero;

            case Native.WM_APP_UPDATE:
                Render();
                return IntPtr.Zero;

            case Native.WM_MOUSEMOVE:
                var hover = Hit(ToPoint(lParam));
                if (hover != _hover)
                {
                    _hover = hover;
                    Render();
                }

                Native.SetCursor(Native.LoadCursor(IntPtr.Zero, hover >= 0 ? Native.IDC_HAND : Native.IDC_ARROW));
                return IntPtr.Zero;

            case Native.WM_SETCURSOR:
                return new IntPtr(1);

            case Native.WM_LBUTTONUP:
                var hit = Hit(ToPoint(lParam));
                if (hit >= 0)
                {
                    ButtonPressed?.Invoke((RecordingHudButton)hit);
                    Render();
                }

                return IntPtr.Zero;

            case Native.WM_PAINT:
                Render();
                Native.BeginPaint(hwnd, out var ps);
                Native.EndPaint(hwnd, in ps);
                return IntPtr.Zero;

            case Native.WM_ERASEBKGND:
                return IntPtr.Zero;
        }

        return Native.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void Render()
    {
        if (_canvas is not { } canvas)
        {
            return;
        }

        var (elapsed, paused) = _state();
        var full = new Native.RECT(0, 0, RecordingHudLayout.Width, RecordingHudLayout.Height);
        canvas.Clear(Native.PanelBackdrop);
        canvas.FrameRect(full, Native.PanelStroke, 1);

        // 录制中红点闪烁，暂停时常亮橙点。
        var dotColor = paused ? Orange : (_blink ? DimRed : Red);
        var brush = Native.CreateSolidBrush(dotColor);
        var oldBrush = Native.SelectObject(canvas.Hdc, brush);
        var pen = Native.CreatePen(Native.PS_SOLID, 1, dotColor);
        var oldPen = Native.SelectObject(canvas.Hdc, pen);
        var cy = RecordingHudLayout.Height / 2;
        Native.Ellipse(canvas.Hdc, 14, cy - 5, 24, cy + 5);
        Native.SelectObject(canvas.Hdc, oldPen);
        Native.SelectObject(canvas.Hdc, oldBrush);
        Native.DeleteObject(pen);
        Native.DeleteObject(brush);

        DrawText(canvas, _fontTime, Native.TextPrimary,
            new Native.RECT(32, 0, _pauseButton.left - 4, RecordingHudLayout.Height),
            RecordingClock.Format(elapsed) + (paused ? "  已暂停" : ""),
            Native.DT_LEFT | Native.DT_VCENTER | Native.DT_SINGLELINE);

        DrawButton(canvas, (int)RecordingHudButton.Pause, _pauseButton, paused ? "继续" : "暂停", accent: false);
        DrawButton(canvas, (int)RecordingHudButton.Finish, _finishButton, "完成", accent: true);
        DrawButton(canvas, (int)RecordingHudButton.Cancel, _cancelButton, "取消", accent: false);

        canvas.CommitLayered(Hwnd, CornerRadius, Native.HudAlpha);
    }

    private void DrawButton(PixelCanvas canvas, int index, Native.RECT rect, string label, bool accent)
    {
        var hovered = _hover == index;
        var fill = accent
            ? (hovered ? GreenHover : Green)
            : (hovered ? 0x00423C36u : 0x00332E2Au);
        canvas.FillRoundRect(rect, 6, fill);
        DrawText(canvas, _fontButton, 0x00FFFFFFu, rect, label,
            Native.DT_CENTER | Native.DT_VCENTER | Native.DT_SINGLELINE);
    }

    private int Hit(Native.POINT p)
    {
        if (_pauseButton.Contains(p))
        {
            return (int)RecordingHudButton.Pause;
        }

        if (_finishButton.Contains(p))
        {
            return (int)RecordingHudButton.Finish;
        }

        if (_cancelButton.Contains(p))
        {
            return (int)RecordingHudButton.Cancel;
        }

        return -1;
    }

    private static Native.POINT ToPoint(IntPtr lParam)
    {
        var value = lParam.ToInt64();
        return new Native.POINT((short)(value & 0xFFFF), (short)((value >> 16) & 0xFFFF));
    }

    private static IntPtr MakeFont(int height, int weight) => Native.CreateFontW(
        -height, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, "Microsoft YaHei");

    private static void DrawText(PixelCanvas canvas, IntPtr font, uint color, Native.RECT rect, string text, uint format)
    {
        var oldFont = Native.SelectObject(canvas.Hdc, font);
        var oldBk = Native.SetBkMode(canvas.Hdc, Native.TRANSPARENT);
        var oldColor = Native.SetTextColor(canvas.Hdc, color);
        var r = rect;
        Native.DrawTextW(canvas.Hdc, text, text.Length, ref r, format | Native.DT_NOPREFIX);
        Native.SetTextColor(canvas.Hdc, oldColor);
        Native.SetBkMode(canvas.Hdc, oldBk);
        Native.SelectObject(canvas.Hdc, oldFont);
    }

    /// <summary>选区所在显示器的工作区（不含任务栏）。</summary>
    internal static RectD WorkAreaFor(RectD selection)
    {
        var monitor = Native.MonitorFromRect(
            new Native.RECT(
                (int)Math.Round(selection.MinX), (int)Math.Round(selection.MinY),
                (int)Math.Round(selection.MaxX), (int)Math.Round(selection.MaxY)),
            Native.MONITOR_DEFAULTTONEAREST);
        var info = Native.MONITORINFO.Create();
        return monitor != IntPtr.Zero && Native.GetMonitorInfo(monitor, ref info)
            ? new RectD(info.rcWork.left, info.rcWork.top, info.rcWork.Width, info.rcWork.Height)
            : new RectD(0, 0, 1920, 1040);
    }

    // BGR
    private const uint Red = 0x003C3CFF;
    private const uint DimRed = 0x0024247A;
    private const uint Orange = 0x0000A5FF;
    private const uint Green = 0x0060C107;      // #07C160（微信绿）
    private const uint GreenHover = 0x0050A006;
}

/// <summary>
/// 录制区域外围的红色细框：告诉用户正在录哪一块。鼠标穿透、不进录屏画面。
/// 用窗口区域（外框减内框）做成空心框，内部是真的「没有窗口」，不挡任何点击。
/// </summary>
public sealed class RecordingFrameWindow : UiThreadWindow
{
    private const int Thickness = 2;
    private readonly CaptureSelection _selection;

    public RecordingFrameWindow(CaptureSelection selection) : base("SnapkitRecordingFrame")
    {
        _selection = selection;
    }

    protected override string ThreadName => "录屏区域边框";

    protected override uint Style => Native.WS_POPUP;

    protected override uint ExStyle =>
        Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_LAYERED | WS_EX_TRANSPARENT;

    protected override (int Left, int Top, int Width, int Height) Placement
    {
        get
        {
            var r = _selection.GlobalRect;
            var left = (int)Math.Floor(r.X) - Thickness;
            var top = (int)Math.Floor(r.Y) - Thickness;
            var right = (int)Math.Ceiling(r.MaxX) + Thickness;
            var bottom = (int)Math.Ceiling(r.MaxY) + Thickness;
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
                var brush = Native.CreateSolidBrush(0x003C3CFF);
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
