using System.Runtime.InteropServices;

namespace Ta.Platform.Overlay;

/// <summary>
/// 覆盖层的文字输入框（snapkit M3b）。
///
/// 覆盖层窗口永不激活（WS_EX_NOACTIVATE），键盘只能经低级钩子观察 —— 那拿不到输入法的组字，
/// 打不了中文。所以文字工具单独弹一个**会获得焦点**的小窗口：顶层宿主窗口 + 子 EDIT 控件，
/// 输入法、光标、选择、粘贴全部由系统 EDIT 提供。
///
/// - Enter 换行；Ctrl+Enter 或点覆盖层其他位置提交；Esc 放弃这段文字（不退出截图）。
/// - 字体与 Ta 配方渲染器一致（微软雅黑，像素字号），提交后由渲染器画进图片。
/// - 前台权限：Windows 只允许“收到最后一次输入事件”的进程抢前台。打开输入框总是由点击
///   覆盖层触发，此时本进程刚收到输入，SetForegroundWindow 可以成功。
///
/// 必须在覆盖层窗口线程上创建和使用（共用该线程的消息循环）。
/// </summary>
internal sealed class TextInputBox : IDisposable
{
    private const string HostClassName = "TaTextInputHost";
    private const int MinWidth = 80;
    private const int Padding = 3;

    private static readonly object ClassLock = new();
    private static Native.WndProcDelegate? _hostProc;
    private static bool _classRegistered;

    [ThreadStatic]
    private static TextInputBox? _current;

    private readonly IntPtr _host;
    private readonly IntPtr _edit;
    private readonly IntPtr _font;
    private readonly IntPtr _background;
    private readonly uint _textColor;
    private readonly Native.WndProcDelegate _editProc;
    private readonly IntPtr _originalEditProc;
    private bool _closed;

    private TextInputBox(int screenX, int screenY, int fontPixels, uint textColor, IntPtr owner, int maxWidth)
    {
        EnsureClassRegistered();
        _textColor = textColor;
        _background = Native.CreateSolidBrush(0x00FFFFFF);
        MaxWidth = Math.Max(MinWidth, maxWidth);
        LineHeight = (int)Math.Ceiling(fontPixels * 1.25);

        _font = Native.CreateFontW(-fontPixels, 0, 0, 0, 400, 0, 0, 0, 1 /* DEFAULT_CHARSET */,
            0, 0, 5 /* CLEARTYPE_QUALITY */, 0, "Microsoft YaHei");

        _host = Native.CreateWindowEx(
            Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW,
            HostClassName, "Ta Text Input", Native.WS_POPUP | Native.WS_BORDER,
            screenX, screenY, MinWidth, LineHeight + Padding * 2,
            owner, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);

        _edit = Native.CreateWindowEx(
            0, "EDIT", string.Empty,
            Native.WS_CHILD | Native.WS_VISIBLE | Native.ES_MULTILINE | Native.ES_AUTOHSCROLL
            | Native.ES_AUTOVSCROLL | Native.ES_WANTRETURN,
            Padding, Padding, MinWidth - Padding * 2, LineHeight,
            _host, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);

        Native.SendMessage(_edit, Native.WM_SETFONT, _font, (IntPtr)1);
        Native.SendMessage(_edit, Native.EM_SETMARGINS, (IntPtr)(Native.EC_LEFTMARGIN | Native.EC_RIGHTMARGIN), IntPtr.Zero);

        // 经典子类化截获 Esc / Ctrl+Enter（SetWindowSubclass 需要 comctl32 v6 清单，这里不依赖它）。
        _editProc = EditProc;
        _originalEditProc = Native.SetWindowLongPtr(_edit, Native.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_editProc));

