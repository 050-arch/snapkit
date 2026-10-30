using System.Runtime.InteropServices;
using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Pinning.Interop;

namespace Ta.Pinning.Tests;

/// <summary>
/// snapkit M4b 真机验证：钉图右键“标注…”→ 编辑器返回新图 → 原位替换钉图，旧图可恢复。
/// 编辑器用注入的假实现（直接返回一张更宽的纯色图），不弹真实窗口。
/// </summary>
public sealed class PinAnnotateRealMachineTests : IDisposable
{
    private readonly ManualResetEventSlim _annotated = new();
    private readonly PinnedImageController _controller;
    private RgbaBitmap? _received;
    private int _editorApartment = -1;

    public PinAnnotateRealMachineTests()
    {
        _controller = new PinnedImageController(new PinnedImageOptions
        {
            AnnotateImage = image =>
            {
                _received = image;
                _editorApartment = (int)Thread.CurrentThread.GetApartmentState();
                var result = Solid(image.Width * 2, image.Height, 200);
                _annotated.Set();
                return result;
            },
        });
    }

    public void Dispose()
    {
        _controller.Dispose();
        _annotated.Dispose();
    }

    [Fact]
    public void 标注后钉图被原位替换且旧图可恢复()
    {
        var pin = _controller.Pin(
            Solid(200, 100, 40),
            new CaptureSelection { GlobalRect = new RectD(300, 300, 200, 100) },
            new PinSizeD(200, 100));
        var origin = pin.Origin;
        var size = pin.ContentSize;
        Assert.True(PinInterop.IsWindowVisible(pin.WindowHandle));

        PostMessage(pin.WindowHandle, PinInterop.WM_COMMAND,
            (IntPtr)(PinMenuSpec.CommandIdBase + (int)PinCommand.Annotate), IntPtr.Zero);

        Assert.True(_annotated.Wait(5000), "编辑器回调应被调用");
        Assert.Equal((int)ApartmentState.STA, _editorApartment);
        Assert.Equal(200, _received!.Width);

        // 替换：旧窗口销毁、新钉图出现，旧图进入「恢复最近关闭」。
        WaitUntil(() => _controller.RestorablePinCount == 1 && _controller.VisiblePinCount == 1, 5000);
        Assert.Equal(1, _controller.VisiblePinCount);
        Assert.Equal(1, _controller.RestorablePinCount);
        Assert.False(IsWindow(pin.WindowHandle));

        // 新钉图同原点、同显示比例（宽度翻倍 → 显示宽度翻倍）。
        var replacement = _controller.VisiblePins().Single();
        Assert.Equal(origin.X, replacement.Origin.X, 0);
        Assert.Equal(origin.Y, replacement.Origin.Y, 0);
        Assert.Equal(size.Width * 2, replacement.ContentSize.Width, 0);
        Assert.Equal(size.Height, replacement.ContentSize.Height, 0);
    }

    private static RgbaBitmap Solid(int width, int height, byte value)
    {
        var bitmap = new RgbaBitmap(width, height);
        for (var i = 0; i < bitmap.Pixels.Length; i += 4)
        {
            bitmap.Pixels[i] = value;
            bitmap.Pixels[i + 1] = value;
            bitmap.Pixels[i + 2] = value;
            bitmap.Pixels[i + 3] = 255;
        }

        return bitmap;
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(20);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);
}
