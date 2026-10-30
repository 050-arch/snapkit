namespace Ta.Platform.Overlay;

/// <summary>
/// 单个覆盖层窗口的运行状态。
///
/// 对应 Mac 版 SelectionOverlayView 的那些可变属性。snapkit M2 起，选区本身（框选、吸附、
/// 拖动、拉手柄）全部交给纯逻辑的 <see cref="SelectionModel"/>，这里只保留窗口与绘制相关的部分。
/// 所有坐标均为覆盖层**客户区**坐标；只在产出结果时加上 <see cref="ScreenOriginX"/>/<see cref="ScreenOriginY"/>。
/// </summary>
internal sealed class OverlayState
{
    public required SelectionOverlay Owner { get; init; }
    public required IntPtr Hwnd { get; init; }
    public required OverlayOptions Options { get; init; }
    public required SelectionModel Model { get; init; }

    /// <summary>覆盖层左上角在屏幕坐标中的位置。</summary>
    public int ScreenOriginX { get; init; }
    public int ScreenOriginY { get; init; }
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }

    public Native.POINT Cursor { get; set; }

    /// <summary>左键按下后是否已 SetCapture（松开时释放）。</summary>
    public bool IsCapturingMouse { get; set; }

    public bool IsFinished { get; set; }

    /// <summary>冻结帧背景（snapkit M1）。null = 上游行为：实时桌面 + 整窗半透明遮罩。</summary>
    public FrozenBackdrop? Backdrop { get; set; }

    // ── 操作栏（选区确定后浮出的动作按钮排）──

    /// <summary>本次会话是否配置了操作栏（通用截图模式）。</summary>
    public bool UsesToolbar => Options.ShowsActionToolbar && Options.ToolbarItems is { Count: > 0 };

    /// <summary>操作栏当前是否可见：选区已确定且不在调整中。</summary>
    public bool ToolbarVisible => UsesToolbar && Model.Phase == SelectionPhase.Selected;

    /// <summary>当前选区下的操作栏布局；不可见时为 null。随选区变化重新计算。</summary>
    public ToolbarLayout? Toolbar => ToolbarVisible && Model.Selection is { } selection
        ? ToolbarLayout.Compute(Options.ToolbarItems!, selection, ScreenWidth, ScreenHeight)
        : null;

    /// <summary>悬停按钮索引；-1 = 无。</summary>
    public int ToolbarHover { get; set; } = -1;

    /// <summary>当前选区换算为屏幕像素坐标；无选区时为 null。</summary>
    public Ta.Core.Capture.RectD? ScreenSelection() =>
        Model.Selection is { IsEmpty: false } r
            ? new Ta.Core.Capture.RectD(ScreenOriginX + r.Left, ScreenOriginY + r.Top, r.Width, r.Height)
            : null;
}
