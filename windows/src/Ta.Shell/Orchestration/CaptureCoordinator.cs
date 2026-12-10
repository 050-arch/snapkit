using Ta.Shell.Contracts;
using Ta.Shell.Models;
using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Shell.UI;

namespace Ta.Shell.Orchestration;

/// <summary>
/// 主捕获链路。对应 Mac 版 <c>CaptureCoordinator</c>（CaptureCoordinator.swift, 973 行）。
///
/// # 关键设计：先冻结整屏，再框选（移植参考文档 §3.1）
///
/// Mac 版 CaptureCoordinator.swift:162-164 的源码注释说明了这个设计：
/// <code>
/// "The overlay is shown only after the full display frame has been captured,
///  so the user always selects from the shortcut-time image rather than a live page."
/// </code>
///
/// 移植必须保留这条链路：
/// <code>
/// 快捷键按下
///   → 立即变十字光标          ← 在覆盖层出现之前
///   → 捕获整屏（冻结）        ← CaptureDisplay，全屏
///   → 显示覆盖层（背景 = 冻结帧）
///   → 用户框选
///   → 从冻结帧裁剪            ← CropFrozen，不再二次实时捕获
///   → 动作分派
/// </code>
///
/// 两个行为契约：
///   1. 覆盖层无闪烁（背景是位图而非实时画面）；
///   2. 选区内容与快捷键按下瞬间一致。
///
/// # 为什么这个类可以单测
///
/// 依赖全部是接口：<see cref="Ta.Core.Capture.IScreenCapture"/>（捕获）、
/// <see cref="ISelectionOverlay"/>（覆盖层）、<see cref="CaptureActionRouter"/>（动作分派）、
/// <see cref="IPointerCursor"/>（光标）、<see cref="IAppWindowVisibility"/>（自身窗口隐藏）。
/// 测试注入内存假实现即可跑完整条链路，不需要真截图、真窗口。
/// </summary>
public sealed class CaptureCoordinator
{
    private readonly IScreenCapture _capture;
    private readonly ISelectionOverlay _overlay;
    private readonly CaptureActionRouter _router;
    private readonly IClipboardService _clipboard;
    private readonly ILongCaptureSession? _longSession;
    private readonly IResultBarSink? _resultBar;
    private readonly ISettingsStore? _settings;
    private readonly IPointerCursor? _cursor;
    private readonly IAppWindowVisibility? _appWindows;
    private readonly Func<ISelectionOverlay>? _overlayFactory;
    // 非空：构造函数里已用 `captureOnBackground ?? 默认实现` 保证一定赋值。
    private readonly Func<int, double, Task<RgbaBitmap>> _captureOnBackground;
    private readonly IScreenRecordingSession? _recording;

    private CancellationTokenSource? _activeJob;
    private int _jobCounter;

    public CaptureCoordinator(
        IScreenCapture capture,
        ISelectionOverlay overlay,
        CaptureActionRouter router,
        IClipboardService clipboard,
        ILongCaptureSession? longSession = null,
        IResultBarSink? resultBar = null,
        ISettingsStore? settings = null,
        IPointerCursor? cursor = null,
        IAppWindowVisibility? appWindows = null,
        Func<ISelectionOverlay>? overlayFactory = null,
        Func<int, double, Task<RgbaBitmap>>? captureOnBackground = null,
        IScreenRecordingSession? recording = null)
    {
        _recording = recording;
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _longSession = longSession;
        _resultBar = resultBar;
        _settings = settings;
        _cursor = cursor;
        _appWindows = appWindows;
        _overlayFactory = overlayFactory;

        // 冻结整屏是重操作（WGC 要起停帧池，1–2 帧延迟）。必须真 await：
        // 曾经的实现是 Task.Run(...).GetResult() 在 STA 主线程上阻塞等待 ——
        // WGC 的帧回调/DWM 合成依赖消息泵，主线程阻塞会直接 AccessViolation
        // 杀死进程（「点击开始截图」第二层根因）。测试可注入假实现去掉抖动。
        _captureOnBackground = captureOnBackground
            ?? ((displayId, pixelScale) => Task.Run(() => _capture.CaptureDisplay(displayId, pixelScale)));
    }

    /// <summary>最近一次任务的 jobId；0 表示还没有。用于竞态判定的 jobIsLatest。</summary>
    public int LatestJobId { get; private set; }

