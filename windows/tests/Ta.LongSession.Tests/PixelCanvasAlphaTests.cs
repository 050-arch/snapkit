using Ta.LongSession.Win32;

namespace Ta.LongSession.Tests;

/// <summary>
/// snapkit V2 回归：HUD 面板合成后必须是 panelAlpha 不透明度。
/// 上游把 0–1 的圆角覆盖度又除了 255，整块面板 alpha≈1，长截图 HUD 实际完全看不见。
/// </summary>
public sealed class PixelCanvasAlphaTests
{
    [Fact]
    public void 面板内部按panelAlpha合成_圆角外透明()
    {
        using var canvas = new PixelCanvas();
        canvas.Resize(100, 40);
        canvas.Clear(0x00FFFFFF);

        // 没有窗口：UpdateLayeredWindow 失败无妨，像素照常合成。
        canvas.CommitLayered(IntPtr.Zero, radius: 10, panelAlpha: 235);
        var pixels = canvas.ComposedPixels.ToArray();

        byte AlphaAt(int x, int y) => pixels[(y * 100 + x) * 4 + 3];

        Assert.Equal(235, AlphaAt(50, 20));
        Assert.Equal(235, pixels[(20 * 100 + 50) * 4]); // 白色预乘后 = alpha
        Assert.Equal(0, AlphaAt(0, 0));
        Assert.Equal(0, AlphaAt(99, 39));
    }
}
