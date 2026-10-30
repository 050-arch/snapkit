using System.Runtime.InteropServices;
using Ta.Core.Imaging;

namespace Ta.Platform.Overlay;

/// <summary>
/// 覆盖层的冻结帧背景（snapkit M1）。
///
/// 上游 Ta 的覆盖层是“实时桌面 + 整窗 42% 黑色”，选区里也是暗的，且背后的视频、动画仍在动。
/// 微信截图是在冻结画面上框选、选区内保持原亮度。本类实现后者：
///
/// <code>
/// 构建一次：  明图 = 冻结帧        暗图 = 冻结帧 × (1 − dim)
/// 每次重绘：  后备缓冲 ← 暗图（全屏）
///             后备缓冲 ← 明图（仅选区）
///             （调用方在后备缓冲上画选区框、工具栏等）
///             窗口     ← 后备缓冲（一次拷贝，无闪烁）
/// </code>
///
/// 冻结帧是显示器物理像素；覆盖层窗口按本进程的 DPI 坐标创建。两者不一致时（非 DPI 感知进程
/// 遇到缩放屏）构建阶段用 HALFTONE 缩放一次，之后每帧都是 1:1 拷贝。
///
/// 必须在覆盖层窗口线程上创建、使用和释放。
/// </summary>
internal sealed class FrozenBackdrop : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly Surface _bright;
    private readonly Surface _dim;
    private readonly Surface _back;

    public FrozenBackdrop(RgbaBitmap frame, int windowWidth, int windowHeight, byte dimAlpha)
    {
        _width = windowWidth;
        _height = windowHeight;

        _bright = Surface.FromRgba(frame, keep: 255).FitTo(windowWidth, windowHeight);
        _dim = Surface.FromRgba(frame, keep: (byte)(255 - dimAlpha)).FitTo(windowWidth, windowHeight);
        _back = Surface.Create(windowWidth, windowHeight);
    }

    /// <summary>合成背景并返回后备缓冲的 DC，调用方可继续在上面绘制。</summary>
    public IntPtr BeginFrame(Native.RECT? highlight)
    {
        Native.BitBlt(_back.Dc, 0, 0, _width, _height, _dim.Dc, 0, 0, Native.SRCCOPY);

        if (highlight is { } r && r.Width > 0 && r.Height > 0)
        {
            Native.BitBlt(_back.Dc, r.left, r.top, r.Width, r.Height, _bright.Dc, r.left, r.top, Native.SRCCOPY);
        }

        return _back.Dc;
    }

    /// <summary>把后备缓冲整体拷到窗口。</summary>
    public void Present(IntPtr windowDc) =>
        Native.BitBlt(windowDc, 0, 0, _width, _height, _back.Dc, 0, 0, Native.SRCCOPY);

    public void Dispose()
    {
        _bright.Dispose();
        _dim.Dispose();
        _back.Dispose();
    }

    /// <summary>一块带 DC 的 32 位 DIB。</summary>
    private sealed class Surface : IDisposable
    {
        private readonly IntPtr _bitmap;
        private readonly IntPtr _previous;

        private Surface(IntPtr dc, IntPtr bitmap, IntPtr bits, int width, int height)
        {
            Dc = dc;
            _bitmap = bitmap;
            Bits = bits;
            Width = width;
            Height = height;
            _previous = Native.SelectObject(dc, bitmap);
        }

        public IntPtr Dc { get; }

        public IntPtr Bits { get; }

        public int Width { get; }

        public int Height { get; }

        public static Surface Create(int width, int height)
        {
            var header = new Native.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // 自上而下
                biPlanes = 1,
                biBitCount = 32,
            };

            var dc = Native.CreateCompatibleDC(IntPtr.Zero);
            var bitmap = Native.CreateDIBSection(dc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                Native.DeleteDC(dc);
                throw new InvalidOperationException($"CreateDIBSection 失败（{width}×{height}）");
            }

            return new Surface(dc, bitmap, bits, width, height);
        }

        /// <summary>RGBA → BGRA，每个通道乘以 keep/255（255 = 原样，用于明图）。</summary>
        public static unsafe Surface FromRgba(RgbaBitmap frame, byte keep)
        {
            var surface = Create(frame.Width, frame.Height);
            var destination = (byte*)surface.Bits;
            var count = (long)frame.Width * frame.Height * RgbaBitmap.BytesPerPixel;

            fixed (byte* source = frame.Pixels)
            {
                if (keep == 255)
                {
                    for (long i = 0; i < count; i += 4)
                    {
                        destination[i] = source[i + 2];
                        destination[i + 1] = source[i + 1];
                        destination[i + 2] = source[i];
                        destination[i + 3] = 255;
                    }
                }
                else
                {
                    for (long i = 0; i < count; i += 4)
                    {
                        destination[i] = (byte)(source[i + 2] * keep / 255);
                        destination[i + 1] = (byte)(source[i + 1] * keep / 255);
                        destination[i + 2] = (byte)(source[i] * keep / 255);
                        destination[i + 3] = 255;
                    }
                }
            }

            return surface;
        }

        /// <summary>
        /// 尺寸一致时原样返回自身；否则 HALFTONE 缩放出一份新的并释放自身。
        /// 调用后只应持有返回值。
        /// </summary>
        public Surface FitTo(int width, int height)
        {
            if (width == Width && height == Height)
            {
                return this;
            }

            var target = Create(width, height);
            Native.SetStretchBltMode(target.Dc, Native.HALFTONE);
            Native.StretchBlt(target.Dc, 0, 0, width, height, Dc, 0, 0, Width, Height, Native.SRCCOPY);
            Dispose();
            return target;
        }

        public void Dispose()
        {
            Native.SelectObject(Dc, _previous);
            Native.DeleteObject(_bitmap);
            Native.DeleteDC(Dc);
        }
    }
}
