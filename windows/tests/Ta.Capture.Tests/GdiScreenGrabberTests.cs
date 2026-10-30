using Xunit.Abstractions;
using Ta.Capture.Win32;

namespace Ta.Capture.Tests;

/// <summary>
/// GDI 快速冻结路径（snapkit M1）。
///
/// 像素转换是纯逻辑，始终运行；真机抓取与 <see cref="RealCaptureTests"/> 一样，
/// 设 <c>TA_CAPTURE_REAL=1</c> 才运行。
/// </summary>
public class GdiScreenGrabberTests
{
    private readonly ITestOutputHelper _output;

    public GdiScreenGrabberTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void BGRA转RGBA并置为不透明()
    {
        // 两个像素：B=10 G=20 R=30 A=0，B=40 G=50 R=60 A=7
        var pixels = new byte[] { 10, 20, 30, 0, 40, 50, 60, 7 };

        GdiScreenGrabber.BgraToRgbaOpaque(pixels);

        Assert.Equal(new byte[] { 30, 20, 10, 255, 60, 50, 40, 255 }, pixels);
    }

    [Fact]
    public void 尺寸与期望不符时返回null而不是错图()
    {
        if (!RealEnabled())
        {
            return;
        }

        Assert.Null(GdiScreenGrabber.TryGrabMonitor(PrimaryMonitor(), 1, 1));
    }

    [Fact]
    public void GDI与WGC整屏冻结尺寸一致()
    {
        if (!RealEnabled())
        {
            return;
        }

        var display = new GraphicsCaptureScreenCapture().Displays.First(d => d.IsPrimary);

        using var gdi = new GraphicsCaptureScreenCapture { UseGdiFastPath = true };
        using var wgc = new GraphicsCaptureScreenCapture { UseGdiFastPath = false };
        using var fast = gdi.CaptureDisplay(display.Id, display.PixelScale);
        using var slow = wgc.CaptureDisplay(display.Id, display.PixelScale);

        _output.WriteLine($"GDI {fast.Width}×{fast.Height}，WGC {slow.Width}×{slow.Height}");
        Assert.Equal(slow.Width, fast.Width);
        Assert.Equal(slow.Height, fast.Height);

        // 不是黑帧：至少有一定的像素多样性（与 RealCaptureTests 的黑帧护栏同理）。
        var distinct = new HashSet<int>();
        for (var i = 0; i < fast.Pixels.Length && distinct.Count < 16; i += 4 * 997)
        {
            distinct.Add(fast.Pixels[i] | (fast.Pixels[i + 1] << 8) | (fast.Pixels[i + 2] << 16));
        }

        Assert.True(distinct.Count >= 16, "GDI 冻结帧疑似黑帧或纯色。");
    }

    private bool RealEnabled()
    {
        if (Environment.GetEnvironmentVariable("TA_CAPTURE_REAL") == "1")
        {
            return true;
        }

        _output.WriteLine("跳过：设 TA_CAPTURE_REAL=1 才跑真机捕获。");
        return false;
    }

    private static IntPtr PrimaryMonitor() =>
        DisplayEnumerator.Enumerate().First(m => m.IsPrimary).Handle;
}
