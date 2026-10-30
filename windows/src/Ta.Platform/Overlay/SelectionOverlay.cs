using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using System.Drawing;
using Ta.Core.Capture;

namespace Ta.Platform.Overlay;

/// <summary>
/// 全屏选择覆盖层。
///
/// 对齐 Mac 版 SelectionOverlayPanel + SelectionOverlayView 的行为契约：
///   1. 覆盖鼠标所在显示器
///   2. 接收鼠标与键盘输入
///   3. 但**永不使本应用成为前台**
///
/// 实现要点：
///   · <c>WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST</c> + <c>SW_SHOWNOACTIVATE</c>
///   · 键盘经 <see cref="KeyboardHook"/> 接收（窗口不被激活时唯一的可行路径）
///   · 自身经 <c>WDA_EXCLUDEFROMCAPTURE</c> 排除出屏幕捕获
///   · 窗口在**独立线程**上跑自己的消息循环，不占用调用方线程
///
/// snapkit M2 起交互对标微信截图（逻辑在 <see cref="SelectionModel"/>）：
///   · 悬停高亮鼠标下的窗口，单击选中整窗；拖动框选
///   · 选区确定后可拖动、拉 8 个手柄调整，左上角显示尺寸
///   · 框选前/框选中显示放大镜与取色（按 C 复制 #RRGGBB）
///   · Enter / 双击选区 = 完成；方向键微调；右键：有选区清除选区，无选区退出；Esc 退出
///   · 覆盖层处理的按键不再漏给下层应用
///
/// 对应 Mac 版的窗口标记映射见 <see cref="Native"/> 中各常量的注释。
/// </summary>
public sealed class SelectionOverlay : IDisposable
{
    private const string WindowClassName = "TaSelectionOverlay";

    /// <summary>放大镜：取样边长（像素，奇数以便有中心像素）与放大倍数。</summary>
    private const int ZoomSource = 15;
    private const int ZoomFactor = 8;

    private const int VkC = 0x43;

    private static readonly ConcurrentDictionary<IntPtr, OverlayState> States = new();
    private static readonly object ClassLock = new();
    private static Native.WndProcDelegate? _classWndProc;
    private static bool _classRegistered;

    private static readonly Font LabelFont = new("Microsoft YaHei", 9f, FontStyle.Regular, GraphicsUnit.Point);
    private static readonly Font ToolbarFont = new("Microsoft YaHei", 9.5f, FontStyle.Regular, GraphicsUnit.Point);

    private readonly OverlayOptions _options;
    private readonly TaskCompletionSource<OverlayOutcome> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _uiThread;
    private readonly ManualResetEventSlim _ready = new(false);

    private KeyboardHook? _hook;
    private IntPtr _hwnd;
    private bool _disposed;

    public SelectionOverlay(OverlayOptions? options = null)
    {
        _options = options ?? new OverlayOptions();

        // 覆盖层在自己的线程上跑消息循环。低级键盘钩子的回调投递在**安装它的线程**上，
        // 所以钩子也在该线程上安装（见 RunUiThread）—— 上游在构造函数里装，落在调用方线程，
        // 那个线程不泵消息时每次按键都要等系统超时，整个系统的键盘都会卡顿。
        _uiThread = new Thread(UiThreadMain) { IsBackground = true, Name = "Ta.Overlay" };
        _uiThread.SetApartmentState(ApartmentState.STA);
    }

    /// <summary>诊断信息。焦点是否保持不变可自动回归验证。</summary>
    public OverlayDiagnostics Diagnostics { get; private set; } = new();

    /// <summary>完成时触发。与 <see cref="ShowAsync"/> 返回的任务等价，供事件式调用方使用。</summary>
    public event Action<OverlayOutcome>? Completed;

    /// <summary>显示覆盖层并等待用户操作。返回结果前不阻塞调用方线程。</summary>
    public Task<OverlayOutcome> ShowAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var foregroundBefore = Native.GetForegroundWindow();
        Diagnostics = new OverlayDiagnostics { ForegroundBefore = foregroundBefore };

        _uiThread.Start();
        _ready.Wait();

        if (cancellationToken.CanBeCanceled)
        {
            cancellationToken.Register(Cancel);
        }

