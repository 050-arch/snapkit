using Ta.Core.Capture;
using Ta.LongSession;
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
    public const int Margin = HudPlacement.Margin;

    public static (int X, int Y) Place(RectD selection, RectD workArea) =>
        HudPlacement.PlaceBar(selection, workArea, Width, Height);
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
    private int _pressed = -1;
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
            var (x, y) = RecordingHudLayout.Place(_selection.GlobalRect, HudPlacement.WorkAreaFor(_selection.GlobalRect));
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

            case Native.WM_LBUTTONDOWN:
                _pressed = Hit(ToPoint(lParam));
                return IntPtr.Zero;

            // 按下和松开在同一个按钮上才算点。截图工具栏按下就启动，这个条会立刻出现在鼠标下面，
            // 松手那一下不能算成点了“取消”。
            case Native.WM_LBUTTONUP:
                var hit = Hit(ToPoint(lParam));
                var clicked = hit >= 0 && hit == _pressed;
                _pressed = -1;
                if (clicked)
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

    // BGR
    private const uint Red = 0x003C3CFF;
    private const uint DimRed = 0x0024247A;
    private const uint Orange = 0x0000A5FF;
    private const uint Green = 0x0060C107;      // #07C160（微信绿）
    private const uint GreenHover = 0x0050A006;
}

/// <summary>录制区域外围的红色细框：告诉用户正在录哪一块。</summary>
public sealed class RecordingFrameWindow : RegionFrameWindow
{
    public RecordingFrameWindow(CaptureSelection selection)
        : base("SnapkitRecordingFrame", selection.GlobalRect, 0x003C3CFF)
    {
    }

    protected override string ThreadName => "录屏区域边框";
}
