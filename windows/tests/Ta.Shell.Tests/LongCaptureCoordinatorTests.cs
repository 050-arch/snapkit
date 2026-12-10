using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Shell.Contracts;
using Ta.Shell.Fakes;
using Ta.Shell.Models;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;

namespace Ta.Shell.Tests;

/// <summary>snapkit：工具栏“长截图”走完后的收尾，以及再按一次快捷键 = 完成。</summary>
public sealed class LongCaptureCoordinatorTests
{
    private readonly FakeLongCaptureSession _session = new();
    private readonly FakeClipboardService _clipboard = new();
    private readonly FakeResultBarSink _bar = new();
    private readonly FakeScreenshotExporter _exporter = new();
    private readonly ScriptedSelectionOverlay _overlay = new();

    private CaptureCoordinator Coordinator()
    {
        var router = new CaptureActionRouter(
            new FakeOcrService(), new FakeMultimodalService(), new FakeTranslationService(), new FakeAnnotationEditor(),
            new FakePinController(), new FakeImageEncoder(), _clipboard, _exporter, _bar);
        _overlay.EnqueueSelection(new RectD(0, 0, 400, 200), CaptureQuickAction.LongCapture);
        return new CaptureCoordinator(
            new FakeScreenCapture(), _overlay, router, _clipboard, _session, _bar,
            captureOnBackground: (_, _) => Task.FromResult(new RgbaBitmap(400, 200)));
    }

    [Fact]
    public async Task 完成后直接复制整张长图()
    {
        _session.NextOutcome = LongCaptureOutcome.Completed(new[] { new RgbaBitmap(400, 3000) });

        await Coordinator().StartAsync(CaptureMode.Interactive);

        Assert.Single(_session.Calls);
        Assert.Single(_clipboard.Writes);
    }

    [Fact]
    public async Task 正在长截图时再按快捷键_等于完成()
    {
        _session.IsActive = true;

        await Coordinator().StartAsync(CaptureMode.Interactive);

        Assert.Equal(1, _session.FinishRequests);
        Assert.Empty(_session.Calls);
    }
}
