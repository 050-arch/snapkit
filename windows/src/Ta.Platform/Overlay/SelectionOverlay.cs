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
    private const int VkZ = 0x5A;
    private const int VkS = 0x53;
    private const int VkA = 0x41;

    private static readonly ConcurrentDictionary<IntPtr, OverlayState> States = new();
    private static readonly object ClassLock = new();
    private static Native.WndProcDelegate? _classWndProc;
    private static bool _classRegistered;

    private static readonly Font LabelFont = new("Microsoft YaHei", 9f, FontStyle.Regular, GraphicsUnit.Point);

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

    /// <summary>结束时写字用的样子，宿主存下来下次接着用；还没结束时为 null。</summary>
    public TextStyle? TextStyle { get; private set; }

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

        // 表情二级栏用的彩色 emoji：Direct2D 首次初始化较慢，提前渲染并缓存（snapkit M3c）。
        foreach (var emoji in AnnotationSession.EmojiPalette)
        {
            ToolbarPainter.EmojiImage(emoji, 20);
        }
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

        if (_options.TextStyle is { } style)
        {
            state.Annotations.Style = style;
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
        // 正在输入文字时所有按键都归文字框（它有焦点，自己处理 Esc / Ctrl+Enter），钩子一个也不吞。
        if (state.IsFinished || _hwnd == IntPtr.Zero || state.IsTextEditing)
        {
            return false;
        }

        var phase = state.Model.Phase;
        var handled = vk switch
        {
            KeyboardHook.VkEscape => true,
            KeyboardHook.VkReturn => state.ScreenSelection() is not null && state.UsesToolbar,
            KeyboardHook.VkLeft or KeyboardHook.VkRight or KeyboardHook.VkUp or KeyboardHook.VkDown =>
                phase == SelectionPhase.Selected && !state.Model.IsLocked,
            VkC => ShowsMagnifier(state),
            VkZ => Native.IsKeyDown(Native.VK_CONTROL) && state.Annotations.CanUndo,
            VkA => Native.IsKeyDown(Native.VK_CONTROL) && !state.Model.IsLocked
                   && phase is SelectionPhase.Idle or SelectionPhase.Selected,
            VkS => Native.IsKeyDown(Native.VK_CONTROL) && state.Options.QuickSaveAction is not null
                   && state.UsesToolbar && state.ScreenSelection() is not null,
            Native.VK_DELETE or Native.VK_BACK => state.Annotations.Selected is not null,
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
            case KeyboardHook.VkEscape when state.Menu is not null:
                state.Menu = null;
                break;

            case KeyboardHook.VkEscape:
                Complete(OverlayOutcome.Cancelled());
                return;

            // 对应 Mac: showsActionToolbar && (36 || 76) 且有选区 → 提交为 copyImage。
            // 无操作栏的快捷键直达模式不接受 Enter（FilterKey 已挡住）。
            case KeyboardHook.VkReturn:
                CompleteSelected(state, OverlayTrigger.EnterKey);
                return;

            case VkZ:
                Undo(state);
                return;

            case VkA:
                state.Model.SelectAll();
                break;

            case VkS:
                CompleteSelected(state, OverlayTrigger.EnterKey, state.Options.QuickSaveAction);
                return;

            case Native.VK_DELETE:
            case Native.VK_BACK:
                if (state.Annotations.DeleteSelected())
                {
                    RefreshAnnotationLayer(state);
                }

                break;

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

    /// <summary>以当前选区（连同已画的标注）完成。</summary>
    private void CompleteSelected(OverlayState state, OverlayTrigger trigger, int? action = null)
    {
        if (state.ScreenSelection() is not { } selection)
        {
            return;
        }

        // 还在输入的文字算数：先提交再输出（点“完成”时不该丢掉刚打的字）。
        FinishText(state);
        state.Annotations.CancelDraft();
        var annotations = state.Annotations.HasOperations ? state.Annotations.Operations.ToList() : null;
        Complete(OverlayOutcome.Selected(selection, trigger, action, annotations));
    }

    /// <summary>工具栏“截全屏”：不管选区多大，对整个屏幕执行动作。</summary>
    private void CompleteWholeScreen(OverlayState state, int action)
    {
        FinishText(state);
        state.Annotations.CancelDraft();

        // 标注坐标是相对选区的；输出换成全屏后要挪到原来的位置上。
        var origin = state.SelectionOrEmpty;
        var annotations = state.Annotations.HasOperations
            ? state.Annotations.Operations
                .Select(operation => AnnotationGeometry.Translate(operation, origin.Left, origin.Top))
                .ToList()
            : null;

        state.Model.SetSelection(state.Model.Bounds);
        if (state.ScreenSelection() is { } screen)
        {
            Complete(OverlayOutcome.Selected(screen, OverlayTrigger.Drag, action, annotations));
        }
    }

    private static void Undo(OverlayState state)
    {
        if (state.Annotations.Undo())
        {
            RefreshAnnotationLayer(state);
            Invalidate(state);
        }
    }

    // ── 写字（U4）──────────────────────────────────────────────────

    private const int CaretBlinkMs = 530;
    private const int FramePad = 4;
    private static readonly UIntPtr CaretTimer = (UIntPtr)1;
    private static readonly Color FrameColor = Color.FromArgb(255, 0, 122, 255);

    /// <summary>在点的地方开始写。点的位置对着第一行字的中间；离右边、下边太近就往里挪一点。</summary>
    private static void StartText(OverlayState state, Native.POINT point)
    {
        var selection = state.SelectionOrEmpty;
        var size = state.Annotations.FontSize;
        var x = Math.Clamp(point.x - selection.Left, 0, Math.Max(0, selection.Width - size * 6));
        var y = Math.Clamp(point.y - selection.Top - size * 0.7, 0, Math.Max(0, selection.Height - size * 1.3));
        state.Annotations.BeginText(x, y);
        OpenTextInput(state);
    }

    /// <summary>回去改第 index 个文字，光标放到点的地方。</summary>
    private static bool EditText(OverlayState state, int index, Native.POINT point)
    {
        if (!state.Annotations.BeginEditText(index))
        {
            return false;
        }

        OpenTextInput(state);
        RefreshAnnotationLayer(state, exceptIndex: index);
        var at = TextIndexAt(state, point);
        state.TextInput!.Select(at, at);
        return true;
    }

    private static void OpenTextInput(OverlayState state)
    {
        var text = state.Annotations.EditingText!;
        var selection = state.SelectionOrEmpty;
        var box = new TextInputBox(
            state.Hwnd,
            state.ScreenOriginX + selection.Left + (int)text.Origin.X,
            state.ScreenOriginY + selection.Top + (int)text.Origin.Y,
            (int)Math.Round(text.FontSize),
            text.Text);

        state.TextInput = box;
        state.TookForeground = true;
        state.Model.IsLocked = true;
        box.Changed += () => OnTextChanged(state);
        box.Done += () =>
        {
            // 开着小菜单时 Esc 只关菜单。
            if (state.Menu is not null)
            {
                state.Menu = null;
                Invalidate(state);
                return;
            }

            FinishText(state);
        };
        SetTimer(state.Hwnd, CaretTimer, CaretBlinkMs, IntPtr.Zero);
        OnTextChanged(state);
    }

    private static void OnTextChanged(OverlayState state)
    {
        if (state.TextInput is not { IsOpen: true } box)
        {
            return;
        }

        state.Annotations.UpdateText(box.Text);
        state.CaretSince = Environment.TickCount64;

        // 候选框挨着组字的起点。
        var view = TextView.Of(state)!.Value;
        var caret = TextLayout.CaretAt(view.Text, view.Lines, view.Font,
            view.CompositionEnd > view.CompositionStart ? view.CompositionStart : view.SelectionEnd);
        var selection = state.SelectionOrEmpty;
        box.PlaceCaretAt(
            state.ScreenOriginX + selection.Left + (int)(view.Origin.X + caret.X),
            state.ScreenOriginY + selection.Top + (int)(view.Origin.Y + caret.Y));
        Invalidate(state);
    }

    /// <summary>写完：字留在图上（空的就算了），保持选中，可以接着拖。</summary>
    private static void FinishText(OverlayState state)
    {
        if (state.TextInput is not { } box)
        {
            return;
        }

        // 超出选区的地方已经自动折行，照屏幕上看到的样子定下来。
        if (TextView.Of(state, withComposition: false) is { } view)
        {
            state.Annotations.UpdateText(TextLayout.Join(view.Text, view.Lines));
        }

        state.TextInput = null;
        state.Menu = null;
        state.TextSelectAnchor = null;
        box.Dispose();
        KillTimer(state.Hwnd, CaretTimer);
        state.Annotations.EndText();
        RefreshAnnotationLayer(state);
        Invalidate(state);
    }

    /// <summary>字体、字号、颜色变了：屏幕上跟着变。</summary>
    private static void ShowNewStyle(OverlayState state)
    {
        RefreshAnnotationLayer(state, exceptIndex: state.Annotations.EditingIndex);
        OnTextChanged(state);
        Invalidate(state);
    }

    private static void ClickPart(OverlayState state, OptionsBarLayout bar, OptionsPart part)
    {
        var annotations = state.Annotations;
        switch (part)
        {
            case OptionsPart.Smaller:
                annotations.SetTextSize(annotations.FontSize - 2);
                break;
            case OptionsPart.Larger:
                annotations.SetTextSize(annotations.FontSize + 2);
                break;
            case OptionsPart.Bold:
                annotations.ToggleBold();
                break;
            case OptionsPart.Plate:
                annotations.TogglePlate();
                break;
            default:
                state.Menu = OptionsMenu.Open(part, bar, annotations, state.ScreenWidth, state.ScreenHeight);
                break;
        }
    }

    /// <summary>正在写的文字排好版的样子，连同输入法还没上屏的字。</summary>
    private readonly record struct TextView(
        string Text, IReadOnlyList<TextLayout.Line> Lines, TextFont Font, Ta.Core.Agent.AnnotationPoint Origin,
        int SelectionStart, int SelectionEnd, int CompositionStart, int CompositionEnd)
    {
        public static TextView? Of(OverlayState state, bool withComposition = true)
        {
            if (state.TextInput is not { IsOpen: true } box || state.Annotations.EditingText is not { } editing)
            {
                return null;
            }

            var text = box.Text;
            var (start, end) = box.Selection;
            var composing = withComposition ? box.Composition : string.Empty;
            if (composing.Length > 0)
            {
                text = text[..start] + composing + text[end..];
                end = start;
            }

            var room = Math.Max(editing.FontSize * 4, state.SelectionOrEmpty.Width - editing.Origin.X);
            var font = TextFont.Of(editing);
            return new TextView(text, TextLayout.Wrap(text, font, room), font, editing.Origin,
                start, end, start, start + composing.Length);
        }

        public double Size => Font.Size;

        /// <summary>文字占的地方（选区内坐标）。</summary>
        public RectangleF Bounds
        {
            get
            {
                var width = 0;
                foreach (var line in Lines)
                {
                    width = Math.Max(width, TextLayout.Offsets(Text.Substring(line.Start, line.Length), Font)[^1]);
                }

                return new RectangleF((float)Origin.X, (float)Origin.Y,
                    (float)Math.Max(width, Size), (float)(Lines.Count * Size * TextLayout.LineSpacing));
            }
        }
    }

    private static int TextIndexAt(OverlayState state, Native.POINT point)
    {
        if (TextView.Of(state, withComposition: false) is not { } view)
        {
            return 0;
        }

        var selection = state.SelectionOrEmpty;
        return TextLayout.IndexAt(view.Text, view.Lines, view.Font,
            point.x - selection.Left - view.Origin.X, point.y - selection.Top - view.Origin.Y);
    }

    /// <summary>选中文字右下角的圆点（拉它改大小），客户区坐标。</summary>
    private static PointF? ScaleHandle(OverlayState state)
    {
        if (state.Annotations.Selected is not { Text: not null } op || state.Annotations.IsDrafting)
        {
            return null;
        }

        var b = AnnotationGeometry.Bounds(op);
        var selection = state.SelectionOrEmpty;
        return new PointF(
            (float)(selection.Left + b.X + b.Width + FramePad),
            (float)(selection.Top + b.Y + b.Height + FramePad));
    }

    private static bool OnScaleHandle(OverlayState state, int x, int y) =>
        ScaleHandle(state) is { } handle && Math.Abs(x - handle.X) <= 9 && Math.Abs(y - handle.Y) <= 9;

    /// <summary>
    /// 用最终出图的渲染器画一段文字，写的时候、拖的时候和存出来的一模一样。只画文字所在的一小块。
    /// </summary>
    private static void DrawLiveText(
        Graphics g, OverlayState state, PixelRect selection, Ta.Core.Agent.AnnotationOperation op, int? exceptIndex)
    {
        if (state.TextImage?.Op != op)
        {
            state.TextImage?.Image.Dispose();
            state.TextImage = RenderLiveText(state, op, exceptIndex);
        }

        if (state.TextImage is { } drawn)
        {
            var at = drawn.At;
            at.Offset(selection.Left, selection.Top);
            g.DrawImage(drawn.Image, at);
        }
    }

    private static (Ta.Core.Agent.AnnotationOperation Op, Bitmap Image, RectangleF At)? RenderLiveText(
        OverlayState state, Ta.Core.Agent.AnnotationOperation op, int? exceptIndex)
    {
        if (state.Options.AnnotationRenderer is not { } render || FrameCrop(state) is not { } crop || op.Text is not { } text)
        {
            return null;
        }

        var scale = state.FrameScale;
        var b = AnnotationGeometry.Bounds(op);
        var pad = text.FontSize / 2;
        var left = Math.Clamp((int)Math.Floor((b.X - pad) * scale), 0, crop.Width);
        var top = Math.Clamp((int)Math.Floor((b.Y - pad) * scale), 0, crop.Height);
        var right = Math.Clamp((int)Math.Ceiling((b.X + b.Width + pad) * scale), 0, crop.Width);
        var bottom = Math.Clamp((int)Math.Ceiling((b.Y + b.Height + pad) * scale), 0, crop.Height);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        // 底下已经画的标注也要带上，不然会被这一小块盖掉。
        var operations = AnnotationGeometry
            .Scale(state.Annotations.Operations.Where((_, i) => i != exceptIndex).Append(op).ToList(), scale)
            .Select(o => AnnotationGeometry.Translate(o, -left, -top))
            .ToList();
        using var image = render(crop.Crop(left, top, right - left, bottom - top), operations);
        return (op, ToolbarPainter.ToBitmap(image), new RectangleF(
            (float)(left / scale), (float)(top / scale), (float)((right - left) / scale), (float)((bottom - top) / scale)));
    }

    /// <summary>正在写的文字：字、选中的底色、组字下划线、光标和外框。</summary>
    private static void DrawEditing(Graphics g, OverlayState state, PixelRect selection)
    {
        if (TextView.Of(state) is not { } view)
        {
            return;
        }

        var editing = state.Annotations.EditingText!;
        var saved = g.Save();
        g.SetClip(new Rectangle(selection.Left, selection.Top, selection.Width, selection.Height));
        if (view.Text.Length > 0)
        {
            DrawLiveText(g, state, selection, Ta.Core.Agent.AnnotationOperation.CreateText(
                editing with { Text = TextLayout.Join(view.Text, view.Lines) }), state.Annotations.EditingIndex);
        }

        g.TranslateTransform((float)(selection.Left + view.Origin.X), (float)(selection.Top + view.Origin.Y));
        var lineHeight = (float)(view.Size * TextLayout.LineSpacing);
        using (var selected = new SolidBrush(Color.FromArgb(80, FrameColor)))
        using (var underline = new Pen(ToolbarPainter.ToColor(editing.Color), 1.5f))
        {
            for (var row = 0; row < view.Lines.Count; row++)
            {
                var line = view.Lines[row];
                var offsets = TextLayout.Offsets(view.Text.Substring(line.Start, line.Length), view.Font);

                (float From, float To)? Span(int start, int end)
                {
                    var from = Math.Clamp(start - line.Start, 0, line.Length);
                    var to = Math.Clamp(end - line.Start, 0, line.Length);
                    return to > from ? (offsets[from], offsets[to]) : null;
                }

                if (Span(view.SelectionStart, view.SelectionEnd) is { } s)
                {
                    g.FillRectangle(selected, s.From, row * lineHeight, s.To - s.From, lineHeight);
                }

                if (Span(view.CompositionStart, view.CompositionEnd) is { } u)
                {
                    g.DrawLine(underline, u.From, (row + 1) * lineHeight, u.To, (row + 1) * lineHeight);
                }
            }
        }

        // 光标：两像素蓝色，外面一圈白，什么底色上都看得见。
        if ((Environment.TickCount64 - state.CaretSince) / CaretBlinkMs % 2 == 0)
        {
            var at = TextLayout.CaretAt(view.Text, view.Lines, view.Font,
                view.CompositionEnd > view.CompositionStart ? view.CompositionEnd : view.SelectionEnd);
            using var halo = new SolidBrush(Color.FromArgb(200, 255, 255, 255));
            using var bar = new SolidBrush(FrameColor);
            var y = (float)at.Y + lineHeight * 0.08f;
            g.FillRectangle(halo, (float)at.X - 1, y - 1, 4, lineHeight + 2);
            g.FillRectangle(bar, (float)at.X, y, 2, lineHeight);
        }

        g.Restore(saved);

        var b = view.Bounds;
        using var pen = new Pen(FrameColor, 1);
        g.DrawRectangle(pen, selection.Left + b.X - FramePad, selection.Top + b.Y - FramePad,
            b.Width + FramePad * 2, b.Height + FramePad * 2);
    }

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint milliseconds, IntPtr callback);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);

    /// <summary>
    /// 用宿主注入的配方渲染器把已提交的标注渲染进选区，作为标注层盖在冻结帧上。
    /// 与最终输出走同一个渲染器，屏幕上看到的就是复制/保存出去的。只在提交、撤销、删除、
    /// 拖动开始/结束时调用。<paramref name="exceptIndex"/> 用于拖动期间：被拖的那个不进标注层，
    /// 由实时预览单独画。
    /// </summary>
    private static void RefreshAnnotationLayer(OverlayState state, int? exceptIndex = null)
    {
        var backdrop = state.Backdrop;
        if (backdrop is null)
        {
            return;
        }

        var visible = state.Annotations.Operations.Where((_, i) => i != exceptIndex).ToList();
        if (visible.Count == 0
            || state.Options.AnnotationRenderer is not { } render
            || FrameCrop(state) is not { } crop)
        {
            backdrop.SetLayer(null, default);
            return;
        }

        try
        {
            var operations = AnnotationGeometry.Scale(visible, state.FrameScale);
            backdrop.SetLayer(render(crop, operations), state.SelectionOrEmpty);
        }
        catch (Exception error)
        {
            OverlayTrace.Write($"标注层渲染失败：{error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>冻结帧上与当前选区对应的那块（冻结帧像素）。</summary>
    private static Ta.Core.Imaging.RgbaBitmap? FrameCrop(OverlayState state)
    {
        if (state.Options.FrozenFrame is not { } frame || state.Model.Selection is not { IsEmpty: false } s)
        {
            return null;
        }

        var scale = state.FrameScale;
        var left = Math.Clamp((int)Math.Round(s.Left * scale), 0, frame.Width - 1);
        var top = Math.Clamp((int)Math.Round(s.Top * scale), 0, frame.Height - 1);
        var right = Math.Clamp((int)Math.Round(s.Right * scale), left + 1, frame.Width);
        var bottom = Math.Clamp((int)Math.Round(s.Bottom * scale), top + 1, frame.Height);
        return frame.Crop(left, top, right - left, bottom - top);
    }

    /// <summary>
    /// 马赛克预览纹理：用同一个渲染器把整块选区像素化（与最终输出同算法、同块大小），
    /// 拖动时用它当画笔纹理，所见即所得。首次使用和换力度时生成。
    /// </summary>
    private static void EnsureMosaicPreview(OverlayState state)
    {
        var strength = state.Annotations.MosaicStrength;
        if ((state.MosaicPreview is not null && state.MosaicPreviewStrength == strength)
            || state.Options.AnnotationRenderer is not { } render
            || FrameCrop(state) is not { } crop)
        {
            return;
        }

        try
        {
            var whole = Ta.Core.Agent.AnnotationOperation.CreateMosaic(new Ta.Core.Agent.AnnotationMosaicOperation(
                "preview", Ta.Core.Agent.AnnotationMosaicMode.Rect,
                new Ta.Core.Agent.AnnotationRect(0, 0, crop.Width, crop.Height), Points: null, LineWidth: 0,
                AnnotationSession.MosaicBlocks[strength] * state.FrameScale));

            using var pixelated = render(crop, new[] { whole });
            var bitmap = ToolbarPainter.ToBitmap(pixelated);
            var brush = new TextureBrush(bitmap, System.Drawing.Drawing2D.WrapMode.Clamp);
            if (Math.Abs(state.FrameScale - 1) > 1e-9)
            {
                brush.ScaleTransform((float)(1 / state.FrameScale), (float)(1 / state.FrameScale));
            }

            state.MosaicPreview?.Dispose();
            state.MosaicPreviewImage?.Dispose();
            state.MosaicPreviewImage = bitmap;
            state.MosaicPreview = brush;
            state.MosaicPreviewStrength = strength;
        }
        catch (Exception error)
        {
            OverlayTrace.Write($"马赛克预览生成失败：{error.GetType().Name}: {error.Message}");
        }
    }

    private void Complete(OverlayOutcome outcome)
    {
        Diagnostics = Diagnostics with { ForegroundAfter = Native.GetForegroundWindow() };

        if (_hwnd != IntPtr.Zero)
        {
            if (States.TryRemove(_hwnd, out var state))
            {
                state.IsFinished = true;
                TextStyle = state.Annotations.Style;
                state.TextInput?.Dispose();
                state.TextInput = null;
                state.TextImage?.Image.Dispose();
                state.TextImage = null;
                state.Backdrop?.Dispose();
                state.Backdrop = null;
                state.MosaicPreview?.Dispose();
                state.MosaicPreviewImage?.Dispose();

                // 文字框抢过前台：截图结束后把前台还给截图前的应用，守住“覆盖层不抢焦点”的承诺。
                if (state.TookForeground && Diagnostics.ForegroundBefore != IntPtr.Zero)
                {
                    Native.SetForegroundWindow(Diagnostics.ForegroundBefore);
                }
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
            case 0x0021: // WM_MOUSEACTIVATE：点覆盖层不抢键盘，正在写的字能接着写。
                return (IntPtr)3; // MA_NOACTIVATE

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

                if (state.Annotations.IsDrafting)
                {
                    var origin = state.SelectionOrEmpty;
                    state.Annotations.Extend(point.x - origin.Left, point.y - origin.Top);
                    Invalidate(state);
                    return IntPtr.Zero;
                }

                if (state.TextSelectAnchor is { } anchor && state.IsTextEditing)
                {
                    state.TextInput!.Select(anchor, TextIndexAt(state, point));
                    return IntPtr.Zero;
                }

                if (state.Annotations.IsScaling)
                {
                    var origin = state.SelectionOrEmpty;
                    state.Annotations.ScaleTo(point.x - FramePad - origin.Left, point.y - FramePad - origin.Top);
                    Invalidate(state);
                    return IntPtr.Zero;
                }

                if (state.Annotations.IsMoving)
                {
                    state.Annotations.Move(point.x - state.MoveStart.x, point.y - state.MoveStart.y);
                    Invalidate(state);
                    return IntPtr.Zero;
                }

                var hover = state.Toolbar?.HitTest(point.x, point.y) ?? -1;
                var options = state.OptionsBar;
                var hoverSize = options?.HitSize(point.x, point.y) ?? -1;
                var hoverColor = options?.HitColor(point.x, point.y) ?? -1;
                var hoverPart = options?.HitPart(point.x, point.y);
                var hoverMenu = state.Menu?.HitTest(point.x, point.y) ?? -1;
                var changed = hover != state.ToolbarHover
                              || hoverPart != state.OptionsHoverPart
                              || hoverMenu != (state.Menu?.Hover ?? -1)
                              || hoverSize != state.OptionsHoverSize
                              || hoverColor != state.OptionsHoverColor
                              || model.Phase != SelectionPhase.Selected;
                state.ToolbarHover = hover;
                state.OptionsHoverSize = hoverSize;
                state.OptionsHoverColor = hoverColor;
                state.OptionsHoverPart = hoverPart;
                if (state.Menu is { } openMenu)
                {
                    openMenu.Hover = hoverMenu;
                }

                model.MouseMove(point.x, point.y);

                // 已选中且只是在挪鼠标时画面不变，省掉整屏重绘。
                if (changed)
                {
                    Invalidate(state);
                }

                return IntPtr.Zero;
            }

            case Native.WM_LBUTTONDOWN:
            {
                var point = LParamToPoint(lParam);

                // 开着小菜单：点里面是选，点外面只是关掉它。
                if (state.Menu is { } menu)
                {
                    if (menu.Contains(point.x, point.y))
                    {
                        if (menu.HitTest(point.x, point.y) is >= 0 and var choice)
                        {
                            menu.Apply(choice, state.Annotations);
                            state.Menu = null;
                            ShowNewStyle(state);
                        }

                        return IntPtr.Zero;
                    }

                    state.Menu = null;
                    Invalidate(state);
                    if (state.OptionsBar is not { } under || !under.Contains(point.x, point.y)
                        || under.HitPart(point.x, point.y) == menu.Part)
                    {
                        return IntPtr.Zero;
                    }
                }

                // 正在写字：点颜色和大小只改样子；点字里面挪光标；点别处先收尾，所以写完直接点“完成”也不丢字。
                if (state.IsTextEditing && state.OptionsBar?.Contains(point.x, point.y) != true)
                {
                    var onToolbar = state.Toolbar?.HitTest(point.x, point.y) is >= 0;
                    var inside = state.SelectionOrEmpty;
                    var area = TextView.Of(state)!.Value.Bounds;
                    area.Offset(inside.Left, inside.Top);
                    if (!onToolbar && area.Contains(point.x, point.y))
                    {
                        var at = TextIndexAt(state, point);
                        state.TextInput!.Select(at, at);
                        state.TextSelectAnchor = at;
                        Native.SetCapture(hwnd);
                        state.IsCapturingMouse = true;
                        return IntPtr.Zero;
                    }

                    var wasEmpty = string.IsNullOrWhiteSpace(state.TextInput!.Text);
                    FinishText(state);

                    // 点空白处只是收尾，不再冒出一个新的；边框和圆点照常能拖，别的标注照常能点。
                    if (!wasEmpty && !onToolbar && inside.Contains(point.x, point.y)
                        && !OnScaleHandle(state, point.x, point.y)
                        && state.Annotations.HitTest(point.x - inside.Left, point.y - inside.Top) is null)
                    {
                        return IntPtr.Zero;
                    }
                }

                if (state.Toolbar?.HitTest(point.x, point.y) is >= 0 and var hit)
                {
                    var item = state.Options.ToolbarItems![hit];
                    OverlayTrace.Write($"工具栏动作索引={item.Action} 图标={item.Icon}");
                    if (item.Tool is { } tool)
                    {
                        if (state.AnnotationsEnabled)
                        {
                            state.Annotations.ToggleTool(tool);
                            Invalidate(state);
                        }
                    }
                    else if (item.Action == ToolbarItem.UndoAction)
                    {
                        Undo(state);
                    }
                    else if (item.Action == ToolbarItem.CancelAction)
                    {
                        Complete(OverlayOutcome.Cancelled());
                    }
                    else if (item.WholeScreen)
                    {
                        CompleteWholeScreen(state, item.Action);
                    }
                    else
                    {
                        CompleteSelected(state, OverlayTrigger.Drag, item.Action);
                    }

                    return IntPtr.Zero;
                }

                if (state.OptionsBar is { } optionsBar && optionsBar.Contains(point.x, point.y))
                {
                    if (optionsBar.HitPart(point.x, point.y) is { } part)
                    {
                        ClickPart(state, optionsBar, part);
                    }
                    else if (optionsBar.HitSize(point.x, point.y) is >= 0 and var size)
                    {
                        state.Annotations.SelectSize(size);
                    }
                    else if (optionsBar.HitColor(point.x, point.y) is >= 0 and var swatch)
                    {
                        // 表情工具的“色块”位置是 emoji 选择。
                        if (state.Annotations.ActiveTool == AnnotationTool.Emoji)
                        {
                            state.Annotations.SelectEmoji(swatch);
                        }
                        else if (state.Annotations.ActiveTool == AnnotationTool.Mosaic)
                        {
                            state.Annotations.SelectMosaicStrength(swatch);
                        }
                        else
                        {
                            state.Annotations.SelectColor(swatch);
                        }
                    }

                    ShowNewStyle(state);
                    return IntPtr.Zero;
                }

                if (OnScaleHandle(state, point.x, point.y) && state.Annotations.BeginScale())
                {
                    RefreshAnnotationLayer(state, exceptIndex: state.Annotations.SelectedIndex);
                    Native.SetCapture(hwnd);
                    state.IsCapturingMouse = true;
                    return IntPtr.Zero;
                }

                if (state.AnnotationsEnabled
                    && model.Phase == SelectionPhase.Selected
                    && state.SelectionOrEmpty.Contains(point.x, point.y))
                {
                    var annotations = state.Annotations;
                    var origin = state.SelectionOrEmpty;
                    var localX = point.x - origin.Left;
                    var localY = point.y - origin.Top;
                    var hitIndex = annotations.HitTest(localX, localY);

                    // 1. 按在已选中的标注上：拖动它（无论当前是什么工具）。
                    // 2. 选着文字工具：点在字上是拖它（没拖就松手 = 改它），点空白处开始写。
                    // 3. 选着其他工具：开始画新的一笔（选区随即锁定，对标微信）。
                    // 4. 没选工具：点中标注就选中并拖动，点空白处取消选中。
                    if (annotations.SelectedIndex is { } selected && hitIndex == selected)
                    {
                        BeginMoveSelected(state, point);
                        return IntPtr.Zero;
                    }

                    if (annotations.ActiveTool == AnnotationTool.Text)
                    {
                        if (hitIndex is { } textIndex && annotations.Operations[textIndex].Text is not null)
                        {
                            annotations.Select(textIndex);
                            BeginMoveSelected(state, point);
                            return IntPtr.Zero;
                        }

                        StartText(state, point);
                        Invalidate(state);
                        return IntPtr.Zero;
                    }

                    // 表情：单击处放一个，自动选中，可接着拖动或按 Delete（snapkit M3c）。
                    if (annotations.ActiveTool == AnnotationTool.Emoji)
                    {
                        if (annotations.AddSticker(localX, localY))
                        {
                            model.IsLocked = true;
                            RefreshAnnotationLayer(state);
                        }

                        Invalidate(state);
                        return IntPtr.Zero;
                    }

                    if (annotations.ActiveTool is { } active)
                    {
                        if (active == AnnotationTool.Mosaic)
                        {
                            EnsureMosaicPreview(state);
                        }

                        annotations.Select(null);
                        annotations.Begin(localX, localY);
                        model.IsLocked = true;
                        Native.SetCapture(hwnd);
                        state.IsCapturingMouse = true;
                        Invalidate(state);
                        return IntPtr.Zero;
                    }

                    if (hitIndex is { } index)
                    {
                        annotations.Select(index);
                        BeginMoveSelected(state, point);
                        return IntPtr.Zero;
                    }

                    if (annotations.SelectedIndex is not null)
                    {
                        annotations.Select(null);
                        Invalidate(state);
                    }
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

                if (state.TextSelectAnchor is not null)
                {
                    state.TextSelectAnchor = null;
                    return IntPtr.Zero;
                }

                if (state.Annotations.IsScaling)
                {
                    state.Annotations.EndScale();
                    RefreshAnnotationLayer(state);
                    Invalidate(state);
                    return IntPtr.Zero;
                }

                if (state.Annotations.IsDrafting)
                {
                    var origin = state.SelectionOrEmpty;
                    if (state.Annotations.End(point.x - origin.Left, point.y - origin.Top))
                    {
                        RefreshAnnotationLayer(state);
                    }

                    Invalidate(state);
                    return IntPtr.Zero;
                }

                if (state.Annotations.IsMoving)
                {
                    var dx = point.x - state.MoveStart.x;
                    var dy = point.y - state.MoveStart.y;

                    // 拿着文字工具点一下字（手抖两三个像素不算拖）= 改它。
                    var clicked = state.Annotations.ActiveTool == AnnotationTool.Text && Math.Abs(dx) <= 3 && Math.Abs(dy) <= 3;
                    state.Annotations.EndMove(clicked ? 0 : dx, clicked ? 0 : dy);
                    RefreshAnnotationLayer(state);
                    if (clicked && state.Annotations.SelectedIndex is { } editIndex)
                    {
                        EditText(state, editIndex, point);
                    }

                    Invalidate(state);
                    return IntPtr.Zero;
                }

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
                // 选着标注工具时双击属于画图（例如快速点两下画笔），不完成。
                // 双击在某个标注上时也不完成（那是在点选/拖动标注）。
                var point = LParamToPoint(lParam);

                // 在小工具栏上连点（比如一直点“大一点”），每一下都算。
                if (state.Menu is not null || state.OptionsBar?.Contains(point.x, point.y) == true)
                {
                    return WndProc(hwnd, Native.WM_LBUTTONDOWN, wParam, lParam);
                }

                var selectionRect = state.SelectionOrEmpty;

                // 双击写好的字 = 改它。
                if (!state.IsTextEditing && state.Annotations.ActiveTool is null
                    && state.Annotations.HitTest(point.x - selectionRect.Left, point.y - selectionRect.Top) is { } textHit
                    && EditText(state, textHit, point))
                {
                    return IntPtr.Zero;
                }

                if (state.Annotations.ActiveTool is null
                    && model.Phase == SelectionPhase.Selected
                    && selectionRect.Contains(point.x, point.y)
                    && state.Annotations.HitTest(point.x - selectionRect.Left, point.y - selectionRect.Top) is null)
                {
                    CompleteSelected(state, OverlayTrigger.EnterKey);
                }

                return IntPtr.Zero;
            }

            case Native.WM_RBUTTONDOWN:
            {
                // 对标微信：有选区时右键清除选区重新选；没有选区时退出。
                // 已经开始标注（选区锁定）时右键只放弃正在画的那一笔，不丢已画的标注。
                var point = LParamToPoint(lParam);
                if (state.IsCapturingMouse)
                {
                    state.IsCapturingMouse = false;
                    Native.ReleaseCapture();
                }

                if (state.IsTextEditing)
                {
                    FinishText(state);
                    return IntPtr.Zero;
                }

                if (state.Annotations.IsDrafting)
                {
                    state.Annotations.CancelDraft();
                    Invalidate(state);
                    return IntPtr.Zero;
                }

                if (state.Annotations.IsScaling)
                {
                    state.Annotations.EndScale();
                    RefreshAnnotationLayer(state);
                    Invalidate(state);
                    return IntPtr.Zero;
                }

                // 拖动标注中右键：放回原位（零位移结束拖动，不留撤销步骤）。
                if (state.Annotations.IsMoving)
                {
                    state.Annotations.EndMove(0, 0);
                    RefreshAnnotationLayer(state);
                    Invalidate(state);
                    return IntPtr.Zero;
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

            case 0x020A: // WM_MOUSEWHEEL：滚动小菜单
                if (state.Menu is { } scrolled)
                {
                    scrolled.Scroll((short)(wParam.ToInt64() >> 16) > 0 ? -2 : 2);
                    scrolled.Hover = scrolled.HitTest(state.Cursor.x, state.Cursor.y);
                    Invalidate(state);
                }

                return IntPtr.Zero;

            case 0x0113: // WM_TIMER：光标闪
                Invalidate(state);
                return IntPtr.Zero;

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
                CompleteSelected(state, OverlayTrigger.EnterKey);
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

    /// <summary>
    /// 开始拖动选中的标注：标注层先重画成“不含它”，拖动中由实时预览单独画它，
    /// 避免每移动一下都整块重新渲染。
    /// </summary>
    private static void BeginMoveSelected(OverlayState state, Native.POINT point)
    {
        if (!state.Annotations.BeginMove())
        {
            return;
        }

        state.MoveStart = point;
        RefreshAnnotationLayer(state, exceptIndex: state.Annotations.SelectedIndex);
        Native.SetCapture(state.Hwnd);
        state.IsCapturingMouse = true;
        Invalidate(state);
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
        if (state.Toolbar?.HitTest(cursor.x, cursor.y) >= 0
            || state.OptionsBar?.Contains(cursor.x, cursor.y) == true
            || state.Menu?.Contains(cursor.x, cursor.y) == true)
        {
            return Native.IDC_ARROW;
        }

        // 标注相关光标（snapkit M3b）：可拖动的标注上是移动光标；文字工具是 I 形；其他工具是十字。
        var annotations = state.Annotations;
        var selection = state.SelectionOrEmpty;
        if (annotations.IsScaling || OnScaleHandle(state, cursor.x, cursor.y))
        {
            return Native.IDC_SIZENWSE;
        }

        if (annotations.IsMoving)
        {
            return Native.IDC_SIZEALL;
        }

        if (selection.Contains(cursor.x, cursor.y) && !annotations.IsDrafting)
        {
            var annotationHit = annotations.HitTest(cursor.x - selection.Left, cursor.y - selection.Top);
            if (annotationHit is { } index && (annotations.ActiveTool is null || index == annotations.SelectedIndex))
            {
                return Native.IDC_SIZEALL;
            }
        }

        if (annotations.ActiveTool is not null || annotations.IsDrafting)
        {
            if (!selection.Contains(cursor.x, cursor.y))
            {
                return Native.IDC_ARROW;
            }

            return annotations.ActiveTool == AnnotationTool.Text ? Native.IDC_IBEAM : Native.IDC_CROSS;
        }

        if (state.Model.IsLocked)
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
                    // 已提交的标注在标注层里（BeginFrame 已画上），这里只补正在画的那一笔，
                    // 或正在拖动的那个（拖动期间它不在标注层里）。
                    if (state.Annotations.Draft() is { } draft)
                    {
                        DrawDraft(graphics, state, selection, draft);
                    }
                    else if (state.IsTextEditing)
                    {
                        DrawEditing(graphics, state, selection);
                    }
                    else if (state.Annotations.IsMoving && state.Annotations.Selected is { Text: not null } movingText)
                    {
                        var saved = graphics.Save();
                        graphics.SetClip(new Rectangle(selection.Left, selection.Top, selection.Width, selection.Height));
                        DrawLiveText(graphics, state, selection, movingText, state.Annotations.SelectedIndex);
                        graphics.Restore(saved);
                    }
                    else if (state.Annotations.IsMoving && state.Annotations.Selected is { } moving)
                    {
                        DrawDraft(graphics, state, selection, moving);
                    }

                    if (state.Annotations.Selected is { } selectedAnnotation && !state.Annotations.IsDrafting)
                    {
                        DrawAnnotationSelection(graphics, selection, selectedAnnotation);
                        if (ScaleHandle(state) is { } handle)
                        {
                            using var dot = new SolidBrush(FrameColor);
                            graphics.FillEllipse(Brushes.White, handle.X - 6, handle.Y - 6, 12, 12);
                            graphics.FillEllipse(dot, handle.X - 4, handle.Y - 4, 8, 8);
                        }
                    }

                    // 锁定后（已开始标注）不再显示拉伸手柄。
                    var handles = model.Phase != SelectionPhase.Drawing && !model.IsLocked;
                    DrawSelection(graphics, selection, handles);
                    DrawSizeLabel(graphics, state, selection);
                }
                else if (model.HoverTarget is { } hover)
                {
                    DrawSelection(graphics, hover, handles: false);
                }

                if (state.Toolbar is { } toolbar)
                {
                    ToolbarPainter.Draw(graphics, toolbar, state.Options.ToolbarItems!, state.ToolbarHover,
                        state.ScreenWidth, state.Annotations.ActiveTool, state.Annotations.CanUndo);

                    if (state.OptionsBar is { } optionsBar)
                    {
                        ToolbarPainter.DrawOptions(graphics, optionsBar, state.Annotations,
                            state.OptionsHoverSize, state.OptionsHoverColor, state.OptionsHoverPart, state.Menu?.Part);
                        state.Menu?.Draw(graphics, state.Annotations);
                    }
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

    /// <summary>
    /// 正在画的那一笔的实时预览（GDI+，裁剪在选区内）。提交后由配方渲染器重画进标注层，
    /// 矩形、椭圆、画笔、马赛克与最终输出一致；箭头预览是直线加箭头帽，提交后变成渲染器的锥形箭头。
    /// </summary>
    private static void DrawDraft(Graphics g, OverlayState state, PixelRect selection, Ta.Core.Agent.AnnotationOperation draft)
    {
        var saved = g.Save();
        try
        {
            g.SetClip(new Rectangle(selection.Left, selection.Top, selection.Width, selection.Height));
            g.TranslateTransform(selection.Left, selection.Top);

            switch (draft.Type)
            {
                case Ta.Core.Agent.AnnotationOperationType.Rectangle:
                case Ta.Core.Agent.AnnotationOperationType.Ellipse:
                {
                    var shape = draft.RectShape!;
                    using var pen = new Pen(ToolbarPainter.ToColor(shape.Color), (float)shape.LineWidth);
                    var r = shape.Rect;
                    if (draft.Type == Ta.Core.Agent.AnnotationOperationType.Rectangle)
                    {
                        g.DrawRectangle(pen, (float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
                    }
                    else
                    {
                        g.DrawEllipse(pen, (float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
                    }

                    break;
                }

                case Ta.Core.Agent.AnnotationOperationType.Arrow:
                {
                    var arrow = draft.Arrow!;
                    using var pen = new Pen(ToolbarPainter.ToColor(arrow.Color), (float)arrow.LineWidth)
                    {
                        StartCap = System.Drawing.Drawing2D.LineCap.Round,
                        CustomEndCap = new System.Drawing.Drawing2D.AdjustableArrowCap(3, 3),
                    };
                    g.DrawLine(pen, (float)arrow.Start.X, (float)arrow.Start.Y, (float)arrow.End.X, (float)arrow.End.Y);
                    break;
                }

                case Ta.Core.Agent.AnnotationOperationType.Pen:
                {
                    var stroke = draft.Stroke!;
                    using var brush = new SolidBrush(ToolbarPainter.ToColor(stroke.Color));
                    DrawPolyline(g, brush, stroke.Points, stroke.LineWidth);
                    break;
                }

                case Ta.Core.Agent.AnnotationOperationType.Mosaic:
                {
                    var mosaic = draft.Mosaic!;
                    if (state.MosaicPreview is null)
                    {
                        EnsureMosaicPreview(state);
                    }

                    if (state.MosaicPreview is { } texture && mosaic.Points is { } points)
                    {
                        DrawPolyline(g, texture, points, mosaic.LineWidth);
                    }

                    break;
                }

                case Ta.Core.Agent.AnnotationOperationType.Sticker:
                {
                    var sticker = draft.Sticker!;
                    var size = (int)Math.Round(sticker.Size);
                    if (ToolbarPainter.EmojiImage(sticker.Emoji, size) is { } image)
                    {
                        g.DrawImage(image,
                            (float)(sticker.Center.X - size / 2.0), (float)(sticker.Center.Y - size / 2.0), size, size);
                    }

                    break;
                }
            }
        }
        finally
        {
            g.Restore(saved);
        }
    }

    /// <summary>选中标注的虚线外框（snapkit M3b）。</summary>
    private static void DrawAnnotationSelection(Graphics g, PixelRect selection, Ta.Core.Agent.AnnotationOperation op)
    {
        var b = AnnotationGeometry.Bounds(op);
        using var pen = new Pen(Color.FromArgb(230, 0, 122, 255), 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
        g.DrawRectangle(pen,
            (float)(selection.Left + b.X - 3), (float)(selection.Top + b.Y - 3),
            (float)(b.Width + 6), (float)(b.Height + 6));
    }

    private static void DrawPolyline(Graphics g, Brush brush, Ta.Core.Agent.AnnotationPoint[] points, double width)
    {
        if (points.Length == 1)
        {
            var p = points[0];
            var radius = (float)(width / 2);
            g.FillEllipse(brush, (float)p.X - radius, (float)p.Y - radius, radius * 2, radius * 2);
            return;
        }

        using var pen = new Pen(brush, (float)width)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round,
            LineJoin = System.Drawing.Drawing2D.LineJoin.Round,
        };
        g.DrawLines(pen, points.Select(p => new PointF((float)p.X, (float)p.Y)).ToArray());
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
        using var path = ToolbarPainter.RoundedRect(box, 3);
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
