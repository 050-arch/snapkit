using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.LongSession.Win32;

namespace Ta.LongSession;

/// <summary>
/// 长截图的实时预览：已经截到的长图缩小显示在选区旁边，一边滚一边变长（对标微信）。
/// 图太长时只显示最下面一截 —— 用户关心的是“刚滚到的这里截上了没有”。
/// </summary>
public sealed class LongCapturePreviewWindow : UiThreadWindow
{
    public const int Width = 150;
    public const int Height = 420;
    private const int Padding = 5;
    private const uint WS_EX_TRANSPARENT = 0x0000_0020;

    private readonly RectD _selection;
    private PixelCanvas? _canvas;
    private volatile RgbaBitmap? _image;

    public LongCapturePreviewWindow(RectD selection) : base("SnapkitLongCapturePreview")
    {
        _selection = selection;
    }

    public static int ImageWidth => Width - (2 * Padding);

    public static int ImageHeight => Height - (2 * Padding);

    protected override string ThreadName => "长截图预览";

    protected override uint Style => Native.WS_POPUP;

    // 鼠标穿透：预览盖在页面上时不挡滚轮和点击。
    protected override uint ExStyle => Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW
        | Native.WS_EX_TOPMOST | Native.WS_EX_LAYERED | WS_EX_TRANSPARENT;

    protected override (int Left, int Top, int Width, int Height) Placement
    {
        get
        {
            var (x, y) = HudPlacement.PlacePreview(_selection, HudPlacement.WorkAreaFor(_selection), Width, Height);
            return (x, y, Width, Height);
        }
    }

    public void SetImage(RgbaBitmap image)
    {
        _image = image;
        Post(Native.WM_APP_UPDATE);
    }

    protected override void OnCreated()
    {
        _canvas = new PixelCanvas();
        _canvas.Resize(Width, Height);
        Render();
        Native.SetWindowDisplayAffinity(Hwnd, Native.WDA_EXCLUDEFROMCAPTURE);
        Native.ShowWindow(Hwnd, Native.SW_SHOWNOACTIVATE);
    }

    protected override void OnClosing()
    {
        _canvas?.Dispose();
        _canvas = null;
    }

    protected override IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == Native.WM_APP_UPDATE)
        {
            Render();
            return IntPtr.Zero;
        }

        return Native.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void Render()
    {
        if (_canvas is not { } canvas)
        {
            return;
        }

        canvas.Clear(Native.PanelBackdrop);
        if (_image is { } image)
        {
            canvas.DrawImage(image, Padding, Padding);
        }

        canvas.CommitLayered(Hwnd, 8, Native.HudAlpha);
    }

    /// <summary>
    /// 直接从条带取样缩小，不先合成整张长图。超过 <paramref name="maximumHeight"/> 时取最下面一截。
    /// </summary>
    public static RgbaBitmap Shrink(
        IReadOnlyList<(RgbaBitmap Frame, int SourceY, int Height)> strips, int width, int maximumHeight)
    {
        var sourceWidth = strips[0].Frame.Width;
        var sourceHeight = strips.Sum(strip => strip.Height);
        var scale = sourceWidth / (double)width;
        var height = Math.Clamp((int)Math.Round(sourceHeight / scale), 1, maximumHeight);
        var firstSourceY = Math.Max(0, sourceHeight - (height * scale));

        var result = new RgbaBitmap(width, height);
        Span<int> sums = stackalloc int[3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                // 每个点取 3×3 个样本平均，文字缩小后还看得出形状。
                sums.Clear();
                for (var sy = 0; sy < 3; sy++)
                {
                    var sourceY = (int)Math.Min(sourceHeight - 1, firstSourceY + ((y + ((sy + 0.5) / 3)) * scale));
                    var (frame, row) = Locate(strips, sourceHeight, sourceY);
                    for (var sx = 0; sx < 3; sx++)
                    {
                        var column = (int)Math.Min(sourceWidth - 1, (x + ((sx + 0.5) / 3)) * scale);
                        var offset = (row * frame.Stride) + (column * RgbaBitmap.BytesPerPixel);
                        for (var c = 0; c < 3; c++)
                        {
                            sums[c] += frame.Pixels[offset + c];
                        }
                    }
                }

                var target = (y * result.Stride) + (x * RgbaBitmap.BytesPerPixel);
                for (var c = 0; c < 3; c++)
                {
                    result.Pixels[target + c] = (byte)(sums[c] / 9);
                }

                result.Pixels[target + 3] = 255;
            }
        }

        return result;
    }

    private static (RgbaBitmap Frame, int Row) Locate(
        IReadOnlyList<(RgbaBitmap Frame, int SourceY, int Height)> strips, int totalHeight, int y)
    {
        // 从后往前找：取样多半落在最近的条带上。
        var end = totalHeight;
        for (var i = strips.Count - 1; i > 0; i--)
        {
            var start = end - strips[i].Height;
            if (y >= start)
            {
                return (strips[i].Frame, strips[i].SourceY + y - start);
            }

            end = start;
        }

        return (strips[0].Frame, strips[0].SourceY + y);
    }
}
