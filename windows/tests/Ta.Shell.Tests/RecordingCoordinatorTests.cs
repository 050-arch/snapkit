using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Shell.Contracts;
using Ta.Shell.Fakes;
using Ta.Shell.Models;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;
using Ta.Shell.UI;

namespace Ta.Shell.Tests;

/// <summary>snapkit V2：Alt+A 工具栏的“录屏”按钮与“再按一次快捷键结束录屏”。</summary>
public sealed class RecordingCoordinatorTests
{
    private readonly ScriptedSelectionOverlay _overlay = new();
    private readonly FakeClipboardService _clipboard = new();
    private readonly FakeResultBarSink _resultBar = new();
    private readonly FakeScreenRecordingSession _recording = new();
    private readonly FakeSettingsStore _settings = new();
    private readonly CaptureCoordinator _coordinator;

    public RecordingCoordinatorTests()
    {
        var capture = new FakeScreenCapture();
        var router = new CaptureActionRouter(
            new FakeOcrService(),
            new FakeMultimodalService(),
            new FakeTranslationService(),
            new FakeAnnotationEditor(),
            new FakePinController(),
            new FakeImageEncoder(),
            _clipboard,
            new FakeScreenshotExporter(),
            _resultBar,
            _settings);

        _coordinator = new CaptureCoordinator(
            capture,
            _overlay,
            router,
            _clipboard,
            resultBar: _resultBar,
            settings: _settings,
            captureOnBackground: (_, _) => Task.FromResult(new RgbaBitmap(1920, 1080)),
            recording: _recording);
    }

    [Fact]
    public async Task 用快捷键开始的录制_再按一次快捷键就结束()
    {
        // 走快捷键真正的入口：AppModel 有“正在截图就忽略”的保护，不能把结束也挡掉。
        var app = new AppModel(new FakeHotKeyService(), _coordinator, new FakeOcrService(), _settings);
        _recording.HoldUntilFinished = true;
        _overlay.EnqueueSelection(new RectD(0, 0, 300, 300), CaptureQuickAction.RecordGif);

        var running = app.StartCaptureAsync(CaptureMode.Interactive);
        for (var i = 0; i < 100 && !_recording.IsRecording; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(_recording.IsRecording);
        await app.StartCaptureAsync(CaptureMode.Interactive);

        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, _recording.FinishRequests);
        Assert.False(app.IsCapturing);
    }

    [Fact]
    public async Task 工具栏动图_录成动图并复制()
    {
        _recording.NextOutcome = ScreenRecordingOutcome.Completed(
            @"C:\Videos\snapkit\demo.gif", TimeSpan.FromSeconds(4), 640, 360);
        _overlay.EnqueueSelection(new RectD(100, 200, 640, 360), CaptureQuickAction.RecordGif);

        var outcome = await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Equal(CaptureOutcomeKind.Completed, outcome.Kind);
        Assert.True(_recording.LastWasGif);
        Assert.Equal(@"C:\Videos\snapkit\demo.gif", _clipboard.Writes[^1].Text);
        Assert.Equal("动图已保存", _resultBar.Shown[^1].State.Title);
        Assert.DoesNotContain("声音", _resultBar.Shown[^1].State.Detail);
    }

    [Fact]
    public async Task 工具栏录屏_录选区并把视频文件复制到剪贴板()
    {
        _overlay.EnqueueSelection(new RectD(100, 200, 640, 360), CaptureQuickAction.Record);

        var outcome = await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Equal(CaptureOutcomeKind.Completed, outcome.Kind);
        var selection = Assert.Single(_recording.Calls);
        Assert.Equal(new RectD(100, 200, 640, 360), selection.GlobalRect);
        Assert.Equal(new RectD(0, 0, 1920, 1080), selection.ScreenFrame);
        Assert.True(_overlay.WasDismissed);

        var copied = Assert.Single(_clipboard.Writes);
        Assert.Equal(ClipboardContentKind.File, copied.Kind);
        Assert.Equal(@"C:\Videos\snapkit\demo.mp4", copied.Text);

        var (state, _) = _resultBar.Shown[^1];
        Assert.Equal(ResultBarKind.Success, state.Kind);
        Assert.Equal("录屏已保存", state.Title);
        Assert.Contains("1280 × 720 · 01:15 · 含电脑声音 · demo.mp4", state.Detail);
    }