    /// <summary>
    /// 正在录屏、录动图或长截图时再按截图快捷键 = 完成（只记一个快捷键）。没有在录返回 null。
    /// </summary>
    public string? FinishActiveSession()
    {
        if (_recording is { IsRecording: true } recording)
        {
            recording.RequestFinish();
            return "正在结束录屏";
        }

        if (_longSession is { IsActive: true } longSession)
        {
            longSession.RequestFinish();
            return "正在完成长截图";
        }

        return null;
    }

    /// <summary>
    /// 开始一次截图。对应 Mac 版 <c>CaptureCoordinator.start(mode:completion:)</c>
    /// （CaptureCoordinator.swift:141-215）。
    /// </summary>
    public async Task<CaptureOutcome> StartAsync(
        CaptureMode mode,
        CancellationToken cancellationToken = default)
    {
        // 必须在取消旧任务之前判断：录屏本身就是那个进行中的任务，取消它等于丢弃录像。
        if (FinishActiveSession() is { } finishing)
        {
            return CaptureOutcome.Completed(finishing);
        }

        // 1. 取消上一个进行中的任务（:142）。
        //    Mac 版用 processingTask?.cancel()；这里用 CTS 保证新任务开始时旧任务一定停下。
        CancelActiveJob();

        // 1.5 收起结果窗（含置顶等待窗），并留一拍给 DWM 完成合成 ——
        // 不收起的话置顶窗会遮挡冻结帧：用户框选区域被窗口盖住 → 截到窗口自己的
        // 空白纸底 → OCR「选区内明明有汉字却识别不出」（dump 图实锤）。
        PrepareOverlayCapture();
        CaptureLatency.Mark("prepare");

        // 2. 权限门槛（:144 / :951-972）。失败则显示失败结果条并中止。
        if (!EnsurePermission())
        {
            return CaptureOutcome.Failed("需要屏幕录制权限");
        }

        CaptureLatency.Mark("permission");

        // 3. .long 分流到长截图会话（:148-151），不经动作分派。
        if (mode == CaptureMode.Long)
        {
            return await StartLongCaptureAsync(cancellationToken);
        }

        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeJob = linked;
        var jobId = ++_jobCounter;
        LatestJobId = jobId;
        var token = linked.Token;

        try
        {
            var settings = _settings is null ? new CaptureSettings() : CaptureSettings.Load(_settings);
            var plan = ModeActionMapper.PlanFor(mode, settings);
            CaptureLatency.Mark("settings");

            // 4. prepareStartContext()：鼠标所在屏 + 显示 ID + 源应用进程 + 吸附目标（:157）。
            //    `is not { }` 一次完成 null 检查与不可空窄化。
            var overlay = ResolveOverlay();
            if (ResolveOverlay().PrepareStartContext() is not { } context)
            {
                Show(ResultBarKind.Failure, "找不到显示器", "请检查显示设置后重试", autoHide: false);
                return CaptureOutcome.Failed("找不到显示器");
            }

            // 记录处理开始前的剪贴板序号（:155）。
            // 由 router 在提交时读取「当前」序号并与它比对 —— 这就是竞态保护的凭据。
            var ticket = CaptureTicket();

            CaptureLatency.Mark("context");

            // 5. 立即设十字光标 —— 覆盖层出现之前（:165）。
            _cursor?.ShowCrosshair();

            // 6. 冻结整屏（:169-173）。
            RgbaBitmap frozenDisplay;
            var frozenDisplayInfo = context.Display;
            try
            {
                frozenDisplay = await _captureOnBackground(
                    frozenDisplayInfo.Id, frozenDisplayInfo.PixelScale);
                CaptureLatency.Mark("freeze");
            }
            catch (Exception error)
            {
                Program.Log($"冻结整屏失败: {error.GetType().Name}: {error.Message}");
                _cursor?.RestoreArrow();
                Show(ResultBarKind.Failure, "截图准备失败", error.Message, autoHide: false);
                return CaptureOutcome.Failed("截图准备失败");
            }

            token.ThrowIfCancellationRequested();

            // 任务已被更新任务取代（:175 的 guard latestJobID == jobID）。
            if (LatestJobId != jobId)
            {
                _cursor?.RestoreArrow();
                return CaptureOutcome.Cancelled();
            }

            // 7. 显示覆盖层（:177-181）。
            //    显示操作栏的条件是「没有预设动作」—— showsActionToolbar: configuredAction == nil。
            //    这里同时把 Ta 自己的窗口藏起来（任务书 E 项）。
            _appWindows?.HideForCapture();

            SelectionResult selectionResult;
            try
            {
                selectionResult = await ResolveOverlay().BeginAsync(
                    new SelectionRequest(
                        context,
                        frozenDisplay,
                        showsActionToolbar: plan.ShowsActionToolbar),
                    token);
            }
            finally
            {
                _appWindows?.RestoreAfterCapture();
                _cursor?.RestoreArrow();
            }

            token.ThrowIfCancellationRequested();

            if (selectionResult.WasCancelled)
            {
                // 取消不产生文件、也不修改剪贴板 —— 产品承诺。
                return CaptureOutcome.Cancelled();
            }

            // 8. 完成后从**冻结帧**裁剪，不再二次实时捕获（§3.1 的核心）。
            var selection = new CaptureSelection
            {
                GlobalRect = selectionResult.Selection,
                ScreenFrame = context.Display.Frame,
                BackingScaleFactor = context.Display.PixelScale,
                FrozenDisplayImageWidth = frozenDisplay.Width,
                FrozenDisplayImageHeight = frozenDisplay.Height,
            };

            RgbaBitmap cropped;
            try
            {
                cropped = _capture.CropFrozen(frozenDisplay, selection);
            }
            catch (Exception error)
            {
                Show(ResultBarKind.Failure, "截图失败", error.Message, autoHide: false);
                return CaptureOutcome.Failed("截图失败");
            }

            // snapkit M3a：把覆盖层上画的标注渲染进裁剪图。此后的所有动作（复制、保存、钉图、识别…）
            // 拿到的都是带标注的图。与覆盖层预览同一个渲染器，所见即所得。
            if (selectionResult.Annotations.Count > 0 && selectionResult.Selection.Width > 0)
            {
                var factor = cropped.Width / selectionResult.Selection.Width;
                var annotations = Ta.Platform.Overlay.AnnotationGeometry.Scale(selectionResult.Annotations, factor);
                cropped = Ta.Shell.Platform.PlatformSelectionOverlay.RenderAnnotations(cropped, annotations);
            }

            // 9. action = 工具栏选择 ?? 模式配置 ?? .copyImage，并持久化 lastPostCaptureQuickAction（:188-189）。
            var action = ModeActionMapper.ResolveAction(
                selectionResult.SelectedAction,
                plan.Action);

            // snapkit M2b：工具栏的“长截图”——以当前选区为起点开始滚动长截图。
            // 不记为“上次动作”：否则“记住上次”会让之后每次截图都直接进入长截图。
            if (action == CaptureQuickAction.LongCapture)
            {
                ResolveOverlay().Dismiss();
                if (_longSession is null)
                {
                    Show(ResultBarKind.Failure, "长截图不可用", "长截图会话尚未接入", autoHide: false);
                    return CaptureOutcome.Failed("长截图不可用");
                }

                return await RunLongSessionAsync(_longSession, selection, jobId, token);
            }

            // snapkit V2：工具栏的“录屏”——录制当前选区。同样不记为“上次动作”。
            if (action is CaptureQuickAction.Record or CaptureQuickAction.RecordGif)
            {
                ResolveOverlay().Dismiss();
                if (_recording is null)
                {
                    Show(ResultBarKind.Failure, "录屏不可用", "录屏模块尚未接入", autoHide: false);
                    return CaptureOutcome.Failed("录屏不可用");
                }

                return await RunRecordingAsync(_recording, selection, action == CaptureQuickAction.RecordGif, token);
            }

            _settings?.Write(SettingKeys.LastPostCaptureQuickAction, action.RawValue());

            // edit 动作下覆盖层必须存活到编辑器关闭之后（§5.6）。
            var deferDismissal = action == CaptureQuickAction.Edit;
            if (!deferDismissal)
            {
                ResolveOverlay().Dismiss();
            }

            var outcome = await _router.ExecuteAsync(
                new CaptureActionRouter.ActionRequest(action, cropped, selection, ticket, LatestJobId == jobId, jobId),
                token);

            if (deferDismissal)
            {
                ResolveOverlay().Dismiss();
            }

            return outcome;
        }
        catch (OperationCanceledException)
        {
            _resultBar?.Hide();
            return CaptureOutcome.Cancelled();
        }
        catch (Exception error)
        {
            Show(ResultBarKind.Failure, "截图失败", error.Message, autoHide: false);
            return CaptureOutcome.Failed("截图失败");
        }
        finally
        {
            ReleaseActiveJob(linked);
        }
    }

