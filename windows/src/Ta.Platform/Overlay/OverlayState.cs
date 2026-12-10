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

    // ── 标注（snapkit M3a）──

    public AnnotationSession Annotations { get; } = new();

    /// <summary>
    /// 标注是否可用：需要宿主注入渲染器，且有冻结帧（标注层画在冻结帧背景上）。
    /// </summary>
    public bool AnnotationsEnabled =>
        Options.AnnotationRenderer is not null && Options.FrozenFrame is not null && Backdrop is not null;

    /// <summary>当前工具的二级栏布局；没有选中工具或工具栏不可见时为 null。</summary>
    public OptionsBarLayout? OptionsBar
    {
        get
        {
            if (Toolbar is not { } toolbar || Annotations.ActiveTool is not { } tool)
            {
                return null;
            }

            var index = Options.ToolbarItems!.ToList().FindIndex(i => i.Tool == tool);
            if (index < 0)
            {
                return null;
            }

            // 马赛克的“色块”位置放四档力度；表情的“色块”位置放 emoji 选择；其余工具放调色板。
            var colors = tool switch
            {
                AnnotationTool.Mosaic => AnnotationSession.MosaicBlocks.Count,
                AnnotationTool.Emoji => AnnotationSession.EmojiPalette.Count,
                _ => AnnotationSession.Palette.Count,
            };
            return OptionsBarLayout.Compute(toolbar, toolbar.Buttons[index], colors, ScreenWidth, ScreenHeight, tool);
        }
    }

    public int OptionsHoverSize { get; set; } = -1;

    public int OptionsHoverColor { get; set; } = -1;

    public OptionsPart? OptionsHoverPart { get; set; }

    /// <summary>二级栏弹出的小菜单（字体、字号、更多颜色）；没开时为 null。</summary>
    public OptionsMenu? Menu { get; set; }

    /// <summary>马赛克实时预览用的纹理：选区整块像素化后的图（客户区像素），首次用马赛克时生成。</summary>
    public System.Drawing.TextureBrush? MosaicPreview { get; set; }

    /// <summary>预览是按哪档力度做的。</summary>
    public int MosaicPreviewStrength { get; set; }

    public System.Drawing.Bitmap? MosaicPreviewImage { get; set; }

    /// <summary>正在输入的文字框（snapkit M3b）；没有时为 null。</summary>
    public TextInputBox? TextInput { get; set; }

    /// <summary>正在用鼠标在文字里选字：从第几个字开始拖的。</summary>
    public int? TextSelectAnchor { get; set; }

    /// <summary>上次打字或动光标的时刻，光标从这时起重新闪。</summary>
    public long CaretSince { get; set; }

    /// <summary>画在屏幕上的那段文字（正在写、拖动或拉大小的），没变就不重画。</summary>
    public (Ta.Core.Agent.AnnotationOperation Op, System.Drawing.Bitmap Image, System.Drawing.RectangleF At)? TextImage { get; set; }

    /// <summary>
    /// 本次会话是否用过文字框。文字框会把前台抢过来，截图结束时要把前台还给原来的应用。
    /// </summary>
    public bool TookForeground { get; set; }

    /// <summary>拖动选中标注时的起点（客户区坐标）。</summary>
    public Native.POINT MoveStart { get; set; }

    public bool IsTextEditing => TextInput?.IsOpen == true;

    /// <summary>冻结帧像素 / 覆盖层客户区像素。100% 缩放时为 1。</summary>
    public double FrameScale => Options.FrozenFrame is { } frame ? (double)frame.Width / ScreenWidth : 1;

    /// <summary>当前选区（选区为空时返回 default）。</summary>
    public PixelRect SelectionOrEmpty => Model.Selection ?? default;

    /// <summary>当前选区换算为屏幕像素坐标；无选区时为 null。</summary>
    public Ta.Core.Capture.RectD? ScreenSelection() =>
        Model.Selection is { IsEmpty: false } r
            ? new Ta.Core.Capture.RectD(ScreenOriginX + r.Left, ScreenOriginY + r.Top, r.Width, r.Height)
            : null;
}
