using Ta.Platform.Drawing;

namespace Ta.Platform.Tests;

/// <summary>
/// 彩色 emoji 光栅化（snapkit M3c）。依赖系统自带的 Direct2D / DirectWrite 与 Segoe UI Emoji
/// （Windows 10 起自带），不需要显示器，CI 上也能跑。
/// </summary>
public class EmojiRasterizerTests
{
    [Fact]
    public void 笑脸是彩色的而且背景透明()
    {
        var bitmap = EmojiRasterizer.Rasterize("😀", 64);

        Assert.NotNull(bitmap);
        Assert.Equal(64, bitmap!.Width);

        // 四角透明
        Assert.Equal(0, Alpha(bitmap, 0, 0));
        Assert.Equal(0, Alpha(bitmap, 63, 63));

        // 中心不透明
        Assert.True(Alpha(bitmap, 32, 32) > 200, "emoji 中心应该不透明。");

        // 真的是彩色：有足够多的黄色像素（单色回退时只会有黑色或灰色）
        var yellow = 0;
        for (var i = 0; i < bitmap.Pixels.Length; i += 4)
        {
            var (r, g, b, a) = (bitmap.Pixels[i], bitmap.Pixels[i + 1], bitmap.Pixels[i + 2], bitmap.Pixels[i + 3]);
            if (a > 200 && r > 200 && g > 150 && b < 120)
            {
                yellow++;
            }
        }

        Assert.True(yellow > 64 * 64 / 10, $"笑脸应主要是黄色，实际黄色像素 {yellow} 个。");
    }

    [Fact]
    public void 同一个emoji和尺寸命中缓存()
    {
        var first = EmojiRasterizer.Rasterize("👍", 40);
        var second = EmojiRasterizer.Rasterize("👍", 40);

        Assert.NotNull(first);
        Assert.Same(first, second);
    }

    [Theory]
    [InlineData("", 32)]
    [InlineData("😀", 0)]
    [InlineData("😀", 5000)]
    public void 非法参数返回null(string emoji, int size)
    {
        Assert.Null(EmojiRasterizer.Rasterize(emoji, size));
    }

    private static byte Alpha(Ta.Core.Imaging.RgbaBitmap bitmap, int x, int y) =>
        bitmap.Pixels[(y * bitmap.Width + x) * 4 + 3];
}
