using Ta.Platform.Overlay;
using Ta.Shell.Contracts;
using Ta.Shell.Fakes;
using Ta.Core.Capture;
using Ta.Shell.Models;

// Ta.Platform 与应用层各有一个同名 OverlayTrigger，取值一一对应。
// 本文件里未限定的 OverlayTrigger 一律指应用层的那个。
using OverlayTrigger = Ta.Shell.Contracts.OverlayTrigger;
using PlatformOverlayTrigger = Ta.Platform.Overlay.OverlayTrigger;
using OverlayOutcome = Ta.Platform.Overlay.OverlayOutcome;

namespace Ta.Shell.Platform;

/// <summary>
/// 把 <c>Ta.Platform.Overlay.SelectionOverlay</c>（真 Win32 覆盖层）
/// 适配成应用层的 <see cref="ISelectionOverlay"/>。
///
/// # 为什么需要适配
///
/// <c>SelectionOverlay</c> 是<b>一次性</b>实例：它在独立线程上创建窗口、跑消息循环，
/// 完成后窗口销毁、钩子卸载（见该类 <c>Complete()</c>）。
/// 因此每次框选会话都必须新建实例 —— <see cref="Factory"/> 就是这个「每次一个新」。
///
/// 另外两处形状差异：
///   · 真覆盖层返回 <c>OverlayOutcome</c>（自带 RectD + Trigger），
///     而应用层还需要「用户在操作栏选了哪个动作」—— 当前 <c>Ta.Platform</c> 尚未提供
///     操作栏（那是另一个模块的范围），所以 <see cref="SelectionResult.SelectedAction"/>
///     暂时恒为 null，由模式配置兜底。
///   · <c>PrepareStartContext</c> 需要鼠标所在屏 + 前台应用进程，这层 Win32 采样
///     放在适配器里（应用层不直接碰 Win32）。
/// </summary>
public sealed class PlatformSelectionOverlay : ISelectionOverlay, IDisposable
{
    private SelectionOverlay? _overlay;
    private bool _disposed;

    /// <summary>
    /// 操作栏（对标微信）：标注工具 | 智能 | 撤销 / 文件 | 取消 / 完成。
    /// 动作索引 = <see cref="CaptureQuickAction"/> 枚举值，完成时原样回传由 BeginAsync 映射。
    ///
    /// snapkit M3a：标注工具直接在选区上画（不再打开独立编辑器），标注随复制/保存/钉图一起输出。
    /// 文字与表情工具在 M3b 加入（文字需要输入法，另起输入窗口）。
    /// </summary>
    private static readonly ToolbarItem[] ToolbarItems =
    {
        ToolbarItem.ForTool(AnnotationTool.Rectangle, ToolbarIcon.Rectangle, "矩形"),
        ToolbarItem.ForTool(AnnotationTool.Ellipse, ToolbarIcon.Ellipse, "椭圆"),
        ToolbarItem.ForTool(AnnotationTool.Arrow, ToolbarIcon.Arrow, "箭头"),
        ToolbarItem.ForTool(AnnotationTool.Pen, ToolbarIcon.Pen, "画笔"),
        ToolbarItem.ForTool(AnnotationTool.Mosaic, ToolbarIcon.Mosaic, "马赛克"),
        ToolbarItem.ForTool(AnnotationTool.Text, ToolbarIcon.Text, "文字"),
        ToolbarItem.ForTool(AnnotationTool.Emoji, ToolbarIcon.Emoji, "表情"),

        new(ToolbarIcon.Translate, "翻译", (int)CaptureQuickAction.TranslateText, StartsGroup: true),
        new(ToolbarIcon.ExtractText, "提取文字", (int)CaptureQuickAction.LocalOcr),
        new(ToolbarIcon.AiVision, "AI 识图", (int)CaptureQuickAction.Multimodal),
        new(ToolbarIcon.FullScreen, "截全屏（直接复制整个屏幕）", (int)CaptureQuickAction.CopyImage, WholeScreen: true),
        new(ToolbarIcon.LongCapture, "长截图（往下滚，拼成一张）", (int)CaptureQuickAction.LongCapture),
        new(ToolbarIcon.Record, "录屏（再按一次截图快捷键可结束）", (int)CaptureQuickAction.Record),
        new(ToolbarIcon.Gif, "动图（录成 GIF，再按一次截图快捷键可结束）", (int)CaptureQuickAction.RecordGif),
        new(ToolbarIcon.Beautify, "美化（开发中）", (int)CaptureQuickAction.Beautify),

        new(ToolbarIcon.Undo, "撤销（Ctrl+Z）", ToolbarItem.UndoAction, StartsGroup: true),
        new(ToolbarIcon.Save, "保存（Ctrl+S 直接存到 图片/snapkit）", (int)CaptureQuickAction.Save),
        new(ToolbarIcon.Pin, "钉在屏幕上", (int)CaptureQuickAction.Pin),

        new(ToolbarIcon.Cancel, "退出截图（Esc）", ToolbarItem.CancelAction, StartsGroup: true),
        new(ToolbarIcon.Done, "完成（Enter / 双击）", (int)CaptureQuickAction.CopyImage),
    };