    /// <summary>
    /// 固定测试区域截图。对应 Mac 版 <c>startFixedTestRegion</c>
    /// （CaptureCoordinator.swift:217-259），由 <c>--capture-fixed</c> 触发。
    ///
    /// 这条路径<b>不显示覆盖层</b> —— 直接取主屏中部的一块固定区域跑完整条处理链，
    /// 用于自动化冒烟。
    /// </summary>
    public async Task<CaptureOutcome> StartFixedTestRegionAsync(
        CaptureMode mode,
        CancellationToken cancellationToken = default)
    {
        CancelActiveJob();

        if (!EnsurePermission())
        {
            return CaptureOutcome.Failed("需要屏幕录制权限");
        }

        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeJob = linked;
        var jobId = ++_jobCounter;
        LatestJobId = jobId;

        try
        {
            // `is not { } display` 的写法同时完成 null 检查与不可空窄化 ——
            // 比 `if (x is null) return;` 更让编译器满意，也不用引入额外变量。
            if (PrimaryDisplay() is not { } display)
            {
                return CaptureOutcome.Failed("找不到显示器");
            }

            var settings = _settings is null ? new CaptureSettings() : CaptureSettings.Load(_settings);
            var action = ModeActionMapper.ConfiguredActionFor(mode, settings)
                         ?? CaptureQuickAction.LocalOcr;

            // 固定区域：主屏中部，与 Mac 版 :236-246 同比例（12% 左、宽 58%、高 28%）。
            var frame = display.Frame;
            var globalRect = new RectD(
                frame.X + (frame.Width * 0.12),
                frame.Y + (frame.Height * 0.34),
                Math.Min(frame.Width * 0.58, 680),
                Math.Min(frame.Height * 0.28, 210));

            var selection = new CaptureSelection
            {
                GlobalRect = globalRect,
                ScreenFrame = frame,
                BackingScaleFactor = display.PixelScale,
            };

            RgbaBitmap frozen;
            var frozenFrom = display;
            try
            {
                frozen = await _captureOnBackground(frozenFrom.Id, frozenFrom.PixelScale);
            }
            catch (Exception error)
            {
                Show(ResultBarKind.Failure, "截图准备失败", error.Message, autoHide: false);
                return CaptureOutcome.Failed("截图准备失败");
            }

            RgbaBitmap cropped;
            try
            {
                cropped = _capture.CropFrozen(frozen, selection);
            }
            catch (Exception error)
            {
                Show(ResultBarKind.Failure, "截图失败", error.Message, autoHide: false);
                return CaptureOutcome.Failed("截图失败");
            }

            return await _router.ExecuteAsync(
                new CaptureActionRouter.ActionRequest(
                    action, cropped, selection, CaptureTicket(), LatestJobId == jobId, jobId),
                linked.Token);
        }
        catch (OperationCanceledException)
        {
            _resultBar?.Hide();
            return CaptureOutcome.Cancelled();
        }
        catch (Exception error)
        {
            Show(ResultBarKind.Failure, "截图失败", error.Message, autoHide: false);
            return CaptureOutcome.Failed("截图失败");
        }
        finally
        {
            ReleaseActiveJob(linked);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 长截图。对应 Mac 版 startLongCapture（:820-907）
    // ─────────────────────────────────────────────────────────────────────────

    private Task<CaptureOutcome> StartLongCaptureAsync(CancellationToken cancellationToken)
    {
        if (_longSession is not { } session)
        {
            Show(ResultBarKind.Failure, "长截图不可用",
                "长截图会话尚未接入（子系统仍在开发中）", autoHide: false);
            return Task.FromResult(CaptureOutcome.Failed("长截图不可用"));
        }

        return StartOnSelectionAsync(
            "长截图", (selection, jobId, token) => RunLongSessionAsync(session, selection, jobId, token), cancellationToken);
    }

    /// <summary>snapkit 主界面的“录屏”：框选后直接开始录。</summary>
    public Task<CaptureOutcome> StartRecordingAsync(bool gif = false, CancellationToken cancellationToken = default)
    {
        if (_recording is not { IsRecording: false } session)
        {
            _recording?.RequestFinish();
            return Task.FromResult(CaptureOutcome.Completed("正在结束录屏"));
        }

        return StartOnSelectionAsync(
            gif ? "动图" : "录屏", (selection, _, token) => RunRecordingAsync(session, selection, gif, token), cancellationToken);
    }

    /// <summary>snapkit 主界面的“截全屏”：不用框选，鼠标所在的屏幕直接复制。</summary>
    public async Task<CaptureOutcome> CaptureFullScreenAsync(CancellationToken cancellationToken = default)
    {
        CancelActiveJob();
        if (ResolveOverlay().PrepareStartContext() is not { } context)
        {
            Show(ResultBarKind.Failure, "找不到显示器", "请检查显示设置后重试", autoHide: false);
            return CaptureOutcome.Failed("找不到显示器");
        }

        var ticket = CaptureTicket();
        var image = await _captureOnBackground(context.Display.Id, context.Display.PixelScale);
        return await _router.ExecuteAsync(
            new CaptureActionRouter.ActionRequest(CaptureQuickAction.CopyImage, image, default, ticket, jobIsLatest: true),
            cancellationToken);
    }

    /// <summary>让用户框一块区域（不显示工具栏），框完直接执行 <paramref name="run"/>。</summary>
    private async Task<CaptureOutcome> StartOnSelectionAsync(
        string name,
        Func<CaptureSelection, int, CancellationToken, Task<CaptureOutcome>> run,
        CancellationToken cancellationToken)
    {
        CancelActiveJob();

        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeJob = linked;
        var jobId = ++_jobCounter;
        LatestJobId = jobId;

        try
        {
            _cursor?.ShowCrosshair();
            _appWindows?.HideForCapture();

            SelectionResult selectionResult;
            try
            {
                selectionResult = await ResolveOverlay().BeginAsync(
                    new SelectionRequest(
                        ResolveOverlay().PrepareStartContext()
                        ?? throw new InvalidOperationException("找不到显示器"),
                        frozenDisplayImage: null,

                        // 不显示操作栏 —— 对应 Mac 版 :825-827。
                        showsActionToolbar: false),
                    linked.Token);
            }
            finally
            {
                _appWindows?.RestoreAfterCapture();
                _cursor?.RestoreArrow();
            }

            ResolveOverlay().Dismiss();

            if (selectionResult.WasCancelled)
            {
                return CaptureOutcome.Cancelled();
            }

            var display = _capture.Displays.FirstOrDefault(d => d.IsPrimary)
                          ?? _capture.Displays.FirstOrDefault();

            var selection = new CaptureSelection
            {
                GlobalRect = selectionResult.Selection,
                ScreenFrame = display?.Frame ?? new RectD(0, 0, 1920, 1080),
                BackingScaleFactor = display?.PixelScale ?? 1,
            };

            return await run(selection, jobId, linked.Token);
        }
        catch (OperationCanceledException)
        {
            _resultBar?.Hide();
            return CaptureOutcome.Cancelled();
        }
        catch (Exception error)
        {
            Program.Log($"截图主链异常: {error.Message}");
            Show(ResultBarKind.Failure, $"{name}失败", error.Message, autoHide: false);
            return CaptureOutcome.Failed($"{name}失败");
        }
        finally
        {
            ReleaseActiveJob(linked);
        }
    }

    /// <summary>
    /// 在已确定的选区上跑长截图会话并收尾。长截图模式（快捷键）与通用截图工具栏的
    /// “长截图”按钮（snapkit M2b）共用这一段。调用方负责任务登记与异常处理。
    /// </summary>
    private async Task<CaptureOutcome> RunLongSessionAsync(
        ILongCaptureSession session,
        CaptureSelection selection,
        int jobId,
        CancellationToken cancellationToken)
    {
        var sessionOutcome = await session.RunAsync(selection, cancellationToken);

        // 点“完成”就是要这张图，凭据在完成时取：滚动途中复制过别的东西也照样覆盖。
        var ticket = CaptureTicket();

        switch (sessionOutcome)
        {
            case var cancelled when cancelled.WasCancelled:
                Show(ResultBarKind.Warning, "已取消长截图", "截到的内容已丢弃", autoHide: true);
                return CaptureOutcome.Cancelled();

            case var failed when failed.FailureMessage is not null:
                Show(ResultBarKind.Failure, "长截图失败", failed.FailureMessage, autoHide: false);
                return CaptureOutcome.Failed("长截图失败");
        }

        if (sessionOutcome.Images.Count == 0)
        {
            return CaptureOutcome.Failed("长截图没有生成图片");
        }

        return await FinishLongCaptureAsync(sessionOutcome, ticket, LatestJobId == jobId, jobId, cancellationToken);
    }

    /// <summary>
    /// 长截图收尾：复制到剪贴板并汇报。长到要分成几张时剪贴板放不下，全部存到 图片\snapkit。
    /// </summary>
    private async Task<CaptureOutcome> FinishLongCaptureAsync(
        Contracts.LongCaptureOutcome session,
        ClipboardCommitPolicy.ClipboardCommitTicket ticket,
        bool jobIsLatest,
        int jobId,
        CancellationToken cancellationToken)
    {
        var first = session.Images[0];

        // 复制第一段。走 router 的 CopyImage 分支 —— 它自带竞态保护与文案。
        var copyOutcome = await _router.ExecuteAsync(
            new CaptureActionRouter.ActionRequest(
                CaptureQuickAction.CopyImage, first, default, ticket, jobIsLatest, jobId),
            cancellationToken);

        var totalHeight = session.Images.Sum(i => i.Height);
        var copied = copyOutcome.Kind == CaptureOutcomeKind.Completed;
        var detail = $"{first.Width} × {totalHeight}" + (copied ? " · 按 Ctrl+V 粘贴" : " · 没能复制到剪贴板");

        if (session.Images.Count > 1)
        {
            foreach (var image in session.Images)
            {
                await _router.ExecuteAsync(
                    new CaptureActionRouter.ActionRequest(
                        CaptureQuickAction.QuickSave, image, default, ticket, jobIsLatest, jobId),
                    cancellationToken);
            }

            detail = $"{first.Width} × {totalHeight} · 太长，分成 {session.Images.Count} 张存到了 图片\\snapkit";
        }

        Show(ResultBarKind.Success, copied ? "长截图已复制" : "长截图已生成", detail, autoHide: true);
        return CaptureOutcome.Completed("长截图已生成");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 录屏（snapkit V2）
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 在选区上录屏，结束后把 MP4 作为文件复制到剪贴板（可直接粘贴进聊天窗口），并汇报。
    /// 取消时文件已由会话删除。
    /// </summary>
    private async Task<CaptureOutcome> RunRecordingAsync(
        IScreenRecordingSession session,
        CaptureSelection selection,
        bool gif,
        CancellationToken cancellationToken)
    {
        var what = gif ? "动图" : "录屏";
        var outcome = await session.RunAsync(selection, gif, cancellationToken);

        if (outcome.WasCancelled)
        {
            Show(ResultBarKind.Warning, $"已取消{what}", "录到的内容已删除", autoHide: true);
            return CaptureOutcome.Cancelled();
        }

        if (outcome.FailureMessage is { } failure || outcome.Path is not { } path)
        {
            Show(ResultBarKind.Failure, $"{what}失败", outcome.FailureMessage ?? "没有生成文件", autoHide: false);
            return CaptureOutcome.Failed($"{what}失败");
        }

        var copied = true;
        try
        {
            _clipboard.Write(ClipboardPayload.ForFile(path));
        }
        catch (Exception error)
        {
            Program.Log($"录屏文件复制到剪贴板失败: {error.Message}");
            copied = false;
        }

        var detail = $"{outcome.Width} × {outcome.Height} · {FormatDuration(outcome.Duration)} · {(gif ? FormatSize(path) : DescribeSound(outcome))} · {Path.GetFileName(path)}"
                     + (copied ? " · 已复制，可直接粘贴" : "");
        Show(ResultBarKind.Success, $"{what}已保存", detail, autoHide: true);
        return CaptureOutcome.Completed($"{what}已保存");
    }

    /// <summary>“含电脑声音和麦克风”“含电脑声音（麦克风：没有找到麦克风）”“无声音（未开启声音）”…</summary>
    public static string DescribeSound(ScreenRecordingOutcome outcome)
    {
        var sound = (outcome.HasSystemAudio, outcome.HasMicrophone) switch
        {
            (true, true) => "含电脑声音和麦克风",
            (true, false) => "含电脑声音",
            (false, true) => "含麦克风",
            _ => "无声音",
        };

        var note = outcome.AudioNote ?? (sound == "无声音" ? "未录到" : null);
        return note is null ? sound : $"{sound}（{note}）";
    }

    private static string FormatSize(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? $"{file.Length / 1048576.0:0.0} MB" : "动图";
    }

    public static string FormatDuration(TimeSpan duration) =>
        duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes:00}:{duration.Seconds:00}";

    // ─────────────────────────────────────────────────────────────────────────
    // UI 冒烟夹具。对应 Mac 版 :36-118
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>操作栏冒烟。对应 openCaptureToolbarSmokeFixture（:88-103）。</summary>
    public async Task<CaptureOutcome> OpenCaptureToolbarSmokeAsync(CancellationToken cancellationToken)
    {
        var display = _capture.Displays.FirstOrDefault(d => d.IsPrimary)
                      ?? _capture.Displays.FirstOrDefault();

        if (display is null)
        {
            return CaptureOutcome.Failed("找不到显示器");
        }

        var frame = display.Frame;
        var preset = new RectD(
            frame.X + (frame.Width * 0.18),
            frame.Y + (frame.Height * 0.34),
            frame.Width * 0.64,
            frame.Height * 0.42);

        _appWindows?.HideForCapture();
        try
        {
            var result = await ResolveOverlay().BeginAsync(
                new SelectionRequest(
                    ResolveOverlay().PrepareStartContext()
                    ?? new OverlayStartContext(display),
                    frozenDisplayImage: null,
                    showsActionToolbar: true,
                    presetSelection: preset),
                cancellationToken);

            ResolveOverlay().Dismiss();
            return result.WasCancelled ? CaptureOutcome.Cancelled() : CaptureOutcome.Completed("操作栏冒烟完成");
        }
        finally
        {
            _appWindows?.RestoreAfterCapture();
        }
    }

    /// <summary>结果条冒烟。对应 openResultBarSmokeFixture（:105-117）。</summary>
    public async Task<CaptureOutcome> OpenResultBarSmokeAsync(
        ResultBarKind kind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var (title, detail) = kind switch
        {
            ResultBarKind.Processing => ("正在识别图片…", "本地处理，不会上传"),
            ResultBarKind.Success => ("已复制图片", "910 × 358"),
            ResultBarKind.Warning => ("已复制，部分文字可能有误", "请检查识别结果"),
            _ => ("复制失败", "剪贴板被其他应用占用"),
        };

        // Mac 版用 autoHide: false + dismissalOverrideSeconds: 60 —— 冒烟要能看清。
        Show(kind, title, detail, autoHide: false, overrideSeconds: 60);

        await Task.CompletedTask;
        return CaptureOutcome.Completed("结果条冒烟完成");
    }

    /// <summary>独立标注编辑器冒烟。对应 openEditorSmokeFixture（:36-39）。</summary>
    public async Task<CaptureOutcome> OpenEditorSmokeAsync(CancellationToken cancellationToken)
    {
        var bitmap = MakeSmokeFixtureImage();
        try
        {
            var outcome = await _router.ExecuteAsync(
                new CaptureActionRouter.ActionRequest(
                    CaptureQuickAction.Edit, bitmap, default,
                    CaptureTicket(), true, ++_jobCounter),
                cancellationToken);

            return outcome;
        }
        finally
        {
            // 假实现不需要释放；真实位图由 GC 回收（RgbaBitmap.Dispose 是空实现）。
        }
    }

    /// <summary>原位标注编辑器冒烟。对应 openInlineEditorSmokeFixture（:41-86）。</summary>
    public async Task<CaptureOutcome> OpenInlineEditorSmokeAsync(CancellationToken cancellationToken)
    {
        var bitmap = MakeSmokeFixtureImage();
        return await _router.ExecuteAsync(
            new CaptureActionRouter.ActionRequest(
                CaptureQuickAction.Edit, bitmap, default,
                CaptureTicket(), true, ++_jobCounter),
            cancellationToken);
    }

    /// <summary>
    /// 冒烟用的合成图：纯色 + 一行说明文字。
    /// 对应 Mac 版 makeSmokeFixtureImage（:119-139）—— Mac 版画的是 1000×620 的
    /// 标注示例图，Windows 侧尺寸保持一致但用纯色填充（标注子系统不归本任务范围）。
    /// </summary>
    private static RgbaBitmap MakeSmokeFixtureImage()
    {
        var bitmap = new RgbaBitmap(1000, 620);
        bitmap.Fill(250, 246, 238);
        return bitmap;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // 内部
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 权限门槛。对应 Mac 版 ensureScreenCapturePermission（:951-972）。
    ///
    /// Windows 没有等价于 <c>CGPreflightScreenCaptureAccess</c> 的静态检查，
    /// 因此 <see cref="Ta.Core.Capture.IScreenCapture.HasPermission"/> 由平台层决定语义
    /// （参考文档 §13）。未授权时显示失败结果条并中止。
    /// </summary>
    private bool EnsurePermission()
    {
        if (_capture.HasPermission)
        {
            return true;
        }

        if (!_capture.RequestPermission())
        {
            Show(ResultBarKind.Failure, "需要屏幕录制权限",
                "请在系统设置中允许「snapkit」后重试", autoHide: false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 取当前覆盖层实例。
    ///
    /// 真覆盖层（<c>Ta.Platform.Overlay.SelectionOverlay</c>）是<b>一次性</b>的：
    /// 它在一个独立线程上创建窗口、跑消息循环，完成后窗口销毁。
    /// 因此每次会话都要一个新实例 —— 这正是需要 <c>_overlayFactory</c> 的原因。
    /// 注入的单一 <see cref="_overlay"/> 只用于「脚本化假覆盖层」的测试场景。
    /// </summary>
    private ISelectionOverlay ResolveOverlay() => _overlayFactory?.Invoke() ?? _overlay;

    /// <summary>
    /// 取当前剪贴板序号，构造竞态凭据。
    ///
    /// 对应 Mac 版 :155 的 <c>let initialChangeCount = clipboardService.changeCount</c>
    /// —— 在覆盖层显示<b>之前</b>取样。这样处理期间用户复制了别的内容，
    /// 提交时序号对不上，就能被 <see cref="ClipboardCommitPolicy"/> 拦下。
    /// </summary>
    private ClipboardCommitPolicy.ClipboardCommitTicket CaptureTicket() =>
        new(_clipboard.ChangeCount);

    /// <summary>
    /// 主显示器；没有主屏标记时退回第一块。
    /// 对应 Mac 版 <c>NSScreen.main ?? NSScreen.screens.first</c> 的兜底链。
    /// </summary>
    private DisplayInfo? PrimaryDisplay() =>
        _capture.Displays.FirstOrDefault(d => d.IsPrimary)
        ?? _capture.Displays.FirstOrDefault();

    /// <summary>
    /// 覆盖层截图前的准备：收起结果窗，并留一拍让 DWM 完成合成。
    /// 结果窗是置顶窗（用户要求切屏不消失），不收起的话会**遮挡冻结帧**：
    /// 用户框选的区域被窗口盖住 → 截到的是窗口自己的空白 → OCR「选区内明明有汉字却识别不出」。
    /// 120ms 是 DWM 窗口消失的合成延迟余量（与 WGC 收尾同一量级）。
    ///
    /// snapkit M1：只有确实收起了可见结果窗才等待。上游每次截图都无条件睡 120ms，
    /// 是唤起延迟里最大的一块。
    /// </summary>
    private void PrepareOverlayCapture()
    {
        if (_router.PrepareForCapture())
        {
            Thread.Sleep(120);
        }
    }

    private void CancelActiveJob()
    {
        var active = _activeJob;
        _activeJob = null;

        if (active is null)
        {
            return;
        }

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经在 finally 里释放过了。
        }
    }

    private void ReleaseActiveJob(CancellationTokenSource source)
    {
        if (ReferenceEquals(_activeJob, source))
        {
            _activeJob = null;
        }

        source.Dispose();
    }

    private void Show(
        ResultBarKind kind,
        string title,
        string? detail,
        bool autoHide,
        double? overrideSeconds = null)
    {
        _resultBar?.Show(
            new ResultBarState(kind, title, detail),
            autoHide
                ? ResultBarDisplayOptions.Auto(overrideSeconds)
                : ResultBarDisplayOptions.Sticky(overrideSeconds));
    }
}
