using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Shell.Contracts;
using Ta.Shell.Fakes;
using Ta.Shell.Models;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;
using Ta.Shell.UI;

namespace Ta.Shell.Tests;

/// <summary>snapkit O1：截图翻译逐行对译，译文与原图的行、空行、分栏一一对应。</summary>
public sealed class LineByLineTranslationTests
{
    private readonly ScriptedSelectionOverlay _overlay = new();
    private readonly FakeClipboardService _clipboard = new();
    private readonly FakeOcrService _ocr = new();
    private readonly FakeTranslationService _translation = new();
    private readonly FakeSettingsStore _settings = new();
    private readonly FakePinController _pins = new();
    private readonly CaptureCoordinator _coordinator;

    public LineByLineTranslationTests()
    {
        var router = new CaptureActionRouter(
            _ocr,
            new FakeMultimodalService(),
            _translation,
            new FakeAnnotationEditor(),
            _pins,
            new FakeImageEncoder(),
            _clipboard,
            new FakeScreenshotExporter(),
            new FakeResultBarSink(),
            _settings);

        _coordinator = new CaptureCoordinator(
            new FakeScreenCapture(),
            _overlay,
            router,
            _clipboard,
            settings: _settings,
            captureOnBackground: (_, _) => Task.FromResult(new RgbaBitmap(1000, 1000)));

        // 1000×1000 的图上：两栏表头、两行正文、隔一段空白的网址行。坐标是归一化、左上原点。
        _ocr.NextLines = new[]
        {
            new OcrLine("Name", new RectD(0.01, 0.01, 0.032, 0.02), 0.98),
            new OcrLine("Status", new RectD(0.20, 0.01, 0.048, 0.02), 0.98),
            new OcrLine("Hello world", new RectD(0.01, 0.04, 0.088, 0.02), 0.98),
            new OcrLine("Second line", new RectD(0.01, 0.07, 0.088, 0.02), 0.98),
            new OcrLine("https://example.com/a", new RectD(0.01, 0.12, 0.168, 0.02), 0.98),
        };
    }

    [Fact]
    public async Task 纯文字模式_逐行翻译_行数空行分栏都与原图对应()
    {
        _settings.Write(SettingKeys.TranslationDefaultMode, "textOnly");
        _overlay.EnqueueSelection(new RectD(0, 0, 1000, 1000), CaptureQuickAction.TranslateText);

        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Contains("TranslateSegments(5)", _translation.Calls);
        Assert.DoesNotContain(_translation.Calls, call => call.StartsWith("TranslateText", StringComparison.Ordinal));

        var copied = Assert.Single(_clipboard.Writes).Text!.Split('\n');
        Assert.Equal(5, copied.Length); // 4 行文字 + 网址前的一个空行
        Assert.Matches("^\\[译\\]Name {5,}\\[译\\]Status$", copied[0]);
        Assert.Equal("[译]Hello world", copied[1]);
        Assert.Equal("[译]Second line", copied[2]);
        Assert.Equal(string.Empty, copied[3]);
        Assert.Equal("[译]https://example.com/a", copied[4]);
    }

    [Fact]
    public async Task 原位模式_剪贴板里的译文同样按原图排版()
    {
        _settings.Write(SettingKeys.TranslationDefaultMode, "fullImage");
        _overlay.EnqueueSelection(new RectD(0, 0, 1000, 1000), CaptureQuickAction.TranslateText);

        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Single(_pins.Pinned);
        Assert.Contains("PinOver", _pins.Calls); // 按原选区 1:1 钉，不走会缩到 640×480 的普通钉图
        var copied = Assert.Single(_clipboard.Writes).Text!.Split('\n');
        Assert.Equal(5, copied.Length);
        Assert.Equal(string.Empty, copied[3]);
    }

    [Fact]
    public async Task 默认是纯文字翻译_不钉图()
    {
        _overlay.EnqueueSelection(new RectD(0, 0, 1000, 1000), CaptureQuickAction.TranslateText);

        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Empty(_pins.Pinned);
        Assert.Equal(5, Assert.Single(_clipboard.Writes).Text!.Split('\n').Length);
    }

    [Fact]
    public async Task 选了表格格式时_复制的译文用Tab分列()
    {
        _settings.Write(SettingKeys.ResultTextFormat, "tabbed");
        _overlay.EnqueueSelection(new RectD(0, 0, 1000, 1000), CaptureQuickAction.TranslateText);

        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.StartsWith("[译]Name\t[译]Status\n[译]Hello world", Assert.Single(_clipboard.Writes).Text);
    }

    [Fact]
    public void 设置里的双语图片模式能被读出() =>
        Assert.Equal(TranslationMode.Bilingual, CaptureSettings.Load(WithMode("bilingualImage")).TranslationDefaultMode);

    private static FakeSettingsStore WithMode(string raw)
    {
        var store = new FakeSettingsStore();
        store.Write(SettingKeys.TranslationDefaultMode, raw);
        return store;
    }

    [Fact]
    public async Task 逐行翻译失败时退回整段翻译()
    {
        _settings.Write(SettingKeys.TranslationDefaultMode, "textOnly");
        _ocr.NextLines = Array.Empty<OcrLine>();
        _overlay.EnqueueSelection(new RectD(0, 0, 1000, 1000), CaptureQuickAction.TranslateText);

        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Contains(_translation.Calls, call => call.StartsWith("TranslateText", StringComparison.Ordinal));
        Assert.Equal(_translation.NextText, Assert.Single(_clipboard.Writes).Text);
    }

    [Theory]
    [InlineData("https://github.com/050-arch/snapkit", true)]
    [InlineData("D:\\Projects\\snapkit", true)]
    [InlineData("snapkit.exe", true)]
    [InlineData("v0.1.0", true)]
    [InlineData("Ctrl+Shift+S", true)]
    [InlineData("MF_E_INVALIDMEDIATYPE", true)]
    [InlineData("83.8 MB", false)]
    [InlineData("404", true)]
    [InlineData("someone@example.com", true)]
    [InlineData("Done.", false)]
    [InlineData("Name:", false)]
    [InlineData("RUNNING", false)]
    [InlineData("Show more", false)]
    public void 哪些行原样保留不发给模型(string text, bool keep) =>
        Assert.Equal(keep, SegmentTranslationRules.KeepAsIs(text));

    [Fact]
    public void 剪贴板文本统一成CRLF换行() =>
        Assert.Equal("a\r\nb\r\n\r\nc\r\nd", Win32ClipboardService.ToCrLf("a\nb\r\n\nc\rd"));
}
