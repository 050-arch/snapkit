using System.Runtime.InteropServices;
using Ta.Core.Imaging;

namespace Ta.Capture.Win32;

/// <summary>
/// 整屏冻结的快速路径（snapkit M1）：GDI <c>BitBlt</c> 单帧拷贝。
///
/// 与 WGC 的对比（M0 基线，1920×1080）：WGC 首次 1389 ms / 稳态 46 ms，
/// GDI 首次 24 ms / 稳态 16.5 ms。GDI 没有帧池起停、D3D 设备创建这类冷启动代价。
///
/// # 正确性边界
///
/// - **DPI**：本进程不一定是 Per-Monitor 感知（没有清单）。GDI 在非感知线程上看到的是
///   虚拟化坐标，缩放屏会截出缩小的图。所以抓取前把**本线程**临时切到 Per-Monitor V2，
///   再按显示器的物理像素矩形拷贝；结束后恢复。
/// - **尺寸校验**：物理尺寸与调用方期望不一致时返回 null，调用方退回 WGC ——
///   宁可慢，不出错图。
/// - **自身窗口**：设了 <c>WDA_EXCLUDEFROMCAPTURE</c> 的窗口同样不会进 BitBlt 结果，
///   与 WGC 行为一致。
/// </summary>
public static class GdiScreenGrabber
{
    /// <summary>
    /// 抓取整块显示器。失败或尺寸不符时返回 null，不抛异常。
    /// </summary>
    public static RgbaBitmap? TryGrabMonitor(IntPtr monitor, int expectedWidth, int expectedHeight)
    {
        var previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        try
        {
            var info = NativeMethods.MONITORINFOEXW.Create();
            if (!NativeMethods.GetMonitorInfoW(monitor, ref info))
            {
                return null;
            }

            var r = info.rcMonitor;
            var width = r.right - r.left;
            var height = r.bottom - r.top;
            if (width != expectedWidth || height != expectedHeight)
            {
                return null;
            }

            return Blit(r.left, r.top, width, height);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                SetThreadDpiAwarenessContext(previous);
            }
        }
    }

    private static RgbaBitmap? Blit(int x, int y, int width, int height)
    {
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
        {
            return null;
        }

        var memory = CreateCompatibleDC(screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // 负值 = 自上而下，行序与 RgbaBitmap 一致
            biPlanes = 1,
            biBitCount = 32,
        };
        var section = CreateDIBSection(memory, ref header, 0, out var bits, IntPtr.Zero, 0);
        var previous = SelectObject(memory, section);

        try
        {
            if (section == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            // CAPTUREBLT：把分层窗口（钉图、提示气泡等）也截进来。
            if (!BitBlt(memory, 0, 0, width, height, screen, x, y, SRCCOPY | CAPTUREBLT))
            {
                return null;
            }

            var bitmap = new RgbaBitmap(width, height);
            Marshal.Copy(bits, bitmap.Pixels, 0, bitmap.Pixels.Length);
            BgraToRgbaOpaque(bitmap.Pixels);
            return bitmap;
        }
        finally
        {
            SelectObject(memory, previous);
            if (section != IntPtr.Zero)
            {
                DeleteObject(section);
            }

            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    /// <summary>
    /// 原地 BGRA → RGBA，并把 alpha 置 255（GDI 截屏的 alpha 字节无意义，可能是 0）。
    /// </summary>
    internal static void BgraToRgbaOpaque(Span<byte> pixels)
    {
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            pixels[i + 3] = 255;
        }
    }

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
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

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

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
