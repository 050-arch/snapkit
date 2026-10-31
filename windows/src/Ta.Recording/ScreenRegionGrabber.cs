using System.Runtime.InteropServices;
using Ta.Core.Capture;

namespace Ta.Recording;

/// <summary>
/// 录屏的取帧：GDI <c>BitBlt</c> 把屏幕上一块物理像素区域拷进常驻的 DIB，可选画上鼠标指针。
///
/// 与截图的 GdiScreenGrabber 同一条路径（稳态 1080p 整屏约 16 ms），区别是 DC 与 DIB
/// 在整个录制期间复用，不每帧重建。设了 <c>WDA_EXCLUDEFROMCAPTURE</c> 的窗口
/// （录屏 HUD、选区边框）不会出现在画面里。
///
/// 必须在 Per-Monitor V2 感知的线程上创建和使用，坐标才是物理像素。
/// </summary>
internal sealed class ScreenRegionGrabber : IDisposable
{
    private readonly RectI _region;
    private readonly IntPtr _screen;
    private readonly IntPtr _memory;
    private readonly IntPtr _section;
    private readonly IntPtr _previous;
    private readonly IntPtr _bits;
    private bool _disposed;

    public ScreenRegionGrabber(RectI region)
    {
        _region = region;
        _screen = GetDC(IntPtr.Zero);
        if (_screen == IntPtr.Zero)
        {
            throw new InvalidOperationException("无法获取屏幕设备上下文。");
        }

        _memory = CreateCompatibleDC(_screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = region.Width,
            biHeight = -region.Height, // 自上而下
            biPlanes = 1,
            biBitCount = 32,
        };
        _section = CreateDIBSection(_memory, ref header, 0, out _bits, IntPtr.Zero, 0);
        if (_section == IntPtr.Zero || _bits == IntPtr.Zero)
        {
            DeleteDC(_memory);
            ReleaseDC(IntPtr.Zero, _screen);
            throw new InvalidOperationException("无法分配录屏缓冲区。");
        }

        _previous = SelectObject(_memory, _section);
    }

    public int Width => _region.Width;

    public int Height => _region.Height;

    public int FrameBytes => _region.Width * _region.Height * 4;

    /// <summary>
    /// 抓一帧。成功时返回指向 DIB 像素（BGRA、自上而下）的只读视图，在下一次 Grab 前有效。
    /// </summary>
    public unsafe ReadOnlySpan<byte> Grab(bool includeCursor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!BitBlt(_memory, 0, 0, _region.Width, _region.Height, _screen, _region.Left, _region.Top, SRCCOPY | CAPTUREBLT))
        {
            return ReadOnlySpan<byte>.Empty;
        }

        if (includeCursor)
        {
            DrawCursor();
        }

        return new ReadOnlySpan<byte>((void*)_bits, FrameBytes);
    }

    private void DrawCursor()
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref info) || (info.flags & CURSOR_SHOWING) == 0 || info.hCursor == IntPtr.Zero)
        {
            return;
        }

        var hotX = 0;
        var hotY = 0;
        if (GetIconInfo(info.hCursor, out var icon))
        {
            hotX = icon.xHotspot;
            hotY = icon.yHotspot;
            if (icon.hbmMask != IntPtr.Zero)
            {
                DeleteObject(icon.hbmMask);
            }

            if (icon.hbmColor != IntPtr.Zero)
            {
                DeleteObject(icon.hbmColor);
            }
        }

        var x = info.ptScreenPos.X - _region.Left - hotX;
        var y = info.ptScreenPos.Y - _region.Top - hotY;
        if (x > _region.Width || y > _region.Height || x < -64 || y < -64)
        {
            return;
        }

        DrawIconEx(_memory, x, y, info.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SelectObject(_memory, _previous);
        DeleteObject(_section);
        DeleteDC(_memory);
        ReleaseDC(IntPtr.Zero, _screen);
    }

    /// <summary>把当前线程切到 Per-Monitor V2，返回旧值（0 表示系统不支持）。</summary>
    internal static IntPtr EnterPerMonitorAware()
    {
        try
        {
            return SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch (EntryPointNotFoundException)
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>显示器在当前线程 DPI 感知下的矩形（Per-Monitor V2 线程上即物理像素）。</summary>
    internal static RectI? MonitorRect(IntPtr monitor)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info))
        {
            return null;
        }

        return new RectI(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
    }

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const int CURSOR_SHOWING = 0x00000001;
    private const int DI_NORMAL = 0x0003;
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO info);

    [DllImport("user32.dll")]
    private static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(
        IntPtr dc, int x, int y, IntPtr icon, int width, int height, int step, IntPtr brush, int flags);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BITMAPINFOHEADER header, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr dest, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, uint rop);
}
