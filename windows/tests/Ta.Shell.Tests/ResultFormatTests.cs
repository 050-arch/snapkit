using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Shell.Contracts;
using Ta.Shell.Fakes;
using Ta.Shell.Models;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;
using Ta.Shell.UI;

namespace Ta.Shell.Tests;

/// <summary>snapkit O2：结果的三种格式（纯文本 / Markdown / Tab 分列）与复制时的选择。</summary>
public sealed class ResultFormatTests
{
    [Fact]
    public void 没有的格式退回纯文本()
    {
        var plainOnly = new ResultTexts("纯文本");

        Assert.False(plainOnly.HasAlternatives);
        Assert.Equal("纯文本", plainOnly.For(ResultTextFormat.Markdown));
        Assert.Equal("纯文本", plainOnly.For(ResultTextFormat.Tabbed));
    }

    [Fact]
    public void 译文和原文上下拼接_每种格式各自拼()
    {
        var stacked = ResultTexts.Stack(new ResultTexts("译", "**译**", "译\t文"), new ResultTexts("src", "**src**", "s\trc"), "──");

        Assert.Equal("译\n\n──\n\nsrc", stacked.Plain);
        Assert.Equal("**译**\n\n──\n\n**src**", stacked.Markdown);
        Assert.Equal("译\t文\n\n──\n\ns\trc", stacked.Tabbed);
    }

    [Theory]
    [InlineData(null, ResultTextFormat.Plain)]
    [InlineData("plain", ResultTextFormat.Plain)]
    [InlineData("markdown", ResultTextFormat.Markdown)]
    [InlineData("tabbed", ResultTextFormat.Tabbed)]
    [InlineData("乱写", ResultTextFormat.Plain)]
    public void 格式设置的读写(string? raw, ResultTextFormat expected)
    {
        Assert.Equal(expected, ResultTexts.ParseFormat(raw));
        Assert.Equal(expected, ResultTexts.ParseFormat(ResultTexts.Raw(expected)));
    }

    [Theory]
    [InlineData(null, "# 标题\n正文")]
    [InlineData("markdown", "# 标题\n正文")]
    [InlineData("tabbed", "标题\t\n正文")]
    public async Task 取字按所选格式复制(string? format, string expectedMarkdownOrTabbed)
    {
        var overlay = new ScriptedSelectionOverlay();
        var clipboard = new FakeClipboardService();
        var settings = new FakeSettingsStore();
        if (format is not null)
        {
            settings.Write(SettingKeys.ResultTextFormat, format);
        }

        var ocr = new FakeOcrService("标题\n正文");
        ocr.NextResult = ocr.NextResult with { MarkdownText = "# 标题\n正文", TabbedText = "标题\t\n正文" };
        var router = new CaptureActionRouter(
            ocr, new FakeMultimodalService(), new FakeTranslationService(), new FakeAnnotationEditor(),
            new FakePinController(), new FakeImageEncoder(), clipboard, new FakeScreenshotExporter(),
            new FakeResultBarSink(), settings);
        var coordinator = new CaptureCoordinator(
            new FakeScreenCapture(), overlay, router, clipboard, settings: settings,
            captureOnBackground: (_, _) => Task.FromResult(new RgbaBitmap(400, 200)));
        overlay.EnqueueSelection(new RectD(0, 0, 400, 200), CaptureQuickAction.LocalOcr);

        await coordinator.StartAsync(CaptureMode.Interactive);

        var copied = Assert.Single(clipboard.Writes).Text;
        Assert.Equal(format is null ? "标题\n正文" : expectedMarkdownOrTabbed, copied);
    }
}
