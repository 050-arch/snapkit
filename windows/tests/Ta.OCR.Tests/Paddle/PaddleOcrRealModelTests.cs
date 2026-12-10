using Ta.OCR.Engines;
using Ta.OCR.Engines.Paddle;

namespace Ta.OCR.Tests.Paddle;

/// <summary>
/// snapkit O1：随程序发布的 PaddleOCR 模型真实识别画出来的“截图”，核对文字与排版和原文 1:1。
/// </summary>
public sealed class PaddleOcrRealModelTests : IDisposable
{
    private readonly PaddleOnnxOcrEngine _engine = new();

    public void Dispose() => _engine.Dispose();

    [Fact]
    public void 模型随程序一起复制到输出目录() => Assert.True(_engine.IsAvailable);

    [Fact]
    public async Task 文档_网址大写列表空行分栏都与原文一致()
    {
        var sample = SampleScreens.Document();
        var result = await _engine.RecognizeAsync(sample.Image, new OCRRecognizeOptions(), CancellationToken.None);

        Assert.Equal(SampleScreens.Canonical(sample.Expected), SampleScreens.Canonical(result.Text));
        Assert.Equal("PP-OCRv6 本地识别", result.EngineLabel);
        Assert.False(result.IsLowConfidence);
    }

    [Fact]
    public async Task 深色界面小字_列和全大写原样保留()
    {
        var sample = SampleScreens.DarkUi();
        var result = await _engine.RecognizeAsync(sample.Image, new OCRRecognizeOptions(), CancellationToken.None);

        Assert.Equal(SampleScreens.Canonical(sample.Expected), SampleScreens.Canonical(result.Text));
    }

    [Fact]
    public async Task 同一框里用空格隔开的列_空格补回来()
    {
        var sample = SampleScreens.SpacedColumns();
        var result = await _engine.RecognizeAsync(sample.Image, new OCRRecognizeOptions(), CancellationToken.None);

        Assert.Equal(SampleScreens.Canonical(sample.Expected), SampleScreens.Canonical(result.Text));
        Assert.Matches("^设置 {2,}快捷键 {2,}AI 模型$", result.Text.Split('\n')[0]);
    }

    [Fact]
    public async Task 左右两栏之间留出多个空格()
    {
        var sample = SampleScreens.Document();
        var result = await _engine.RecognizeAsync(sample.Image, new OCRRecognizeOptions(), CancellationToken.None);

        var lastLine = result.Text.Split('\n')[^1];
        Assert.Matches("^左栏：发布页 {4,}Right Column: SHOW MORE$", lastLine);
    }

    [Fact]
    public async Task 聊天正文_行与空行一一对应_个别窄空格允许误差()
    {
        var sample = SampleScreens.Chat();
        var result = await _engine.RecognizeAsync(sample.Image, new OCRRecognizeOptions(), CancellationToken.None);

        var got = SampleScreens.Canonical(result.Text).Split('\n');
        var want = SampleScreens.Canonical(sample.Expected).Split('\n');
        Assert.Equal(want.Length, got.Length);
        for (var i = 0; i < want.Length; i++)
        {
            // 每行去掉空格后逐字一致，只放过中英之间极窄的空格和项目符号的识别差异。
            Assert.Equal(Strip(want[i]), Strip(got[i]));
        }

        Assert.Contains("https://github.com/050-arch/snapkit/releases/download/v0.1.0-preview/snapkit-", result.Text);
        Assert.Contains("I'll put it in a GitHub Release", result.Text);
    }

    [Fact]
    public async Task 文档行按排版顺序给出_坐标在图内()
    {
        var sample = SampleScreens.Document();
        var result = await _engine.RecognizeAsync(sample.Image, new OCRRecognizeOptions(), CancellationToken.None);

        var lines = result.Document.Blocks.SelectMany(b => b.Lines).ToList();
        Assert.Equal(8, lines.Count);
        Assert.StartsWith("直接下载", lines[0].Text);
        Assert.Equal("Right Column: SHOW MORE", lines[^1].Text);
        Assert.All(lines, line =>
        {
            Assert.InRange(line.BoundingBox.MinX, 0, 1);
            Assert.InRange(line.BoundingBox.MaxY, 0, 1.0001);
        });
    }

    [Fact]
    public async Task 内置引擎默认用PaddleOCR()
    {
        var builtIn = new BuiltInOcrEngine(_engine);
        var result = await builtIn.RecognizeAsync(SampleScreens.DarkUi().Image, new OCRRecognizeOptions(), CancellationToken.None);

        Assert.Equal("PP-OCRv6 本地识别", result.EngineLabel);
        Assert.Null(builtIn.LastFallbackReason);
    }

    [Fact]
    public async Task 真实识别结果也给出Markdown和Tab分列()
    {
        var dark = await _engine.RecognizeAsync(SampleScreens.DarkUi().Image, new OCRRecognizeOptions(), CancellationToken.None);
        var document = await _engine.RecognizeAsync(SampleScreens.Document().Image, new OCRRecognizeOptions(), CancellationToken.None);

        Assert.StartsWith("| 名称 | 状态 | 版本 |\n| --- | --- | --- |\n| snapkit.exe | RUNNING | v0.1.0 |", dark.MarkdownText);
        Assert.StartsWith("名称\t状态\t版本\nsnapkit.exe\tRUNNING\tv0.1.0", dark.TabbedText);
        Assert.Contains("1. 解压到 D:\\snapkit", document.MarkdownText);
        Assert.Contains("2. 双击 snapkit.exe，按 Alt+A 截图", document.MarkdownText);
    }

    [Fact]
    public async Task 识别完把内存还回去()
    {
        // 开着内存池时，识别完还多占着几百 MB，直到退出都不还。
        var screen = new Ta.Core.Imaging.RgbaBitmap(1920, 1080);
        screen.Fill(255, 255, 255);
        var before = PrivateMegabytes();
        await _engine.RecognizeAsync(screen, new OCRRecognizeOptions(), CancellationToken.None);

        Assert.InRange(PrivateMegabytes() - before, long.MinValue, 300);
    }

    private static long PrivateMegabytes()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.PrivateMemorySize64 >> 20;
    }

    private static string Strip(string line) =>
        line.Replace(" ", string.Empty).Replace("•", "·");
}