    [Fact]
    public async Task 没录到声音时如实说明原因()
    {
        _recording.NextOutcome = ScreenRecordingOutcome.Completed(
            @"C:\Videos\snapkit\mute.mp4", TimeSpan.FromSeconds(5), 640, 360, audioNote: "没有可用的播放设备");
        _overlay.EnqueueSelection(new RectD(0, 0, 300, 300), CaptureQuickAction.Record);

        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Contains("无声音（没有可用的播放设备）", _resultBar.Shown[^1].State.Detail);
    }

    [Fact]
    public async Task 录屏不记为上次动作()
    {
        _overlay.EnqueueSelection(new RectD(0, 0, 300, 300), CaptureQuickAction.Record);
        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Null(_settings.Read(SettingKeys.LastPostCaptureQuickAction));
    }

    [Fact]
    public async Task 录屏中再按快捷键_结束录屏而不是开始新截图()
    {
        _recording.HoldUntilFinished = true;
        _overlay.EnqueueSelection(new RectD(0, 0, 300, 300), CaptureQuickAction.Record);
        var running = _coordinator.StartAsync(CaptureMode.Interactive);
        Assert.True(_recording.IsRecording);

        var second = await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Equal(1, _recording.FinishRequests);
        Assert.Equal(1, _overlay.BeginCount); // 没有打开第二个覆盖层
        Assert.Equal(CaptureOutcomeKind.Completed, second.Kind);

        var first = await running;
        Assert.Equal(CaptureOutcomeKind.Completed, first.Kind);
        Assert.Equal(ClipboardContentKind.File, Assert.Single(_clipboard.Writes).Kind);
    }

    [Fact]
    public async Task 取消录屏_不动剪贴板()
    {
        _recording.NextOutcome = ScreenRecordingOutcome.Cancelled();
        _overlay.EnqueueSelection(new RectD(0, 0, 300, 300), CaptureQuickAction.Record);

        var outcome = await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.True(outcome.WasCancelled);
        Assert.Empty(_clipboard.Writes);
        Assert.Equal("已取消录屏", _resultBar.Shown[^1].State.Title);
    }

    [Fact]
    public async Task 录屏失败_如实显示原因()
    {
        _recording.NextOutcome = ScreenRecordingOutcome.Failed("系统视频编码器不可用");
        _overlay.EnqueueSelection(new RectD(0, 0, 300, 300), CaptureQuickAction.Record);

        var outcome = await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Equal(CaptureOutcomeKind.Failed, outcome.Kind);
        Assert.Empty(_clipboard.Writes);
        var (state, options) = _resultBar.Shown[^1];
        Assert.Equal(ResultBarKind.Failure, state.Kind);
        Assert.Equal("系统视频编码器不可用", state.Detail);
        Assert.False(options.AutoHide);
    }

    [Theory]
    [InlineData(true, true, null, "含电脑声音和麦克风")]
    [InlineData(true, false, null, "含电脑声音")]
    [InlineData(false, true, null, "含麦克风")]
    [InlineData(true, false, "麦克风：没有找到麦克风", "含电脑声音（麦克风：没有找到麦克风）")]
    [InlineData(false, false, "未开启声音", "无声音（未开启声音）")]
    [InlineData(false, false, null, "无声音（未录到）")]
    public void 声音说明(bool system, bool microphone, string? note, string expected) =>
        Assert.Equal(expected, CaptureCoordinator.DescribeSound(ScreenRecordingOutcome.Completed(
            "a.mp4", TimeSpan.FromSeconds(1), 100, 100, system, microphone, note)));

    [Fact]
    public async Task 录了麦克风_结果条写明()
    {
        _recording.NextOutcome = ScreenRecordingOutcome.Completed(
            @"C:\Videos\snapkit\talk.mp4", TimeSpan.FromSeconds(9), 640, 360, hasSystemAudio: true, hasMicrophone: true);
        _overlay.EnqueueSelection(new RectD(0, 0, 300, 300), CaptureQuickAction.Record);

        await _coordinator.StartAsync(CaptureMode.Interactive);

        Assert.Contains("00:09 · 含电脑声音和麦克风 · talk.mp4", _resultBar.Shown[^1].State.Detail);
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(75, "01:15")]
    [InlineData(3661, "1:01:01")]
    public void 时长格式(int seconds, string expected) =>
        Assert.Equal(expected, CaptureCoordinator.FormatDuration(TimeSpan.FromSeconds(seconds)));
}
