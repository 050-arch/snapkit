using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Ta.Core.Imaging;

namespace Ta.Platform.Drawing;

/// <summary>
/// 彩色 emoji 光栅化（snapkit M3c：表情贴纸）。
///
/// GDI、GDI+ 和 Ta 的配方渲染器（GetGlyphOutlineW 轮廓填充）都只能画**单色**字形；
/// Windows 上的彩色 emoji（Segoe UI Emoji 的 COLR/CPAL 图层）只有 DirectWrite + Direct2D 能画。
/// 这里不引入第三方包，直接走 COM：
///
/// <code>
/// D2D1CreateFactory → ID2D1Factory::CreateDCRenderTarget（软件渲染、BGRA 预乘 alpha）
///   → BindDC(32 位 DIB 段) → BeginDraw → Clear(透明)
///   → DrawText(emoji, IDWriteTextFormat("Segoe UI Emoji", 居中), D2D1_DRAW_TEXT_OPTIONS_ENABLE_COLOR_FONT)
///   → EndDraw → 读回 DIB（预乘 BGRA → 非预乘 RGBA）
/// </code>
///
/// 结果按 (emoji, 尺寸) 缓存。调用方只读，不得修改或释放返回的位图。
/// 接口方法按 vtable 序号调用，序号来自 d2d1.h / dwrite.h 的声明顺序（见各常量注释）。
/// </summary>
public static class EmojiRasterizer
{
    private static readonly ConcurrentDictionary<(string Emoji, int Size), RgbaBitmap> Cache = new();

