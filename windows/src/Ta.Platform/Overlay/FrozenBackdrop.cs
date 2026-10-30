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
    public IntPtr BeginFrame(PixelRect? highlight)
    {
        Native.BitBlt(_back.Dc, 0, 0, _width, _height, _dim.Dc, 0, 0, Native.SRCCOPY);

        if (highlight is { IsEmpty: false } r)
        {
            Native.BitBlt(_back.Dc, r.Left, r.Top, r.Width, r.Height, _bright.Dc, r.Left, r.Top, Native.SRCCOPY);
        }

        if (_layer is { } layer)
        {
            var d = _layerAt;
            if (layer.Width == d.Width && layer.Height == d.Height)
            {
                Native.BitBlt(_back.Dc, d.Left, d.Top, d.Width, d.Height, layer.Dc, 0, 0, Native.SRCCOPY);
            }
            else
            {
                Native.SetStretchBltMode(_back.Dc, Native.HALFTONE);
                Native.StretchBlt(_back.Dc, d.Left, d.Top, d.Width, d.Height,
                    layer.Dc, 0, 0, layer.Width, layer.Height, Native.SRCCOPY);
            }
        }

        return _back.Dc;
    }

    private Surface? _layer;
    private PixelRect _layerAt;

    /// <summary>
    /// 标注层（snapkit M3a）：已提交的标注渲染进选区后的整块图像，每帧盖在选区位置上。
    /// 传 null 清除。图像尺寸与 <paramref name="destination"/> 不同时按比例缩放绘制。
    /// </summary>
    public void SetLayer(RgbaBitmap? image, PixelRect destination)
    {
        _layer?.Dispose();
        _layer = image is null ? null : Surface.FromRgba(image, keep: 255);
        _layerAt = destination;
    }

    /// <summary>读冻结帧（原亮度）在客户区坐标处的颜色。越界返回 false。</summary>
    public unsafe bool TryGetPixel(int x, int y, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (x < 0 || y < 0 || x >= _width || y >= _height)
        {
            return false;
        }

        var p = (byte*)_bright.Bits + ((long)y * _width + x) * 4; // BGRA
        b = p[0];
        g = p[1];
        r = p[2];
        return true;
    }

    /// <summary>
    /// 放大镜：把冻结帧以 (centerX, centerY) 为中心、边长 <paramref name="sourceSize"/> 的区域
    /// 按最近邻放大画到 <paramref name="target"/>。越界部分用黑色填充。
    /// </summary>
    public void DrawZoom(IntPtr hdc, Native.RECT target, int centerX, int centerY, int sourceSize)
    {
        var half = sourceSize / 2;
        var left = centerX - half;
        var top = centerY - half;

        Native.FillRect(hdc, ref target, Native.GetStockObject(Native.BLACK_BRUSH));

        // 只拷贝与冻结帧相交的部分，按比例映射到目标矩形里对应的位置。
        var srcLeft = Math.Max(0, left);
        var srcTop = Math.Max(0, top);
        var srcRight = Math.Min(_width, left + sourceSize);
        var srcBottom = Math.Min(_height, top + sourceSize);
        if (srcRight <= srcLeft || srcBottom <= srcTop)
        {
            return;
        }

        var scaleX = (double)target.Width / sourceSize;
        var scaleY = (double)target.Height / sourceSize;
        var destX = target.left + (int)Math.Round((srcLeft - left) * scaleX);
        var destY = target.top + (int)Math.Round((srcTop - top) * scaleY);
        var destW = (int)Math.Round((srcRight - srcLeft) * scaleX);
        var destH = (int)Math.Round((srcBottom - srcTop) * scaleY);

        Native.SetStretchBltMode(hdc, Native.COLORONCOLOR);
        Native.StretchBlt(hdc, destX, destY, destW, destH,
            _bright.Dc, srcLeft, srcTop, srcRight - srcLeft, srcBottom - srcTop, Native.SRCCOPY);
    }

    /// <summary>把后备缓冲整体拷到窗口。</summary>
    public void Present(IntPtr windowDc) =>
        Native.BitBlt(windowDc, 0, 0, _width, _height, _back.Dc, 0, 0, Native.SRCCOPY);

    public void Dispose()
    {
        _bright.Dispose();
        _dim.Dispose();
        _back.Dispose();
        _layer?.Dispose();
        _layer = null;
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