    /// <summary>
    /// 覆盖层工厂。<b>每次调用返回一个新实例</b> —— 见类注释。
    /// </summary>
    public static Func<ISelectionOverlay> Factory =>
        () => new PlatformSelectionOverlay();

    public OverlayStartContext? PrepareStartContext()
    {
        var display = Ta.Shell.UI.ScreenInterop.DisplayUnderCursor();

        if (display is null)
        {
            // 拿不到鼠标所在屏时退回主屏，而不是直接失败 ——
            // 对应 Mac 版 NSScreen.main ?? NSScreen.screens.first 的兜底链。
            display = Ta.Shell.UI.ScreenInterop.EnumerateDisplays()
                .FirstOrDefault(d => d.IsPrimary);
        }

        if (display is null)
        {
            return null;
        }

        var (processId, processName) = Ta.Shell.UI.ScreenInterop.FrontmostApplication();

        return new OverlayStartContext(
            display,
            processName,
            sourceWindowTitle: null,

            // 窗口吸附（WindowSnapService）是独立子系统，此处留空：
            // 覆盖层在没有吸附目标时依然可用，只是不自动贴窗口边。
            snapTargets: Array.Empty<WindowInfo>());
    }

    public async Task<SelectionResult> BeginAsync(
        SelectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _overlay = new SelectionOverlay(new OverlayOptions
        {
            // 遮罩不透明度：Mac 版黑色 0.42 → 255 × 0.42 ≈ 107。
            // Ta.Platform 的 DimAlpha 默认 190（约 0.75），这里按 Mac 规格覆盖。
            DimAlpha = 107,

            ShowsActionToolbar = request.ShowsActionToolbar,
            ExcludeSelfFromCapture = true,
            PresetSelection = request.PresetSelection,

            // snapkit M1：在冻结帧上框选（对标微信），而不是盖在实时桌面上。
            FrozenFrame = request.FrozenDisplayImage,

            // snapkit M2：悬停吸附窗口、单击选中整窗。
            SnapTargets = Task.Run(EnumerateSnapTargets),

            ToolbarItems = request.ShowsActionToolbar ? ToolbarItems : null,
            QuickSaveAction = (int)CaptureQuickAction.QuickSave,
            AnnotationRenderer = RenderAnnotations,
            TextStyle = LoadTextStyle(),
        });

        OverlayOutcome outcome;
        try
        {
            // SelectionOverlay 自己跑消息循环，ShowAsync 不阻塞调用方线程。
            // ShowAsync 在覆盖层 ShowWindow 之后才返回 Task，此刻即「用户可见」。
            var pending = _overlay.ShowAsync(cancellationToken);
            Ta.Shell.Orchestration.CaptureLatency.MarkOverlayShown();
            outcome = await pending;
            SaveTextStyle(_overlay.TextStyle);
        }
        catch (OperationCanceledException)
        {
            return SelectionResult.Cancelled();
        }

        // 触发方式需要跨命名空间转换：Ta.Platform 有自己的 OverlayTrigger，
        // 应用层用 Ta.Shell.Contracts.OverlayTrigger。两者取值一一对应。
        var trigger = outcome.Trigger switch
        {
            PlatformOverlayTrigger.EnterKey => OverlayTrigger.EnterKey,
            PlatformOverlayTrigger.Drag => OverlayTrigger.Drag,
            _ => OverlayTrigger.Cancelled,
        };

        if (outcome.WasCancelled)
        {
            return SelectionResult.Cancelled();
        }

        // 操作栏动作索引 → CaptureQuickAction（Platform 端只传索引，语义在本层还原）。
        CaptureQuickAction? selectedAction = outcome.ToolbarActionIndex is { } index
            ? (CaptureQuickAction)index
            : null;
        Ta.Shell.Program.Log(
            $"[toolbar] outcome 动作索引={outcome.ToolbarActionIndex?.ToString() ?? "null"} "
            + $"映射={selectedAction?.ToString() ?? "null"}");

        return SelectionResult.Selected(outcome.Selection, selectedAction, trigger, outcome.Annotations);
    }

    /// <summary>写字的样子（字体、字号、颜色）存在这里；null 就不记。启动时由组合根设置。</summary>
    public static ISettingsStore? Settings { get; set; }

    private const string TextStyleKey = "annotationTextStyle";

