using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Ta.Shell.Models;

namespace Ta.Shell.UI;

/// <summary>
/// 托盘图标：左键打开主界面，右键弹菜单。
/// 上游在这里有一个仿 macOS 的自绘面板，snapkit 用主界面（<see cref="Home.HomeWindow"/>）代替了它。
/// </summary>
public sealed class TrayIconHost : IDisposable
{
    private const int TrayId = 1;
    private const string TrayWindowClass = "TaTrayMessageWindow";

    private IntPtr _hwnd;
    private IntPtr _icon;
    private WndProcDelegate? _wndProc;
    private ushort _classAtom;
    private bool _disposed;

    /// <summary>打开主界面。参数是哪一页：home / settings。</summary>
    public event Action<string>? HomeRequested;

    public event Action<CaptureMode>? CaptureRequested;

    /// <summary>钉图管理动作，id 见 <see cref="Orchestration.AppModel.HandlePinAction"/>。</summary>
    public event Action<string>? PinActionRequested;

    public event Action? QuitRequested;

    /// <summary>
    /// 安装托盘图标。<b>必须在将运行消息循环的 STA 线程上调用</b>
    /// （Shell_NotifyIcon 的回调消息投到 <see cref="_hwnd"/> 所属线程）。
    /// </summary>
    public void Install(string tooltip)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        EnsureClassRegistered();

