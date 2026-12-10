using Ta.Core.Capture;

namespace Ta.Platform.Overlay;

/// <summary>
/// 覆盖层结果。
///
/// 对应 Mac 版 CaptureCoordinator 的 CaptureOutcome：
/// 取消**不产生文件、也不修改剪贴板** —— 这是产品承诺，必须保持。
/// </summary>
public readonly record struct OverlayOutcome
{
    public bool WasCancelled { get; private init; }

    /// <summary>屏幕像素坐标下的选区。取消时为零矩形。</summary>
    public RectD Selection { get; private init; }

    /// <summary>
    /// 触发方式。对应 Mac 版的几条等价路径：
    ///   · <see cref="OverlayTrigger.Drag"/> —— 拖拽框选
    ///   · <see cref="OverlayTrigger.EnterKey"/> —— Return / 小键盘 Enter（Mac 映射为 copyImage）
    ///   · <see cref="OverlayTrigger.Cancelled"/> —— Esc / 右键
    /// </summary>
    /// <summary>用户在操作栏点选的动作索引（null = 未用操作栏）。由宿主映射回动作枚举。</summary>
    public int? ToolbarActionIndex { get; private init; }

    public OverlayTrigger Trigger { get; private init; }

    /// <summary>
    /// 选区上画的标注（snapkit M3a），坐标是选区内局部的覆盖层客户区像素；没有标注时为空。
    /// 宿主按“输出图宽 / 选区宽”缩放后渲染进最终图片。
    /// </summary>
    public IReadOnlyList<Ta.Core.Agent.AnnotationOperation> Annotations =>
        _annotations ?? Array.Empty<Ta.Core.Agent.AnnotationOperation>();

    private IReadOnlyList<Ta.Core.Agent.AnnotationOperation>? _annotations { get; init; }

    public static OverlayOutcome Cancelled() => new()
    {
        WasCancelled = true,
        Trigger = OverlayTrigger.Cancelled,
    };

    public static OverlayOutcome Selected(
        RectD rect,
        OverlayTrigger trigger,
        int? toolbarActionIndex = null,
        IReadOnlyList<Ta.Core.Agent.AnnotationOperation>? annotations = null) => new()
    {
        Selection = rect,
        Trigger = trigger,
        ToolbarActionIndex = toolbarActionIndex,
        _annotations = annotations,
    };

    public override string ToString() => WasCancelled
        ? "已取消"
        : $"({Selection.X:F0}, {Selection.Y:F0}) {Selection.Width:F0}×{Selection.Height:F0} [{Trigger}]";
}

public enum OverlayTrigger
{
    Drag,
    EnterKey,
    Cancelled,
}

/// <summary>覆盖层启动参数。</summary>
public sealed class OverlayOptions
{
    /// <summary>遮罩不透明度，0–255。对应 Mac 的黑色 0.42 遮罩。</summary>
    public byte DimAlpha { get; init; } = 190;

    /// <summary>
    /// 是否显示操作栏。对应 Mac: showsActionToolbar —— 只有通用截图模式为 true。
    /// 快捷键直达的模式为 false，此时 Enter 键也不被接受。
    /// </summary>
    public bool ShowsActionToolbar { get; init; }

    /// <summary>
    /// 是否排除自身出屏幕捕获。对应 Mac 的 excludedWindowIDs；
    /// Windows 用 WDA_EXCLUDEFROMCAPTURE 一行解决。
    /// </summary>
    public bool ExcludeSelfFromCapture { get; init; } = true;

    /// <summary>预设选区。仅供 UI 冒烟测试使用，正常流程为 null。</summary>
    public RectD? PresetSelection { get; init; }

    /// <summary>
    /// 冻结帧（显示器物理像素）。非 null 时覆盖层绘制冻结画面：选区外按 <see cref="DimAlpha"/>
    /// 压暗、选区内原亮度（snapkit M1，对标微信）。null 时保持上游行为。
    /// </summary>
    public Ta.Core.Imaging.RgbaBitmap? FrozenFrame { get; init; }

    /// <summary>
    /// 窗口吸附目标（屏幕坐标，Z 序从上到下）。用 Task 是因为枚举窗口要逐个查进程信息，
    /// 放在后台与整屏冻结并行，不拖慢唤起；覆盖层在结果到达后才启用吸附（snapkit M2）。
    /// </summary>
    public Task<IReadOnlyList<PixelRect>>? SnapTargets { get; init; }

    /// <summary>
    /// 操作栏按钮。ShowsActionToolbar 为 true 且此表非空时：
    /// 选区确定后不立即结束，而是在选区旁浮出操作栏等待点选。
    /// 动作索引由宿主（应用层）定义并负责映射回具体动作枚举（snapkit M2b 起为图标按钮）。
    /// </summary>
    public IReadOnlyList<ToolbarItem>? ToolbarItems { get; init; }

    /// <summary>
    /// Ctrl+S 对应的动作索引（snapkit M4：快速保存到默认目录）。null 时 Ctrl+S 不归覆盖层处理。
    /// </summary>
    public int? QuickSaveAction { get; init; }

    /// <summary>写字的样子：上次用的字体、字号、颜色。null 用默认的。</summary>
    public TextStyle? TextStyle { get; init; }

    /// <summary>
    /// 标注渲染器（snapkit M3a）：(选区原图, 标注) → 带标注的图。由宿主注入 Ta 现有的配方渲染器，
    /// 覆盖层用它渲染已提交的标注，保证屏幕上看到的与最终输出逐像素一致。
    /// （Ta.Annotation 依赖 Ta.Platform，这里不能反向引用，只能注入。）
    /// null 时工具栏里的标注工具不可用。
    /// </summary>
    public Func<Ta.Core.Imaging.RgbaBitmap, IReadOnlyList<Ta.Core.Agent.AnnotationOperation>, Ta.Core.Imaging.RgbaBitmap>? AnnotationRenderer { get; init; }
}

/// <summary>
/// 覆盖层运行期间的可观测状态，供诊断与自动回归。
///
/// 用记录类型以便在生命周期各节点用 with 表达式派生新值，
/// 同时保留一个可变标记（钩子回调可能在任意时刻发生）。
/// </summary>
public sealed record OverlayDiagnostics
{
    /// <summary>显示覆盖层之前的前台窗口句柄。</summary>
    public IntPtr ForegroundBefore { get; init; }

    /// <summary>覆盖层显示后的前台窗口句柄。</summary>
    public IntPtr ForegroundDuring { get; init; }

    /// <summary>覆盖层关闭后的前台窗口句柄。</summary>
    public IntPtr ForegroundAfter { get; init; }

    /// <summary>低级键盘钩子是否安装成功。</summary>
    public bool KeyboardHookInstalled { get; init; }

    /// <summary>
    /// 是否曾通过钩子收到按键 —— 证明窗口未被激活也能收到输入。
    /// 由钩子回调设置，可能在任何线程发生，故用可变字段。
    /// </summary>
    public bool SawKeyViaHook { get; set; }

    /// <summary>
    /// 焦点是否被抢。true 表示全程未抢焦点 —— 这是整个覆盖层方案的核心前提，
    /// 也是唯一能自动回归验证的那一项。
    /// </summary>
    public bool FocusPreserved =>
        ForegroundDuring == ForegroundBefore && ForegroundAfter == ForegroundBefore;
}
