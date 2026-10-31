using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Translate;

namespace Ta.Translate.Tests;

/// <summary>
/// snapkit O2：原位翻译图看得清 —— 原文被盖干净、译文字形完整落在原文行里。
/// 上游实测：底色 96% 不透明且取区域平均色（原文透出、灰块），TextOutW 当成基线画（字只剩一截），
/// 字号按框宽硬缩到 7 号，钉出来的图像一排马赛克。
/// </summary>
public sealed class FullImageReadabilityTests
{
    private const int Width = 400;
    private const int Height = 60;

    // 原文行：x 20..260，y 20..44（字高约 24），用纯红画“原文”，便于检查是否被盖干净。
    private static readonly RectD Box = new(20.0 / Width, 20.0 / Height, 240.0 / Width, 24.0 / Height);

    [Fact]
    public void 原文被完全盖住_不透出来()
    {
        var output = Render("你好，世界");

        Assert.Equal(0, CountPixels(output, 0, 0, Width, Height, IsRed));
    }

    [Fact]
    public void 译文字形完整落在原文那一行_上下半都有笔画()
    {
        var output = Render("截图翻译工具");

        var upper = CountPixels(output, 20, 18, 260, 32, IsInk);
        var lower = CountPixels(output, 20, 32, 260, 46, IsInk);
        Assert.True(upper > 30, $"上半部分笔画太少（{upper}），字可能被裁掉了");
        Assert.True(lower > 30, $"下半部分笔画太少（{lower}），字可能被裁掉了");
        Assert.Equal(0, CountPixels(output, 0, 50, Width, Height, IsInk)); // 没画到下一行去
    }

    [Fact]
    public void 译文比原文长时先用右侧空白_字号不缩到看不清()
    {
        var output = Render("这是一句明显比原文更长的中文译文，用来测试");

        // 字号不小于原字高的 0.62 倍：笔画的纵向跨度至少 12 像素。
        var rows = Enumerable.Range(0, Height).Where(y => CountPixels(output, 0, y, Width, y + 1, IsInk) > 0).ToList();
        Assert.True(rows.Count > 0);
        Assert.True(rows[^1] - rows[0] >= 12, $"译文字太小：笔画只跨 {rows[^1] - rows[0]} 行");
    }

    private static RgbaBitmap Render(string translation)
    {
        var source = new RgbaBitmap(Width, Height);
        source.Fill(250, 250, 250);
        for (var y = 22; y < 42; y++)
        {
            for (var x = 22; x < 258; x++)
            {
                if ((x / 4 + y / 3) % 2 == 0)
                {
                    var i = (y * source.Stride) + (x * 4);
                    source.Pixels[i] = 220;
                    source.Pixels[i + 1] = 20;
                    source.Pixels[i + 2] = 20;
                }
            }
        }

        var line = new TranslatedOcrLine("Hello world", translation, Box, 1f);
        return new TranslatedImageRenderer().Render(source, new[] { line }, ScreenshotTranslationMode.FullImage, "简体中文");
    }

    private static bool IsRed(byte r, byte g, byte b) => r > 150 && g < 120 && b < 120;

    private static bool IsInk(byte r, byte g, byte b) => r < 120 && g < 120 && b < 120;

    private static int CountPixels(RgbaBitmap image, int x0, int y0, int x1, int y1, Func<byte, byte, byte, bool> predicate)
    {
        var count = 0;
        for (var y = Math.Max(0, y0); y < Math.Min(image.Height, y1); y++)
        {
            for (var x = Math.Max(0, x0); x < Math.Min(image.Width, x1); x++)
            {
                var i = (y * image.Stride) + (x * 4);
                if (predicate(image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2]))
                {
                    count++;
                }
            }
        }

        return count;
    }
}