        Native.SetWindowDisplayAffinity(_host, Native.WDA_EXCLUDEFROMCAPTURE);
        Native.ShowWindow(_host, Native.SW_SHOW);
        Native.SetForegroundWindow(_host);
        Native.SetFocus(_edit);
    }

    /// <summary>提交时触发（文字可能为空白，由调用方决定是否丢弃）。</summary>
    public event Action<string>? Committed;

    /// <summary>放弃时触发（Esc）。</summary>
    public event Action? Cancelled;

    public bool IsOpen => !_closed;

    private int MaxWidth { get; }

    private int LineHeight { get; }

    /// <summary>
    /// 在屏幕坐标 (x, y) 打开输入框。<paramref name="maxWidth"/> 是可用宽度（到选区右边缘），
    /// 超过时 EDIT 自动水平滚动。
    /// </summary>
    public static TextInputBox Open(IntPtr owner, int screenX, int screenY, int fontPixels, uint textColorRef, int maxWidth)
    {
        var box = new TextInputBox(screenX, screenY, fontPixels, textColorRef, owner, maxWidth);
        _current = box;
        return box;
    }

    /// <summary>提交当前文字并关闭。</summary>
    public void Commit()
    {
        if (_closed)
        {
            return;
        }

        var text = ReadText();
        Close();
        Committed?.Invoke(text);
    }

    /// <summary>放弃并关闭。</summary>
    public void Cancel()
    {
        if (_closed)
        {
            return;
        }

        Close();
        Cancelled?.Invoke();
    }

    private string ReadText()
    {
        var length = Native.GetWindowTextLengthW(_edit);
        if (length <= 0)
        {
            return string.Empty;
        }

        var buffer = new char[length + 1];
        var read = Native.GetWindowTextW(_edit, buffer, buffer.Length);

        // EDIT 的换行是 \r\n，统一成配方渲染器认的 \n。
        return new string(buffer, 0, read).Replace("\r\n", "\n");
    }

    private void Close()
    {
        _closed = true;
        if (_current == this)
        {
            _current = null;
        }

        Native.SetWindowLongPtr(_edit, Native.GWLP_WNDPROC, _originalEditProc);
        Native.DestroyWindow(_host);
        Native.DeleteObject(_font);
        Native.DeleteObject(_background);
    }

    /// <summary>按当前内容把输入框撑到合适大小（宽度不超过 MaxWidth）。</summary>
    private void FitToText()
    {
        var text = ReadText();
        var lines = Math.Max(1, text.Split('\n').Length);

        var dc = Native.GetDC(_edit);
        var previous = Native.SelectObject(dc, _font);
        var widest = 0;
        foreach (var line in text.Split('\n'))
        {
            if (Native.GetTextExtentPoint32W(dc, line + "  ", line.Length + 2, out var size))
            {
                widest = Math.Max(widest, size.cx);
            }
        }

        Native.SelectObject(dc, previous);
        Native.ReleaseDC(_edit, dc);

        var innerWidth = Math.Clamp(widest, MinWidth - Padding * 2, MaxWidth - Padding * 2);
        var innerHeight = lines * LineHeight;

        Native.GetWindowRect(_host, out var r);
        Native.MoveWindow(_host, r.left, r.top, innerWidth + Padding * 2 + 2, innerHeight + Padding * 2 + 2, true);
        Native.MoveWindow(_edit, Padding, Padding, innerWidth, innerHeight, true);
    }

    private IntPtr EditProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == Native.WM_KEYDOWN)
        {
            var vk = (int)wParam.ToInt64();
            if (vk == KeyboardHook.VkEscape)
            {
                Cancel();
                return IntPtr.Zero;
            }

            if (vk == KeyboardHook.VkReturn && Native.IsKeyDown(Native.VK_CONTROL))
            {
                Commit();
                return IntPtr.Zero;
            }
        }

        // Esc / Ctrl+Enter 的 WM_CHAR 也吞掉，避免 EDIT 发出提示音或插入字符。
        if (message == Native.WM_CHAR && (wParam.ToInt64() == 0x1B || wParam.ToInt64() == 0x0A))
        {
            return IntPtr.Zero;
        }

        return Native.CallWindowProcW(_originalEditProc, hwnd, message, wParam, lParam);
    }

    private static IntPtr HostProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        var box = _current;
        if (box is not null && hwnd == box._host)
        {
            switch (message)
            {
                case Native.WM_CTLCOLOREDIT:
                    Native.SetTextColor(wParam, box._textColor);
                    Native.SetBkColor(wParam, 0x00FFFFFF);
                    return box._background;

                case Native.WM_COMMAND when ((wParam.ToInt64() >> 16) & 0xFFFF) == Native.EN_CHANGE:
                    box.FitToText();
                    return IntPtr.Zero;
            }
        }

        return Native.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered)
            {
                return;
            }

            _hostProc = HostProc;
            var wc = new Native.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
                lpfnWndProc = _hostProc,
                hInstance = Native.GetModuleHandle(null),
                hCursor = Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW),
                hbrBackground = Native.GetStockObject(0 /* WHITE_BRUSH */),
                lpszClassName = HostClassName,
            };

            if (Native.RegisterClassEx(in wc) == 0 && Marshal.GetLastWin32Error() != Native.ERROR_CLASS_ALREADY_EXISTS)
            {
                throw new InvalidOperationException($"RegisterClassEx({HostClassName}) 失败：{Marshal.GetLastWin32Error()}");
            }

            _classRegistered = true;
        }
    }

    public void Dispose()
    {
        if (!_closed)
        {
            Close();
        }
    }
}
