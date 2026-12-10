using System.Runtime.InteropServices;

namespace Ta.Platform.Overlay;

/// <summary>
/// 覆盖层打字用的键盘入口（snapkit M3b，U4 重做）。
///
/// 覆盖层窗口永不激活，键盘钩子又拿不到输入法的组字，打不了中文。所以打字时开一个
/// **看不见、但有焦点**的系统输入框：输入法、光标移动、选择、粘贴、撤销都由它管；
/// 字由覆盖层直接画在图上（见 SelectionOverlay），屏幕上没有白框挡着图。
///
/// Enter 换行；Esc、Ctrl+Enter 写完。必须在覆盖层窗口线程上创建和使用。
/// </summary>
internal sealed class TextInputBox : IDisposable
{
    private const string HostClassName = "TaTextInputHost";

    private const uint WsExTransparent = 0x20;
    private const uint WmImeSetContext = 0x0281;
    private const uint WmImeComposition = 0x010F;
    private const uint WmImeEndComposition = 0x010E;
    private const uint EmGetSel = 0x00B0;
    private const uint EmSetSel = 0x00B1;
    private const uint WmUndo = 0x0304;
    private const uint WmCut = 0x0300;
    private const uint WmPaste = 0x0302;
    private const uint WmClear = 0x0303;
    private const int GcsCompStr = 0x0008;

    private static readonly object ClassLock = new();
    private static Native.WndProcDelegate? _hostProc;
    private static bool _classRegistered;

    private readonly IntPtr _host;
    private readonly IntPtr _edit;
    private readonly IntPtr _font;
    private readonly Native.WndProcDelegate _editProc;
    private readonly IntPtr _originalEditProc;
    private bool _closed;

    public TextInputBox(IntPtr owner, int screenX, int screenY, int fontPixels, string text)
    {
        EnsureClassRegistered();

        _font = Native.CreateFontW(-fontPixels, 0, 0, 0, 400, 0, 0, 0, 1 /* DEFAULT_CHARSET */,
            0, 0, 0, 0, TextLayout.FaceName);

        const int width = 800;
        const int height = 400;
        _host = Native.CreateWindowEx(
            Native.WS_EX_TOPMOST | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | WsExTransparent,
            HostClassName, "snapkit", Native.WS_POPUP, screenX, screenY, width, height,
            owner, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);
        Native.SetLayeredWindowAttributes(_host, 0, 0, Native.LWA_ALPHA);

        _edit = Native.CreateWindowEx(
            0, "EDIT", string.Empty,
            Native.WS_CHILD | Native.WS_VISIBLE | Native.ES_MULTILINE | Native.ES_AUTOHSCROLL
            | Native.ES_AUTOVSCROLL | Native.ES_WANTRETURN,
            0, 0, width, height, _host, IntPtr.Zero, Native.GetModuleHandle(null), IntPtr.Zero);

        Native.SendMessage(_edit, Native.WM_SETFONT, _font, (IntPtr)1);
        Native.SendMessage(_edit, Native.EM_SETMARGINS, (IntPtr)(Native.EC_LEFTMARGIN | Native.EC_RIGHTMARGIN), IntPtr.Zero);
        SetWindowTextW(_edit, text.Replace("\n", "\r\n"));
        Native.SendMessage(_edit, EmSetSel, (IntPtr)0x7FFFFFFF, (IntPtr)0x7FFFFFFF);

        _editProc = EditProc;
        _originalEditProc = Native.SetWindowLongPtr(_edit, Native.GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_editProc));