    internal static TextStyle? LoadTextStyle()
    {
        try
        {
            return Settings?.Read(TextStyleKey) is { Length: > 0 } json
                ? System.Text.Json.JsonSerializer.Deserialize<TextStyle>(json)
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal static void SaveTextStyle(TextStyle? style)
    {
        if (style is null || Settings is null)
        {
            return;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(style);
        if (json != Settings.Read(TextStyleKey))
        {
            Settings.Write(TextStyleKey, json);
        }
    }

    /// <summary>
    /// 覆盖层的标注渲染器：Ta 现有的配方渲染器（snapkit M3a）。最终输出也用它（CaptureCoordinator），
    /// 覆盖层上看到的与复制/保存的图逐像素一致。
    /// </summary>
    internal static Ta.Core.Imaging.RgbaBitmap RenderAnnotations(
        Ta.Core.Imaging.RgbaBitmap source,
        IReadOnlyList<Ta.Core.Agent.AnnotationOperation> annotations) =>
        new Ta.Annotation.TaAgentAnnotationRenderer().Render(source, cropRect: null, annotations);

    /// <summary>
    /// 吸附目标：所有可见的普通顶层窗口（屏幕坐标，Z 序从上到下）。
    ///
    /// 与上游 Mac 版的差异：Mac 只吸附前台应用的窗口；微信截图吸附鼠标下的任意窗口，
    /// 这里按微信来 —— 前台进程传 null，<see cref="Ta.Capture.Win32.WindowSnapSnapshotPolicy"/>
    /// 即放行全部。排除本进程自己的窗口（托盘弹层、结果条等）。
    /// </summary>
    private static IReadOnlyList<PixelRect> EnumerateSnapTargets()
    {
        var self = Environment.ProcessId;
        return Ta.Capture.Win32.WindowEnumerator.Enumerate()
            .Where(w => w.ProcessId != self
                        && Ta.Capture.Win32.WindowSnapTargetFilter.PassesFilters(w, frontmostProcessId: null))
            .Select(w => new PixelRect(
                (int)Math.Round(w.Frame.MinX), (int)Math.Round(w.Frame.MinY),
                (int)Math.Round(w.Frame.MinX + w.Frame.Width), (int)Math.Round(w.Frame.MinY + w.Frame.Height)))
            .ToList();
    }

    public void Dismiss()
    {
        if (_overlay is null)
        {
            return;
        }

        try
        {
            _overlay.Cancel();
        }
        finally
        {
            _overlay.Dispose();
            _overlay = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Dismiss();
    }
}

/// <summary>
/// 脚本化覆盖层假实现：按队列依次返回预设结果。
///
/// 用于「跑完整条链路」的单测 —— 不需要真窗口就能验证
/// 冻结 → 覆盖层 → 裁剪 → 分派 的顺序与内容。
/// </summary>
public sealed class ScriptedSelectionOverlay : ISelectionOverlay
{
    private readonly Queue<SelectionResult> _results = new();
    private readonly Queue<SelectionRequest> _requests = new();

    public OverlayStartContext Context { get; set; } = new(new DisplayInfo
    {
        Id = 1,
        Frame = new RectD(0, 0, 1920, 1080),
        PixelScale = 1,
        IsPrimary = true,
    });

    /// <summary>BeginAsync 被调用的次数。</summary>
    public int BeginCount => _requests.Count;

    /// <summary>Dismiss 被调用的次数。</summary>
    public int DismissCount { get; private set; }

    /// <summary>Dismiss 是否被调用过。</summary>
    public bool WasDismissed => DismissCount > 0;

    /// <summary>入队一个要返回的结果。</summary>
    public ScriptedSelectionOverlay Enqueue(SelectionResult result)
    {
        _results.Enqueue(result);
        return this;
    }

    /// <summary>入队一次成功框选（可附带用户在操作栏选的动作）。</summary>
    public ScriptedSelectionOverlay EnqueueSelection(
        RectD rect,
        CaptureQuickAction? selectedAction = null)
    {
        _results.Enqueue(SelectionResult.Selected(rect, selectedAction));
        return this;
    }

    /// <summary>入队一次取消。</summary>
    public ScriptedSelectionOverlay EnqueueCancel()
    {
        _results.Enqueue(SelectionResult.Cancelled());
        return this;
    }

    /// <summary>最近一次 BeginAsync 收到的请求；没有则为 null。</summary>
    public SelectionRequest? LastRequest => _requests.Count > 0 ? _requests.ToArray()[^1] : null;

    public OverlayStartContext? PrepareStartContext() => Context;

    public Task<SelectionResult> BeginAsync(
        SelectionRequest request,
        CancellationToken cancellationToken = default)
    {
        _requests.Enqueue(request);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_results.Count > 0 ? _results.Dequeue() : SelectionResult.Cancelled());
    }

    public void Dismiss() => DismissCount++;
}