        _hwnd = CreateWindowExW(0, TrayWindowClass, "Ta Tray", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"创建托盘消息窗口失败，Win32 错误 {Marshal.GetLastWin32Error()}。");
        }

        _icon = LoadAppIcon();

        var data = new TrayInterop.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<TrayInterop.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayId,
            uFlags = TrayInterop.NIF_MESSAGE | TrayInterop.NIF_ICON | TrayInterop.NIF_TIP,
            uCallbackMessage = TrayInterop.WM_TRAYICON,
            hIcon = _icon,
            szTip = Pad(tooltip, 128),
        };

        if (!TrayInterop.Shell_NotifyIconW(TrayInterop.NIM_ADD, ref data))
        {
            throw new InvalidOperationException(
                $"Shell_NotifyIcon(NIM_ADD) 失败，Win32 错误 {Marshal.GetLastWin32Error()}。");
        }
    }

    /// <summary>更新鼠标停在图标上时的提示。</summary>
    public void SetStatusText(string statusText)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = new TrayInterop.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<TrayInterop.NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayId,
            uFlags = TrayInterop.NIF_TIP,
            szTip = Pad($"{TaPalette.BrandName} · {statusText}", 128),
        };

        TrayInterop.Shell_NotifyIconW(TrayInterop.NIM_MODIFY, ref data);
    }

    private void ShowMenu()
    {
        (string Label, Action Run)?[] items =
        {
            ("截图", () => CaptureRequested?.Invoke(CaptureMode.Interactive)),
            ("取字", () => CaptureRequested?.Invoke(CaptureMode.Intelligent)),
            ("翻译", () => CaptureRequested?.Invoke(CaptureMode.Translation)),
            ("长截图", () => CaptureRequested?.Invoke(CaptureMode.Long)),
            null,
            ("钉住剪贴板里的图", () => PinActionRequested?.Invoke("pin-clipboard")),
            ("隐藏全部钉图", () => PinActionRequested?.Invoke("hide-all")),
            ("显示全部钉图", () => PinActionRequested?.Invoke("show-all")),
            ("恢复刚关掉的钉图", () => PinActionRequested?.Invoke("restore-last")),
            ("让钉图能点", () => PinActionRequested?.Invoke("restore-interaction")),
            null,
            ("打开 snapkit", () => HomeRequested?.Invoke("home")),
            ("设置", () => HomeRequested?.Invoke("settings")),
            ("退出", () => QuitRequested?.Invoke()),
        };

        var menu = TrayInterop.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            for (var i = 0; i < items.Length; i++)
            {
                TrayInterop.AppendMenuW(
                    menu,
                    items[i] is null ? TrayInterop.MF_SEPARATOR : TrayInterop.MF_STRING,
                    (IntPtr)(i + 1),
                    items[i]?.Label ?? string.Empty);
            }

            // Win32 的硬性要求：不把自己设成前台，点别处菜单关不掉。
            TrayInterop.SetForegroundWindow(_hwnd);
            var cursor = System.Windows.Forms.Cursor.Position;
            var chosen = TrayInterop.TrackPopupMenuEx(
                menu,
                TrayInterop.TPM_RETURNCMD | TrayInterop.TPM_RIGHTBUTTON
                    | TrayInterop.TPM_LEFTALIGN | TrayInterop.TPM_BOTTOMALIGN,
                cursor.X, cursor.Y, _hwnd, IntPtr.Zero);

            if (chosen > 0)
            {
                items[chosen - 1]?.Run();
            }
        }
        finally
        {
            TrayInterop.DestroyMenu(menu);
        }
    }

    private static StringFormat CenterFormat() => new()
    {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap,
    };

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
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

    private static IntPtr LoadAppIcon()
    {
        // 优先取 exe 内嵌的品牌图标（assets/app.ico 经 ApplicationIcon 编译进 exe）。
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is not null)
            {
                var brand = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                if (brand is not null)
                {
                    return brand.Handle;
                }
            }
        }
        catch
        {
            // 提取失败退回系统默认。
        }

        var systemIcon = TrayInterop.LoadIconW(IntPtr.Zero, (IntPtr)TrayInterop.IDI_APPLICATION);
        if (systemIcon != IntPtr.Zero)
        {
            return systemIcon;
        }

        // 兜底：从内嵌资源画一个 16×16 的朱砂方块。
        return CreateFallbackIcon();
    }

    /// <summary>
    /// 内嵌回退图标：朱砂圆角方块 + 白「拓」。
    ///
    /// 参考文档 §12.3 的回退图标标记，这样即使 exe 旁没有 .ico 文件，
    /// 托盘图标依然是品牌外观而不是 Windows 默认的问号。
    /// </summary>
    private static IntPtr CreateFallbackIcon()
    {
        const int size = 32;
        using var bitmap = new Bitmap(size, size);
        using var g = Graphics.FromImage(bitmap);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        // snapkit M6：优先画内嵌的品牌图标。
        if (!TaPalette.DrawBrandIcon(g, new RectangleF(0, 0, size, size)))
        {
            using (var fill = new SolidBrush(TaPalette.Cinnabar))
            {
                g.FillPath(fill, RoundedRect(new RectangleF(0, 0, size, size), size * 0.22f));
            }

            using var font = TaPalette.BrandSerifFont(size * 0.55f);
            using var brush = new SolidBrush(TaPalette.Paper);
            g.DrawString("s", font, brush, new RectangleF(0, 0, size, size), CenterFormat());
        }

        var hIcon = bitmap.GetHicon();
        return hIcon;
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == TrayInterop.WM_TRAYICON)
        {
            switch ((uint)(lParam.ToInt64() & 0xFFFF))
            {
                case TrayInterop.WM_LBUTTONUP:
                    HomeRequested?.Invoke("home");
                    break;

                case TrayInterop.WM_RBUTTONUP:
                    ShowMenu();
                    break;
            }

            return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private void EnsureClassRegistered()
    {
        _wndProc = WndProc;
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = _wndProc,
            cbClsExtra = 0,
            cbWndExtra = 0,
            hInstance = GetModuleHandle(null),
            hIcon = IntPtr.Zero,
            hCursor = IntPtr.Zero,
            hbrBackground = IntPtr.Zero,
            lpszMenuName = null,
            lpszClassName = TrayWindowClass,
            hIconSm = IntPtr.Zero,
        };

        _classAtom = RegisterClassExW(ref wc);
    }

    private static char[] Pad(string value, int length)
    {
        var buffer = new char[length];
        var count = Math.Min(value.Length, length - 1);
        value.AsSpan(0, count).CopyTo(buffer);
        return buffer;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_hwnd != IntPtr.Zero)
        {
            var data = new TrayInterop.NOTIFYICONDATAW
            {
                cbSize = Marshal.SizeOf<TrayInterop.NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayId,
            };

            TrayInterop.Shell_NotifyIconW(TrayInterop.NIM_DELETE, ref data);
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_icon != IntPtr.Zero)
        {
            TrayInterop.DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    private const uint WM_DESTROY = 0x0002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate? lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;

        [MarshalAs(UnmanagedType.LPTStr)]
        public string? lpszMenuName;

        [MarshalAs(UnmanagedType.LPTStr)]
        public string lpszClassName;

        public IntPtr hIconSm;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
}