        return _completion.Task;
    }

    /// <summary>
    /// 预热（snapkit M1）：注册窗口类，并用一帧真实画面走一遍冻结帧背景的构建与合成，
    /// 让首次截图不再承担 JIT 与 GDI 初始化的代价。不创建任何可见窗口，可在任意线程调用。
    /// </summary>
    public static void Prewarm(Ta.Core.Imaging.RgbaBitmap? frame, byte dimAlpha = 107)
    {
        EnsureClassRegistered();

        if (frame is null)
        {
            return;
        }

        using var backdrop = new FrozenBackdrop(frame, frame.Width, frame.Height, dimAlpha);
        var hdc = backdrop.BeginFrame(new PixelRect(0, 0, Math.Min(64, frame.Width), Math.Min(64, frame.Height)));

        // 顺带预热放大镜和文字绘制（GDI+ 首次初始化也有几十毫秒）。
        backdrop.DrawZoom(hdc, new Native.RECT(0, 0, ZoomSource * ZoomFactor, ZoomSource * ZoomFactor), 8, 8, ZoomSource);
        using var graphics = Graphics.FromHdc(hdc);
        graphics.DrawString("0 × 0", LabelFont, Brushes.White, 0, 0);
    }

    /// <summary>同步等待结果。仅在非 UI 线程调用。</summary>
    public OverlayOutcome Show(CancellationToken cancellationToken = default) =>
        ShowAsync(cancellationToken).GetAwaiter().GetResult();

    /// <summary>取消选择，产生与 Esc 等价的取消结果。</summary>
    public void Cancel()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Native.PostMessage(_hwnd, Native.WM_APP_CANCEL, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void UiThreadMain()
    {
        // 窗口过程运行在本线程，需让静态转发找到当前实例。
        // 单实例约定见 Current 的注释。
        Current = this;

        try
        {
            RunUiThread();
        }
        finally
        {
            Current = null;
        }
    }

    private void RunUiThread()
    {
        EnsureClassRegistered();

        // 目标显示器 = 鼠标当前所在的那一块。
        // 对应 Mac: SelectionOverlayController.screenUnderPointer()
        Native.GetCursorPos(out var cursor);
        var monitor = Native.MonitorFromPoint(cursor, Native.MONITOR_DEFAULTTONULL);
        var rect = monitor == IntPtr.Zero ? GetPrimaryRect() : GetMonitorRect(monitor);

        _hwnd = Native.CreateWindowEx(
            Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST,
            WindowClassName,
            "Ta Selection Overlay",
            Native.WS_POPUP,
            rect.left, rect.top, rect.Width, rect.Height,
            IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            _completion.TrySetException(new InvalidOperationException(
                $"CreateWindowEx 失败，Win32 错误 {Marshal.GetLastWin32Error()}"));
            _ready.Set();
            return;
        }

        var state = new OverlayState
        {
            Owner = this,
            Hwnd = _hwnd,
            Options = _options,
            Model = new SelectionModel(new PixelRect(0, 0, rect.Width, rect.Height)),
            ScreenOriginX = rect.left,
            ScreenOriginY = rect.top,
            ScreenWidth = rect.Width,
            ScreenHeight = rect.Height,
            Cursor = new Native.POINT(cursor.x - rect.left, cursor.y - rect.top),
        };

        // 用字典按句柄反查状态，而非 GCHandle + GWLP_USERDATA ——
        // 后者需要手动固定/释放，容易在异常路径上泄漏。
        States[_hwnd] = state;

        if (_options.ExcludeSelfFromCapture)
        {
            // 对应 Mac 的 excludedWindowIDs；一行标志比排除清单更干净。
            Native.SetWindowDisplayAffinity(_hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        }

        // snapkit M1：有冻结帧时由 Paint 自绘整屏（选区外压暗、选区内原亮度），窗口本身不透明。
        if (_options.FrozenFrame is { } frame)
        {
            try
            {
                state.Backdrop = new FrozenBackdrop(frame, rect.Width, rect.Height, _options.DimAlpha);
            }
            catch (Exception error)
            {
                // 建背景失败不影响截图：退回上游的半透明遮罩。
                OverlayTrace.Write($"冻结帧背景构建失败，退回半透明遮罩：{error.Message}");
            }
        }

        var windowAlpha = state.Backdrop is null ? _options.DimAlpha : (byte)255;

        // ⚠️ 必须 WS_EX_LAYERED（上面 CreateWindowEx 已带），否则这里静默失败 ——
        // 窗口完全不透明：先显示未初始化表面（蓝块垃圾），填黑后就是全黑屏。
        if (!Native.SetLayeredWindowAttributes(_hwnd, 0, windowAlpha, Native.LWA_ALPHA))
        {
            var err = Marshal.GetLastWin32Error();
            States.TryRemove(_hwnd, out _);
            state.Backdrop?.Dispose();
            Native.DestroyWindow(_hwnd);
            _completion.TrySetException(new InvalidOperationException(
                $"SetLayeredWindowAttributes 失败，Win32 错误 {err}（缺 WS_EX_LAYERED？）"));
            _ready.Set();
            return;
        }

        if (_options.PresetSelection is { } preset)
        {
            // 预设选区是客户区坐标（UI 冒烟测试用）。
            state.Model.SetSelection(new PixelRect(
                (int)preset.X, (int)preset.Y, (int)(preset.X + preset.Width), (int)(preset.Y + preset.Height)));
        }

        _hook = new KeyboardHook { Filter = vk => FilterKey(state, vk) };
        Diagnostics = Diagnostics with { KeyboardHookInstalled = _hook.IsInstalled };

        // 吸附目标在后台枚举；到达后切回本线程更新（Task 续体不在本线程上）。
        _options.SnapTargets?.ContinueWith(
            _ => Native.PostMessage(_hwnd, Native.WM_APP_SNAP, IntPtr.Zero, IntPtr.Zero),
            TaskScheduler.Default);

        // 快捷键按下即变十字光标 —— 对应 Mac 在覆盖层出现之前就设好光标。
        Native.SetCursor(Native.LoadCursor(IntPtr.Zero, Native.IDC_CROSS));

        // SW_SHOWNOACTIVATE —— 显示但**不激活**，这是方案的命门。
        // 对应 Mac: orderFrontRegardless() + canBecomeMain = false
        Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
        Native.UpdateWindow(_hwnd);

        // 覆盖层已就位，此时取样前台窗口才能判断焦点是否被抢。
        Diagnostics = Diagnostics with { ForegroundDuring = Native.GetForegroundWindow() };

        _ready.Set();
        RunMessageLoop(state);
    }

    private void RunMessageLoop(OverlayState state)
    {
        while (true)
        {
            // MsgWaitForMultipleObjects 让线程在无消息时休眠，避免空转烧 CPU。
            Native.MsgWaitForMultipleObjects(0, null, false, 100, Native.QS_ALLINPUT);

            while (Native.PeekMessage(out var msg, IntPtr.Zero, 0, 0, Native.PM_REMOVE))
            {
                if (msg.message == Native.WM_QUIT)
                {
                    Complete(OverlayOutcome.Cancelled());
                    return;
                }

                Native.TranslateMessage(in msg);
                Native.DispatchMessage(in msg);

                if (state.IsFinished)
                {
                    return;
                }
            }

            if (state.IsFinished)
            {
                return;
            }
        }
    }

    // ── 键盘 ────────────────────────────────────────────────────────

    /// <summary>
    /// 钩子过滤器（在本窗口线程上同步调用）：决定哪些键归覆盖层、不再传给下层应用。
    /// 只做判断，真正的处理投递回窗口过程，保证钩子回调足够快。
    /// </summary>
    private bool FilterKey(OverlayState state, int vk)
    {
        if (state.IsFinished || _hwnd == IntPtr.Zero)
        {
            return false;
        }

        var phase = state.Model.Phase;
        var handled = vk switch
        {
            KeyboardHook.VkEscape => true,
            KeyboardHook.VkReturn => state.ScreenSelection() is not null && state.UsesToolbar,
            KeyboardHook.VkLeft or KeyboardHook.VkRight or KeyboardHook.VkUp or KeyboardHook.VkDown =>
                phase == SelectionPhase.Selected,
            VkC => ShowsMagnifier(state),
            _ => false,
        };

        if (handled)
        {
            Diagnostics.SawKeyViaHook = true;
            Native.PostMessage(_hwnd, Native.WM_APP_KEY, (IntPtr)vk, IntPtr.Zero);
        }

        return handled;
    }

    private void HandleKey(OverlayState state, int vk)
    {
        switch (vk)
        {
            case KeyboardHook.VkEscape:
                Complete(OverlayOutcome.Cancelled());
                return;

            // 对应 Mac: showsActionToolbar && (36 || 76) 且有选区 → 提交为 copyImage。
            // 无操作栏的快捷键直达模式不接受 Enter（FilterKey 已挡住）。
            case KeyboardHook.VkReturn:
                if (state.ScreenSelection() is { } selection)
                {
                    Complete(OverlayOutcome.Selected(selection, OverlayTrigger.EnterKey));
                }

                return;

            case KeyboardHook.VkLeft: state.Model.Nudge(-1, 0); break;
            case KeyboardHook.VkRight: state.Model.Nudge(1, 0); break;
            case KeyboardHook.VkUp: state.Model.Nudge(0, -1); break;
            case KeyboardHook.VkDown: state.Model.Nudge(0, 1); break;

            case VkC:
                if (state.Backdrop?.TryGetPixel(state.Cursor.x, state.Cursor.y, out var r, out var g, out var b) == true)
                {
                    Native.SetClipboardText(state.Hwnd, $"#{r:X2}{g:X2}{b:X2}");
                }

                return;
        }

        Invalidate(state);
    }

    private void Complete(OverlayOutcome outcome)
    {
        Diagnostics = Diagnostics with { ForegroundAfter = Native.GetForegroundWindow() };

        if (_hwnd != IntPtr.Zero)
        {
            if (States.TryRemove(_hwnd, out var state))
            {
                state.IsFinished = true;
                state.Backdrop?.Dispose();
                state.Backdrop = null;
            }

            Native.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        _hook?.Dispose();
        _hook = null;

        if (_completion.TrySetResult(outcome))
        {
            Completed?.Invoke(outcome);
        }
    }

    // ── 窗口过程 ────────────────────────────────────────────────────

    private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (!States.TryGetValue(hwnd, out var state))
        {
            return Native.DefWindowProc(hwnd, message, wParam, lParam);
        }

        var model = state.Model;

        switch (message)
        {
            case Native.WM_SETCURSOR:
                // 低字节为命中测试码；仅当光标位于客户区时才覆盖。
                if ((lParam.ToInt64() & 0xFFFF) == 1)
                {
                    Native.SetCursor(Native.LoadCursor(IntPtr.Zero, CursorFor(state)));
                    return IntPtr.Zero;
                }

                break;

            case Native.WM_MOUSEMOVE:
            {
                var point = LParamToPoint(lParam);
                state.Cursor = point;

                if (state.ToolbarVisible)
                {
                    state.ToolbarHover = HitTestToolbar(state, point);
                }

                model.MouseMove(point.x, point.y);
                Invalidate(state);
                return IntPtr.Zero;
            }

            case Native.WM_LBUTTONDOWN:
            {
                var point = LParamToPoint(lParam);

                if (state.ToolbarVisible && HitTestToolbar(state, point) is var hit and >= 0)
                {
                    var (_, label, action) = state.ToolbarButtons[hit];
                    OverlayTrace.Write($"工具栏动作索引={action} 标签={label}");
                    if (state.ScreenSelection() is { } selection)
                    {
                        Complete(OverlayOutcome.Selected(selection, OverlayTrigger.Drag, action));
                    }

                    return IntPtr.Zero;
                }

                if (model.MouseDown(point.x, point.y))
                {
                    Native.SetCapture(hwnd);
                    state.IsCapturingMouse = true;
                }

                Invalidate(state);
                return IntPtr.Zero;
            }

            case Native.WM_LBUTTONUP:
            {
                if (!state.IsCapturingMouse)
                {
                    return IntPtr.Zero;
                }

                state.IsCapturingMouse = false;
                Native.ReleaseCapture();

                var point = LParamToPoint(lParam);
                model.MouseUp(point.x, point.y);

                // 快捷键直达模式（无操作栏）：选区一确定就完成，与上游一致。
                if (!state.UsesToolbar && model.Phase == SelectionPhase.Selected
                    && state.ScreenSelection() is { } selection)
                {
                    Complete(OverlayOutcome.Selected(selection, OverlayTrigger.Drag));
                    return IntPtr.Zero;
                }

                Invalidate(state);
                return IntPtr.Zero;
            }

            case Native.WM_LBUTTONDBLCLK:
            {
                // 双击选区内 = 完成（复制）。第一下单击可能刚选中一个吸附窗口，双击即“截这个窗口”。
                var point = LParamToPoint(lParam);
                if (model.Phase == SelectionPhase.Selected
                    && model.HitTest(point.x, point.y) != SelectionHit.None
                    && state.ScreenSelection() is { } selection)
                {
                    Complete(OverlayOutcome.Selected(selection, OverlayTrigger.EnterKey));
                }

                return IntPtr.Zero;
            }

            case Native.WM_RBUTTONDOWN:
            {
                // 对标微信：有选区时右键清除选区重新选；没有选区时退出。
                var point = LParamToPoint(lParam);
                if (state.IsCapturingMouse)
                {
                    state.IsCapturingMouse = false;
                    Native.ReleaseCapture();
                }

                if (model.RightClick(point.x, point.y))
                {
                    Complete(OverlayOutcome.Cancelled());
                }
                else
                {
                    Invalidate(state);
                }

                return IntPtr.Zero;
            }

            case Native.WM_KEYDOWN:
                // 覆盖层通常收不到按键（窗口未激活），此分支是兜底；正常路径由键盘钩子处理。
                HandleKey(state, (int)wParam.ToInt64());
                return IntPtr.Zero;

            case Native.WM_APP_KEY:
                HandleKey(state, (int)wParam.ToInt64());
                return IntPtr.Zero;

            case Native.WM_APP_SNAP:
                ApplySnapTargets(state);
                return IntPtr.Zero;

            case Native.WM_APP_CANCEL:
                Complete(OverlayOutcome.Cancelled());
                return IntPtr.Zero;

            case Native.WM_APP_ENTER:
                if (state.ScreenSelection() is { } entered)
                {
                    Complete(OverlayOutcome.Selected(entered, OverlayTrigger.EnterKey));
                }

                return IntPtr.Zero;

            case Native.WM_ERASEBKGND:
                // 冻结帧模式下 Paint 每次都整屏自绘，擦背景只会多一次黑闪。
                if (state.Backdrop is not null)
                {
                    return (IntPtr)1;
                }

                // 遮罩 = 黑色窗口 + LWA_ALPHA(107)（Mac: black 0.42 dim）。
                // 类画刷为 NULL 且 Paint 只画交互元素 —— 背景不自绘的话，
                // 客户区就是未初始化的 DWM 表面（整屏蓝块 + 竖条纹垃圾）。
                Native.GetClientRect(hwnd, out var bgRect);
                Native.FillRect(wParam, ref bgRect, Native.GetStockObject(Native.BLACK_BRUSH));
                return (IntPtr)1;

            case Native.WM_PAINT:
                Paint(hwnd, state);
                return IntPtr.Zero;

            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return Native.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private static void ApplySnapTargets(OverlayState state)
    {
        if (state.Options.SnapTargets is not { IsCompletedSuccessfully: true } task)
        {
            return;
        }

        var targets = task.Result
            .Select(r => r.Offset(-state.ScreenOriginX, -state.ScreenOriginY))
            .ToList();
        state.Model.SetSnapTargets(targets, state.Cursor.x, state.Cursor.y);
        Invalidate(state);
    }

    private static nint CursorFor(OverlayState state)
    {
        var cursor = state.Cursor;
        if (state.ToolbarVisible && HitTestToolbar(state, cursor) >= 0)
        {
            return Native.IDC_ARROW;
        }

        var hit = state.Model.AdjustingHit is not SelectionHit.None and var adjusting
            ? adjusting
            : state.Model.HitTest(cursor.x, cursor.y);

        return hit switch
        {
            SelectionHit.Move => Native.IDC_SIZEALL,
            SelectionHit.Left or SelectionHit.Right => Native.IDC_SIZEWE,
            SelectionHit.Top or SelectionHit.Bottom => Native.IDC_SIZENS,
            SelectionHit.TopLeft or SelectionHit.BottomRight => Native.IDC_SIZENWSE,
            SelectionHit.TopRight or SelectionHit.BottomLeft => Native.IDC_SIZENESW,
            _ => state.Model.Phase == SelectionPhase.Selected ? Native.IDC_ARROW : Native.IDC_CROSS,
        };
    }

    // ── 绘制 ────────────────────────────────────────────────────────

    private void Paint(IntPtr hwnd, OverlayState state)
    {
        var windowDc = Native.BeginPaint(hwnd, out var ps);
        try
        {
            var model = state.Model;

            // snapkit M1：冻结帧模式 —— 先在后备缓冲上合成背景（高亮区原亮度），
            // 再画交互元素，最后一次性拷到窗口。非冻结帧模式遮罩由 LWA_ALPHA 提供。
            var hdc = state.Backdrop?.BeginFrame(model.Highlight) ?? windowDc;

            if (state.Backdrop is null && model.Phase == SelectionPhase.Idle)
            {
                DrawCrosshair(hdc, state);
            }

            using (var graphics = Graphics.FromHdc(hdc))
            {
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                if (model.Selection is { IsEmpty: false } selection)
                {
                    DrawSelection(graphics, selection, handles: model.Phase != SelectionPhase.Drawing);
                    DrawSizeLabel(graphics, state, selection);
                }
                else if (model.HoverTarget is { } hover)
                {
                    DrawSelection(graphics, hover, handles: false);
                }

                if (state.ToolbarVisible)
                {
                    LayoutToolbar(state);
                    DrawToolbar(graphics, state);
                }
            }

            if (ShowsMagnifier(state))
            {
                DrawMagnifier(hdc, state);
            }

            state.Backdrop?.Present(windowDc);
        }
        finally
        {
            Native.EndPaint(hwnd, in ps);
        }
    }

    /// <summary>放大镜在框选前、框选中、拉手柄时显示（平移选区时不显示，对标微信）。</summary>
    private static bool ShowsMagnifier(OverlayState state) =>
        state.Backdrop is not null
        && state.Model.Phase switch
        {
            SelectionPhase.Idle or SelectionPhase.Drawing => true,
            SelectionPhase.Adjusting => state.Model.AdjustingHit != SelectionHit.Move,
            _ => false,
        };

    private static void DrawCrosshair(IntPtr hdc, OverlayState state)
    {
        var pen = Native.CreatePen(Native.PS_SOLID, 1, Native.AccentColorRef);
        var old = Native.SelectObject(hdc, pen);

        Native.MoveToEx(hdc, 0, state.Cursor.y, IntPtr.Zero);
        Native.LineTo(hdc, state.ScreenWidth, state.Cursor.y);

        Native.MoveToEx(hdc, state.Cursor.x, 0, IntPtr.Zero);
        Native.LineTo(hdc, state.Cursor.x, state.ScreenHeight);

        Native.SelectObject(hdc, old);
        Native.DeleteObject(pen);
    }

    private static readonly Color Accent = Color.FromArgb(255, 0, 128, 255);

    /// <summary>选区框（空心，不盖住选区内容）+ 可选的 8 个手柄。</summary>
    private static void DrawSelection(Graphics graphics, PixelRect r, bool handles)
    {
        using var pen = new Pen(Accent, 2);
        graphics.DrawRectangle(pen, r.Left, r.Top, r.Width - 1, r.Height - 1);

        if (!handles)
        {
            return;
        }

        const int size = 6;
        var midX = r.Left + r.Width / 2;
        var midY = r.Top + r.Height / 2;
        using var fill = new SolidBrush(Accent);
        foreach (var (x, y) in new[]
                 {
                     (r.Left, r.Top), (midX, r.Top), (r.Right, r.Top),
                     (r.Left, midY), (r.Right, midY),
                     (r.Left, r.Bottom), (midX, r.Bottom), (r.Right, r.Bottom),
                 })
        {
            graphics.FillRectangle(fill, x - size / 2, y - size / 2, size, size);
        }
    }

    /// <summary>选区左上角上方的尺寸标签（放不下时放进选区内）。</summary>
    private static void DrawSizeLabel(Graphics graphics, OverlayState state, PixelRect r)
    {
        var text = $"{r.Width} × {r.Height}";
        var size = graphics.MeasureString(text, LabelFont);
        var width = (int)Math.Ceiling(size.Width) + 8;
        var height = (int)Math.Ceiling(size.Height) + 2;

        var x = Math.Clamp(r.Left, 0, Math.Max(0, state.ScreenWidth - width));
        var y = r.Top - height - 4;
        if (y < 0)
        {
            y = r.Top + 4;
        }

        var box = new RectangleF(x, y, width, height);
        using var path = RoundedRectPath(box, 3);
        using var background = new SolidBrush(Color.FromArgb(200, 0, 0, 0));
        graphics.FillPath(background, path);
        graphics.DrawString(text, LabelFont, Brushes.White, x + 4, y + 1);
    }

    /// <summary>放大镜 + 坐标与颜色信息，放在光标右下方，越界时翻到另一侧。</summary>
    private static void DrawMagnifier(IntPtr hdc, OverlayState state)
    {
        var backdrop = state.Backdrop!;
        var cx = state.Cursor.x;
        var cy = state.Cursor.y;

        const int zoomSize = ZoomSource * ZoomFactor;
        const int infoHeight = 46;
        const int offset = 20;

        var x = cx + offset;
        var y = cy + offset;
        if (x + zoomSize > state.ScreenWidth)
        {
            x = cx - offset - zoomSize;
        }

        if (y + zoomSize + infoHeight > state.ScreenHeight)
        {
            y = cy - offset - zoomSize - infoHeight;
        }

        var zoom = new Native.RECT(x, y, x + zoomSize, y + zoomSize);
        backdrop.DrawZoom(hdc, zoom, cx, cy, ZoomSource);

        backdrop.TryGetPixel(cx, cy, out var r, out var g, out var b);

        using var graphics = Graphics.FromHdc(hdc);

        // 中心像素的十字辅助线 + 中心像素框。
        var center = (ZoomSource / 2) * ZoomFactor;
        using (var guide = new SolidBrush(Color.FromArgb(110, 0, 128, 255)))
        {
            graphics.FillRectangle(guide, x, y + center, zoomSize, ZoomFactor);
            graphics.FillRectangle(guide, x + center, y, ZoomFactor, zoomSize);
        }

        using (var outline = new Pen(Color.White, 1))
        {
            graphics.DrawRectangle(outline, x + center, y + center, ZoomFactor - 1, ZoomFactor - 1);
            graphics.DrawRectangle(outline, x, y, zoomSize - 1, zoomSize - 1);
        }

        var info = new RectangleF(x, y + zoomSize, zoomSize, infoHeight);
        using (var background = new SolidBrush(Color.FromArgb(220, 0, 0, 0)))
        {
            graphics.FillRectangle(background, info);
        }

        using (var swatch = new SolidBrush(Color.FromArgb(r, g, b)))
        {
            graphics.FillRectangle(swatch, x + 6, y + zoomSize + 6, 12, 12);
        }

        graphics.DrawString($"#{r:X2}{g:X2}{b:X2}  ({cx + state.ScreenOriginX}, {cy + state.ScreenOriginY})",
            LabelFont, Brushes.White, x + 22, y + zoomSize + 4);
        graphics.DrawString("按 C 复制色值", LabelFont, Brushes.Gainsboro, x + 6, y + zoomSize + 24);
    }

    /// <summary>布局动作按钮：水平排列，选区下方；越出屏幕则翻到选区上方，再不行放进选区内。</summary>
    private static void LayoutToolbar(OverlayState state)
    {
        state.ToolbarButtons.Clear();
        var actions = state.Options.ToolbarActions;
        if (actions is null || actions.Count == 0 || state.Model.Selection is not { } sel)
        {
            return;
        }

        const int buttonWidth = 48;
        const int buttonHeight = 32;
        const int gap = 3;
        const int padding = 5;
        const int margin = 8;

        var totalWidth = padding * 2 + actions.Count * buttonWidth + (actions.Count - 1) * gap;
        var totalHeight = buttonHeight + padding * 2;

        // 对标微信：右对齐选区右下角。
        var x = Math.Clamp(sel.Right - totalWidth, 4, Math.Max(4, state.ScreenWidth - totalWidth - 4));

        var y = sel.Bottom + margin;
        if (y + totalHeight > state.ScreenHeight)
        {
            y = sel.Top - margin - totalHeight;
        }

        if (y < 0)
        {
            y = Math.Max(4, sel.Bottom - margin - totalHeight);
        }

        state.ToolbarBounds = new Native.RECT(x, y, x + totalWidth, y + totalHeight);

        for (var i = 0; i < actions.Count; i++)
        {
            var bx = x + padding + i * (buttonWidth + gap);
            var by = y + padding;
            state.ToolbarButtons.Add(
                (new Native.RECT(bx, by, bx + buttonWidth, by + buttonHeight),
                    actions[i].Label, actions[i].Action));
        }
    }

    /// <summary>绘制操作栏：深色圆角底 + 动作按钮（悬停高亮）。</summary>
    private static void DrawToolbar(Graphics graphics, OverlayState state)
    {
        var bounds = state.ToolbarBounds;
        var rect = new RectangleF(bounds.left, bounds.top, bounds.Width, bounds.Height);
        using var path = RoundedRectPath(rect, 10);
        using var background = new SolidBrush(Color.FromArgb(246, 24, 24, 30));
        graphics.FillPath(background, path);
        using var outline = new Pen(Color.FromArgb(60, 255, 255, 255), 1);
        graphics.DrawPath(outline, path);

        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };

        for (var i = 0; i < state.ToolbarButtons.Count; i++)
        {
            var (buttonRect, label, _) = state.ToolbarButtons[i];
            var hovered = i == state.ToolbarHover;
            var buttonBounds = new RectangleF(buttonRect.left, buttonRect.top, buttonRect.Width, buttonRect.Height);

            if (hovered)
            {
                using var hoverBrush = new SolidBrush(Color.FromArgb(210, 200, 60, 50));
                using var hoverPath = RoundedRectPath(buttonBounds, 7);
                graphics.FillPath(hoverBrush, hoverPath);
            }

            using var textBrush = new SolidBrush(hovered ? Color.White : Color.FromArgb(225, 235, 240));
            graphics.DrawString(label, ToolbarFont, textBrush, buttonBounds, format);
        }
    }

    /// <summary>连续圆角矩形路径（GDI+）。</summary>
    private static System.Drawing.Drawing2D.GraphicsPath RoundedRectPath(RectangleF bounds, float radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        var diameter = radius * 2;
        if (diameter <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static int HitTestToolbar(OverlayState state, Native.POINT point)
    {
        for (var i = 0; i < state.ToolbarButtons.Count; i++)
        {
            var r = state.ToolbarButtons[i].Rect;
            if (point.x >= r.left && point.x < r.right && point.y >= r.top && point.y < r.bottom)
            {
                return i;
            }
        }

        return -1;
    }

    private static void Invalidate(OverlayState state)
    {
        var full = new Native.RECT(0, 0, state.ScreenWidth, state.ScreenHeight);
        // bErase 必须为 true：否则重绘不擦背景，1px 准线在鼠标扫过的每个
        // 位置堆积成巨型十字带（实测：HDR 屏上还带过曝发光）。冻结帧模式下擦除被 WM_ERASEBKGND 跳过。
        Native.InvalidateRect(state.Hwnd, in full, true);
    }

    private static Native.POINT LParamToPoint(IntPtr lParam)
    {
        var value = lParam.ToInt64();
        return new Native.POINT((short)(value & 0xFFFF), (short)((value >> 16) & 0xFFFF));
    }

    private static Native.RECT GetMonitorRect(IntPtr monitor)
    {
        var info = Native.MONITORINFO.Create();
        return Native.GetMonitorInfo(monitor, ref info) ? info.rcMonitor : GetPrimaryRect();
    }

    private static Native.RECT GetPrimaryRect()
    {
        var info = Native.MONITORINFO.Create();
        var primary = Native.MonitorFromPoint(new Native.POINT(0, 0), Native.MONITOR_DEFAULTTOPRIMARY);
        return Native.GetMonitorInfo(primary, ref info) ? info.rcMonitor : new Native.RECT(0, 0, 1920, 1080);
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered)
            {
                return;
            }

            _classWndProc = StaticWndProc;

            unsafe
            {
                fixed (char* className = WindowClassName)
                {
                    var wc = new Native.WNDCLASSEXW
                    {
                        cbSize = (uint)sizeof(Native.WNDCLASSEXW),
                        style = 0x0003 | 0x0008,   // CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS（双击完成）
                        lpfnWndProc = _classWndProc,
                        cbClsExtra = 0,
                        cbWndExtra = 0,
                        hInstance = Native.GetModuleHandle(null),
                        hIcon = IntPtr.Zero,
                        hCursor = Native.LoadCursor(IntPtr.Zero, Native.IDC_CROSS),
                        hbrBackground = IntPtr.Zero,
                        lpszMenuName = null,
                        lpszClassName = WindowClassName,
                        hIconSm = IntPtr.Zero,
                    };

                    if (Native.RegisterClassEx(in wc) == 0)
                    {
                        // 已注册（ERROR_CLASS_ALREADY_EXISTS）时视为成功 ——
                        // 静态类名在多次 Show 之间复用是预期行为。
                        if (Marshal.GetLastWin32Error() != Native.ERROR_CLASS_ALREADY_EXISTS)
                        {
                            throw new InvalidOperationException(
                                $"RegisterClassEx 失败，Win32 错误 {Marshal.GetLastWin32Error()}");
                        }
                    }
                }
            }

            _classRegistered = true;
        }
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam) =>
        Current?.WndProc(hwnd, message, wParam, lParam) ?? Native.DefWindowProc(hwnd, message, wParam, lParam);

    // 单实例约定：同一时刻只允许一个覆盖层（Mac 版同样如此，
    // SelectionOverlayController 用 panel == nil && !isStarting 做重入保护）。
    [ThreadStatic]
    private static SelectionOverlay? Current;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hook?.Dispose();
        _ready.Dispose();
    }
}
