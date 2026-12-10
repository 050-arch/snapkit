using Ta.Core.Capture;
using Ta.LongSession.Win32;

namespace Ta.LongSession;

/// <summary>
/// 长截图时屏幕上的三样东西：选区蓝框、旁边的实时预览、带按钮的控制条。
/// 都不抢焦点、不会被截进长图。
/// </summary>
public sealed class LongCaptureHud : ILongCaptureHud, IDisposable
{
    private const uint Blue = 0x00E66E00; // #006EE6（BGR）

    private LongCaptureBar? _bar;
    private LongCapturePreviewWindow? _preview;
    private RegionFrameWindow? _frame;

    public event Action<HudButton>? ButtonPressed;

    public void Start(CaptureSelection selection)
    {
        Close();

        _frame = new RegionFrameWindow("SnapkitLongCaptureFrame", selection.GlobalRect, Blue);
        _preview = new LongCapturePreviewWindow(selection.GlobalRect);
        _bar = new LongCaptureBar(selection.GlobalRect);
        _bar.ButtonPressed += button => ButtonPressed?.Invoke(button);

        _frame.Start();
        _preview.Start();
        _bar.Start();
    }

    public void Update(LongCaptureHudState state)
    {
        if (state.Preview is { } image)
        {
            _preview?.SetImage(image);
        }

        _bar?.Update(state);
    }

    public void Close()
    {
        foreach (var window in new UiThreadWindow?[] { _bar, _preview, _frame })
        {
            window?.Close();
        }

        _bar = null;
        _preview = null;
        _frame = null;
    }

    public void Dispose() => Close();

    /// <summary>控制条上的大字：告诉用户现在该做什么。</summary>
    public static string TitleFor(LongCaptureHint hint) => hint switch
    {
        LongCaptureHint.ScrollDown => "滚动鼠标滚轮，慢慢往下翻",
        LongCaptureHint.Growing => "接着往下翻，截够了点“完成”",
        LongCaptureHint.LostTrack => "没接上，往回滚一点再慢慢往下",
        LongCaptureHint.AutoScrolling => "正在自动往下滚…",
        LongCaptureHint.AutoWaitingForCursor => "把鼠标移回蓝框里，继续自动滚",
        LongCaptureHint.ReachedBottom => "已经到底了，点“完成”",
        _ => string.Empty,
    };

    /// <summary>大字下面的小字。</summary>
    public static string DetailFor(LongCaptureHudState state) => state.Hint == LongCaptureHint.ScrollDown
        ? "旁边的小图会实时显示截到的内容"
        : $"已截 {state.PixelHeight} 像素高";
}

/// <summary>长截图控制条：一句提示 + 自动滚动 / 取消 / 完成。</summary>
internal sealed class LongCaptureBar : UiThreadWindow
{
    public const int Width = 500;
    public const int Height = 60;
    private const int CornerRadius = 10;
    private const int ButtonHeight = 32;

    private readonly RectD _selection;
    private readonly Native.RECT _autoButton;
    private readonly Native.RECT _cancelButton;
    private readonly Native.RECT _finishButton;
    private volatile LongCaptureHudState _state = new();
    private PixelCanvas? _canvas;
    private IntPtr _fontTitle;
    private IntPtr _fontDetail;
    private IntPtr _fontButton;
    private int _hover = -1;
    private int _pressed = -1;

    public LongCaptureBar(RectD selection) : base("SnapkitLongCaptureBar")
    {
        _selection = selection;

        var top = (Height - ButtonHeight) / 2;
        var bottom = top + ButtonHeight;
        _finishButton = new Native.RECT(Width - 12 - 68, top, Width - 12, bottom);
        _cancelButton = new Native.RECT(_finishButton.left - 8 - 56, top, _finishButton.left - 8, bottom);
        _autoButton = new Native.RECT(_cancelButton.left - 8 - 80, top, _cancelButton.left - 8, bottom);
    }

    public event Action<HudButton>? ButtonPressed;