        Native.ShowWindow(_host, Native.SW_SHOW);
        Native.SetForegroundWindow(_host);
        Native.SetFocus(_edit);
    }

    /// <summary>文字、光标或输入法的组字变了。</summary>
    public event Action? Changed;

    /// <summary>用户按了 Esc 或 Ctrl+Enter：写完了。</summary>
    public event Action? Done;

    public bool IsOpen => !_closed;

    /// <summary>键盘还在这里（没切去别的窗口）。</summary>
    public bool IsForeground => !_closed && Native.GetForegroundWindow() == _host;

    /// <summary>输入法还没上屏的字。</summary>
    public string Composition { get; private set; } = string.Empty;

    /// <summary>已经打好的字，换行是 \n；Tab 画不出来，当空格。</summary>
    public string Text => Raw().Replace("\r\n", "\n").Replace('\t', ' ');

    /// <summary>选中的范围（光标也算：起止相同）。</summary>
    public (int Start, int End) Selection
    {
        get
        {
            int start = 0, end = 0;
            SendMessageSel(_edit, EmGetSel, ref start, ref end);
            var raw = Raw();

            // 输入框里换行是两个字符，这边算一个。
            int Plain(int index)
            {
                index = Math.Min(index, raw.Length);
                return index - raw.AsSpan(0, index).Count('\r');
            }

            return (Plain(start), Plain(end));
        }
    }

    /// <summary>选中 anchor 到 caret 之间的字。</summary>
    public void Select(int anchor, int caret)
    {
        var text = Text;

        int InBox(int index)
        {
            index = Math.Clamp(index, 0, text.Length);
            return index + text.AsSpan(0, index).Count('\n');
        }

        Native.SendMessage(_edit, EmSetSel, (IntPtr)InBox(anchor), (IntPtr)InBox(caret));
        Changed?.Invoke();
    }

    /// <summary>让输入法的候选框跟着画在图上的光标走。</summary>
    public void PlaceCaretAt(int screenX, int screenY)
    {
        if (!_closed && GetCaretPos(out var caret))
        {
            const uint noSizeNoZOrderNoActivate = 0x0001 | 0x0004 | 0x0010;
            SetWindowPos(_host, IntPtr.Zero, screenX - caret.x, screenY - caret.y, 0, 0, noSizeNoZOrderNoActivate);
        }
    }

    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        Native.SetWindowLongPtr(_edit, Native.GWLP_WNDPROC, _originalEditProc);
        Native.DestroyWindow(_host);
        Native.DeleteObject(_font);
    }

    private string Raw()
    {
        var length = _closed ? 0 : Native.GetWindowTextLengthW(_edit);
        if (length <= 0)
        {
            return string.Empty;
        }

        var buffer = new char[length + 1];
        return new string(buffer, 0, Native.GetWindowTextW(_edit, buffer, buffer.Length));
    }

    private IntPtr EditProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // 开在对话框（钉图的标注窗口）里时，Tab、回车、Esc 也归输入框。
        if (message == 0x0087 /* WM_GETDLGCODE */)
        {
            return (IntPtr)4; // DLGC_WANTALLKEYS
        }

        if (message == Native.WM_KEYDOWN)
        {
            var vk = (int)wParam.ToInt64();
            var control = Native.IsKeyDown(Native.VK_CONTROL);
            if (vk == KeyboardHook.VkEscape || (vk == KeyboardHook.VkReturn && control))
            {
                Done?.Invoke();
                return IntPtr.Zero;
            }

            if (vk == 'A' && control)
            {
                Select(0, Text.Length);
                return IntPtr.Zero;
            }
        }

        // 上面几个键的 WM_CHAR 也吞掉，避免提示音或插入字符。
        if (message == Native.WM_CHAR && wParam.ToInt64() is 0x1B or 0x0A or 0x01)
        {
            return IntPtr.Zero;
        }

        if (message == WmImeSetContext)
        {
            // 组字由覆盖层画在图上，不要系统那个组字小窗（候选框照常）。
            lParam = (IntPtr)(lParam.ToInt64() & ~0x8000_0000L);
        }

        var result = Native.CallWindowProcW(_originalEditProc, hwnd, message, wParam, lParam);

        if (message == WmImeComposition)
        {
            Composition = (lParam.ToInt64() & GcsCompStr) != 0 ? ReadComposition() : string.Empty;
        }
        else if (message == WmImeEndComposition)
        {
            Composition = string.Empty;
        }

        if (!_closed && message is Native.WM_KEYDOWN or Native.WM_CHAR or WmImeComposition or WmImeEndComposition
            or WmUndo or WmCut or WmPaste or WmClear)
        {
            Changed?.Invoke();
        }

        return result;
    }

    private string ReadComposition()
    {
        var context = ImmGetContext(_edit);
        if (context == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            var bytes = ImmGetCompositionStringW(context, GcsCompStr, null, 0);
            if (bytes <= 0)
            {
                return string.Empty;
            }

            var buffer = new char[bytes / 2];
            ImmGetCompositionStringW(context, GcsCompStr, buffer, (uint)bytes);
            return new string(buffer);
        }
        finally
        {
            ImmReleaseContext(_edit, context);
        }
    }

    private static void EnsureClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered)
            {
                return;
            }

            _hostProc = Native.DefWindowProc;
            var wc = new Native.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
                lpfnWndProc = _hostProc,
                hInstance = Native.GetModuleHandle(null),
                hCursor = Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW),
                lpszClassName = HostClassName,
            };

            if (Native.RegisterClassEx(in wc) == 0 && Marshal.GetLastWin32Error() != Native.ERROR_CLASS_ALREADY_EXISTS)
            {
                throw new InvalidOperationException($"RegisterClassEx({HostClassName}) 失败：{Marshal.GetLastWin32Error()}");
            }

            _classRegistered = true;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowTextW(IntPtr hwnd, string text);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessageSel(IntPtr hwnd, uint message, ref int start, ref int end);

    [DllImport("user32.dll")]
    private static extern bool GetCaretPos(out Native.POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hwnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hwnd, IntPtr context);

    [DllImport("imm32.dll")]
    private static extern int ImmGetCompositionStringW(IntPtr context, int index, [Out] char[]? buffer, uint bytes);
}
