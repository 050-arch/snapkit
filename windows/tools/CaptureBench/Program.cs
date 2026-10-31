using System.Diagnostics;
using System.Runtime.InteropServices;
using Ta.Capture;
using Ta.Core.Imaging;

/// <summary>
/// snapkit M0：整屏冻结耗时基准。
///
/// 对比两条路径在主屏上抓一帧并转成 <see cref="RgbaBitmap"/> 的耗时：
///   · WGC —— Ta 现用的 <see cref="GraphicsCaptureScreenCapture.CaptureDisplay"/>
///   · GDI —— BitBlt 到 DIB 段，再 BGRA→RGBA
///
/// 用法：<c>dotnet run -c Release --project windows\tools\CaptureBench [次数]</c>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var runs = args.Length > 0 && int.TryParse(args[0], out var n) ? n : 10;

        using var wgc = new GraphicsCaptureScreenCapture();
        var display = wgc.Displays.First(d => d.IsPrimary);
        var width = (int)Math.Round(display.Frame.Width * display.PixelScale);
        var height = (int)Math.Round(display.Frame.Height * display.PixelScale);
        Console.WriteLine($"主屏 {width}×{height}（缩放 {display.PixelScale:P0}），每条路径 {runs} 次");

        Report("WGC", runs, () => wgc.CaptureDisplay(display.Id, display.PixelScale));
        Report("GDI", runs, () => GdiCapture(
            (int)Math.Round(display.Frame.X * display.PixelScale),
            (int)Math.Round(display.Frame.Y * display.PixelScale),
            width, height));
        return 0;
    }

    private static void Report(string name, int runs, Func<RgbaBitmap> capture)
    {
        var samples = new List<double>();
        for (var i = 0; i < runs + 1; i++)
        {
            var start = Stopwatch.GetTimestamp();
            using var bitmap = capture();
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

            // 第一次含 JIT 与初始化，单独列出、不计入统计。
            if (i == 0)
            {
                Console.WriteLine($"{name} 首次 {ms,7:F1} ms  ({bitmap.Width}×{bitmap.Height})");
                continue;
            }

            samples.Add(ms);
        }

        samples.Sort();
        Console.WriteLine(
            $"{name} 中位 {samples[samples.Count / 2],7:F1} ms  最小 {samples[0],6:F1}  最大 {samples[^1],6:F1}");
    }

    private static unsafe RgbaBitmap GdiCapture(int x, int y, int width, int height)
    {
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var info = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height, // 负值 = 自上而下
            biPlanes = 1,
            biBitCount = 32,
        };
        var section = CreateDIBSection(memory, ref info, 0, out var bits, IntPtr.Zero, 0);
        var previous = SelectObject(memory, section);

        try
        {
            // CAPTUREBLT 让分层窗口也被截进来。
            BitBlt(memory, 0, 0, width, height, screen, x, y, SRCCOPY | CAPTUREBLT);

            var bitmap = new RgbaBitmap(width, height);
            var source = (byte*)bits;
            fixed (byte* destination = bitmap.Pixels)
            {
                var count = (long)width * height;
                for (long i = 0; i < count; i++)
                {
                    var p = i * 4;
                    destination[p] = source[p + 2];
                    destination[p + 1] = source[p + 1];
                    destination[p + 2] = source[p];
                    destination[p + 3] = 255;
                }
            }

            return bitmap;
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(section);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;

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

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr dc, ref BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr dest, int x, int y, int width, int height, IntPtr src, int srcX, int srcY, uint rop);
}