    /// <summary>最近一次画好的画面（测试看外观用）。</summary>
    internal PixelCanvas? Canvas => _canvas;

    protected override string ThreadName => "长截图控制条";

    protected override uint Style => Native.WS_POPUP;

    protected override uint ExStyle =>
        Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_LAYERED;

    protected override (int Left, int Top, int Width, int Height) Placement
    {
        get
        {
            var (x, y) = HudPlacement.PlaceBar(_selection, HudPlacement.WorkAreaFor(_selection), Width, Height);
            return (x, y, Width, Height);
        }
    }

    public void Update(LongCaptureHudState state)
    {
        _state = state;
        Post(Native.WM_APP_UPDATE);
    }

    protected override void OnCreated()
    {
        _canvas = new PixelCanvas();
        _canvas.Resize(Width, Height);
        _fontTitle = MakeFont(15, 600);
        _fontDetail = MakeFont(12, 400);
        _fontButton = MakeFont(13, 500);
        Render();

        // 控制条若被截进画面，会永久烙进长图，所以从机制上排除捕获。
        Native.SetWindowDisplayAffinity(Hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        Native.ShowWindow(Hwnd, Native.SW_SHOWNOACTIVATE);
    }

    protected override void OnClosing()
    {
        foreach (var font in new[] { _fontTitle, _fontDetail, _fontButton })
        {
            if (font != IntPtr.Zero)
            {
                Native.DeleteObject(font);
            }
        }

        _fontTitle = _fontDetail = _fontButton = IntPtr.Zero;
        _canvas?.Dispose();
        _canvas = null;
    }

    protected override IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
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
                    ButtonPressed?.Invoke((HudButton)hit);
                }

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

        var state = _state;
        canvas.Clear(Native.PanelBackdrop);

        var textRight = _autoButton.left - 8;
        var titleColor = state.Hint is LongCaptureHint.LostTrack or LongCaptureHint.AutoWaitingForCursor
            ? Orange
            : Native.TextPrimary;
        DrawText(canvas, _fontTitle, titleColor, new Native.RECT(16, 9, textRight, 31),
            LongCaptureHud.TitleFor(state.Hint), Native.DT_LEFT | Native.DT_VCENTER | Native.DT_SINGLELINE);
        DrawText(canvas, _fontDetail, Native.TextSecondary, new Native.RECT(16, 32, textRight, 52),
            LongCaptureHud.DetailFor(state), Native.DT_LEFT | Native.DT_VCENTER | Native.DT_SINGLELINE);

        DrawButton(canvas, HudButton.AutoScroll, _autoButton, state.IsAutoScrolling ? "停止滚动" : "自动滚动");
        DrawButton(canvas, HudButton.Cancel, _cancelButton, "取消");
        DrawButton(canvas, HudButton.Finish, _finishButton, "完成");

        canvas.CommitLayered(Hwnd, CornerRadius, Native.HudAlpha);
    }

    private void DrawButton(PixelCanvas canvas, HudButton button, Native.RECT rect, string label)
    {
        var hovered = _hover == (int)button;
        var fill = button == HudButton.Finish
            ? (hovered ? GreenHover : Green)
            : (hovered ? 0x00423C36u : 0x00332E2Au);
        canvas.FillRoundRect(rect, 6, fill);
        DrawText(canvas, _fontButton, 0x00FFFFFFu, rect, label,
            Native.DT_CENTER | Native.DT_VCENTER | Native.DT_SINGLELINE);
    }

    private int Hit(Native.POINT point)
    {
        if (_autoButton.Contains(point))
        {
            return (int)HudButton.AutoScroll;
        }

        if (_cancelButton.Contains(point))
        {
            return (int)HudButton.Cancel;
        }

        if (_finishButton.Contains(point) && _state.FinishEnabled)
        {
            return (int)HudButton.Finish;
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
    private const uint Orange = 0x0000A5FF;
    private const uint Green = 0x0060C107;      // #07C160（微信绿）
    private const uint GreenHover = 0x0050A006;
}