    /// <summary>
    /// 把一个 emoji 渲染成 <paramref name="size"/>×<paramref name="size"/> 的透明背景彩色位图。
    /// 渲染失败时返回 null（调用方应退化为不画，而不是崩溃）。
    /// </summary>
    public static RgbaBitmap? Rasterize(string emoji, int size)
    {
        if (string.IsNullOrEmpty(emoji) || size <= 0 || size > 1024)
        {
            return null;
        }

        if (Cache.TryGetValue((emoji, size), out var cached))
        {
            return cached;
        }

        try
        {
            var bitmap = RasterizeCore(emoji, size);
            if (bitmap is not null)
            {
                Cache.TryAdd((emoji, size), bitmap);
            }

            return bitmap;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ── vtable 序号 ─────────────────────────────────────────────────
    // IUnknown: QueryInterface 0, AddRef 1, Release 2
    private const int Release = 2;

    // ID2D1Factory（IUnknown 之后）：ReloadSystemMetrics 3, GetDesktopDpi 4, Create*Geometry 5–10,
    // CreateStrokeStyle 11, CreateDrawingStateBlock 12, CreateWicBitmapRenderTarget 13,
    // CreateHwndRenderTarget 14, CreateDxgiSurfaceRenderTarget 15, CreateDCRenderTarget 16
    private const int FactoryCreateDcRenderTarget = 16;

    // ID2D1RenderTarget（ID2D1Resource::GetFactory 3 之后）：CreateBitmap 4 … CreateSolidColorBrush 8 …
    // DrawText 27 … SetTextAntialiasMode 34 … Clear 47, BeginDraw 48, EndDraw 49；ID2D1DCRenderTarget::BindDC 57
    private const int TargetCreateSolidColorBrush = 8;
    private const int TargetDrawText = 27;
    private const int TargetSetTextAntialiasMode = 34;
    private const int TargetClear = 47;
    private const int TargetBeginDraw = 48;
    private const int TargetEndDraw = 49;
    private const int TargetBindDc = 57;

    // IDWriteFactory：GetSystemFontCollection 3 … CreateTextFormat 15
    private const int WriteFactoryCreateTextFormat = 15;

    // IDWriteTextFormat：SetTextAlignment 3, SetParagraphAlignment 4
    private const int TextFormatSetTextAlignment = 3;
    private const int TextFormatSetParagraphAlignment = 4;

    private const uint DxgiFormatB8G8R8A8Unorm = 87;
    private const uint AlphaModePremultiplied = 1;
    private const uint RenderTargetTypeSoftware = 1;
    private const uint TextAntialiasGrayscale = 2;
    private const uint DrawTextOptionsEnableColorFont = 4;
    private const uint TextAlignmentCenter = 2;
    private const uint ParagraphAlignmentCenter = 2;

    private static readonly Guid IidD2D1Factory = new("06152247-6f50-465a-9245-118bfd3b6007");
    private static readonly Guid IidDWriteFactory = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorF
    {
        public float R, G, B, A;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectF
    {
        public float Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderTargetProperties
    {
        public uint Type;
        public uint PixelFormat;
        public uint AlphaMode;
        public float DpiX;
        public float DpiY;
        public uint Usage;
        public uint MinLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    private static unsafe RgbaBitmap? RasterizeCore(string emoji, int size)
    {
        IntPtr d2dFactory = IntPtr.Zero, writeFactory = IntPtr.Zero, target = IntPtr.Zero;
        IntPtr brush = IntPtr.Zero, format = IntPtr.Zero, memoryDc = IntPtr.Zero, section = IntPtr.Zero, previous = IntPtr.Zero;

        try
        {
            var iid = IidD2D1Factory;
            if (D2D1CreateFactory(0 /* SINGLE_THREADED */, ref iid, IntPtr.Zero, out d2dFactory) < 0)
            {
                return null;
            }

            iid = IidDWriteFactory;
            if (DWriteCreateFactory(0 /* SHARED */, ref iid, out writeFactory) < 0)
            {
                return null;
            }

            var properties = new RenderTargetProperties
            {
                Type = RenderTargetTypeSoftware,
                PixelFormat = DxgiFormatB8G8R8A8Unorm,
                AlphaMode = AlphaModePremultiplied,
                DpiX = 96,
                DpiY = 96,
            };

            var createTarget = (delegate* unmanaged[Stdcall]<IntPtr, RenderTargetProperties*, IntPtr*, int>)Slot(d2dFactory, FactoryCreateDcRenderTarget);
            if (createTarget(d2dFactory, &properties, &target) < 0)
            {
                return null;
            }

            // 32 位自上而下 DIB 段作为绘制目标。
            var header = new BitmapInfoHeader
            {
                Size = (uint)sizeof(BitmapInfoHeader),
                Width = size,
                Height = -size,
                Planes = 1,
                BitCount = 32,
            };
            memoryDc = CreateCompatibleDC(IntPtr.Zero);
            section = CreateDIBSection(memoryDc, ref header, 0, out var bits, IntPtr.Zero, 0);
            if (section == IntPtr.Zero || bits == IntPtr.Zero)
            {
                return null;
            }

            previous = SelectObject(memoryDc, section);

            var bounds = new Rect { Right = size, Bottom = size };
            var bindDc = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Rect*, int>)Slot(target, TargetBindDc);
            if (bindDc(target, memoryDc, &bounds) < 0)
            {
                return null;
            }

            // 文字格式：Segoe UI Emoji，字号取边长的 0.78（emoji 字形约占 1 em，留一点边距），居中。
            var createFormat = (delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr, uint, uint, uint, float, char*, IntPtr*, int>)
                Slot(writeFactory, WriteFactoryCreateTextFormat);
            fixed (char* family = "Segoe UI Emoji")
            fixed (char* locale = "en-us")
            {
                if (createFormat(writeFactory, family, IntPtr.Zero, 400, 0, 5, size * 0.78f, locale, &format) < 0)
                {
                    return null;
                }
            }

            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(format, TextFormatSetTextAlignment))(format, TextAlignmentCenter);
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(format, TextFormatSetParagraphAlignment))(format, ParagraphAlignmentCenter);

            var black = new ColorF { A = 1 };
            var createBrush = (delegate* unmanaged[Stdcall]<IntPtr, ColorF*, IntPtr, IntPtr*, int>)Slot(target, TargetCreateSolidColorBrush);
            if (createBrush(target, &black, IntPtr.Zero, &brush) < 0)
            {
                return null;
            }

            // 预乘 alpha 目标上 ClearType 不可用，用灰度抗锯齿。
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, void>)Slot(target, TargetSetTextAntialiasMode))(target, TextAntialiasGrayscale);

            ((delegate* unmanaged[Stdcall]<IntPtr, void>)Slot(target, TargetBeginDraw))(target);

            var transparent = default(ColorF);
            ((delegate* unmanaged[Stdcall]<IntPtr, ColorF*, void>)Slot(target, TargetClear))(target, &transparent);

            var layout = new RectF { Right = size, Bottom = size };
            var drawText = (delegate* unmanaged[Stdcall]<IntPtr, char*, uint, IntPtr, RectF*, IntPtr, uint, uint, void>)Slot(target, TargetDrawText);
            fixed (char* text = emoji)
            {
                drawText(target, text, (uint)emoji.Length, format, &layout, brush, DrawTextOptionsEnableColorFont, 0 /* NATURAL */);
            }

            var endDraw = (delegate* unmanaged[Stdcall]<IntPtr, ulong*, ulong*, int>)Slot(target, TargetEndDraw);
            if (endDraw(target, null, null) < 0)
            {
                return null;
            }

            return ToStraightRgba((byte*)bits, size);
        }
        finally
        {
            if (previous != IntPtr.Zero)
            {
                SelectObject(memoryDc, previous);
            }

            if (section != IntPtr.Zero)
            {
                DeleteObject(section);
            }

            if (memoryDc != IntPtr.Zero)
            {
                DeleteDC(memoryDc);
            }

            ReleaseCom(brush);
            ReleaseCom(format);
            ReleaseCom(target);
            ReleaseCom(writeFactory);
            ReleaseCom(d2dFactory);
        }
    }

    /// <summary>预乘 BGRA → 非预乘 RGBA（<see cref="RgbaBitmap"/> 的约定）。</summary>
    private static unsafe RgbaBitmap ToStraightRgba(byte* source, int size)
    {
        var bitmap = new RgbaBitmap(size, size);
        var pixels = bitmap.Pixels;
        var count = size * size * 4;

        for (var i = 0; i < count; i += 4)
        {
            var a = source[i + 3];
            if (a == 0)
            {
                continue; // 新位图默认全 0，即完全透明
            }

            pixels[i] = (byte)Math.Min(255, source[i + 2] * 255 / a);
            pixels[i + 1] = (byte)Math.Min(255, source[i + 1] * 255 / a);
            pixels[i + 2] = (byte)Math.Min(255, source[i] * 255 / a);
            pixels[i + 3] = a;
        }

        return bitmap;
    }

    private static unsafe IntPtr Slot(IntPtr comObject, int index) => (*(IntPtr**)comObject)[index];

    private static unsafe void ReleaseCom(IntPtr comObject)
    {
        if (comObject != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(comObject, Release))(comObject);
        }
    }

    [DllImport("d2d1.dll")]
    private static extern int D2D1CreateFactory(uint factoryType, ref Guid riid, IntPtr options, out IntPtr factory);

    [DllImport("dwrite.dll")]
    private static extern int DWriteCreateFactory(uint factoryType, ref Guid riid, out IntPtr factory);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);
}
