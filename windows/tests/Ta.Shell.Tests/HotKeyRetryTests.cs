using Ta.Core.Imaging;
using Ta.Shell.Fakes;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;

namespace Ta.Shell.Tests;

/// <summary>snapkit：启动时 Alt+A 被占用，占用者退出后不用重启 snapkit 就能恢复。</summary>
public sealed class HotKeyRetryTests
{
    private readonly FakeHotKeyService _hotKeys = new();
    private readonly AppModel _app;

    public HotKeyRetryTests()
    {
        var clipboard = new FakeClipboardService();
        var settings = new FakeSettingsStore();
        var router = new CaptureActionRouter(
            new FakeOcrService(), new FakeMultimodalService(), new FakeTranslationService(), new FakeAnnotationEditor(),
            new FakePinController(), new FakeImageEncoder(), clipboard, new FakeScreenshotExporter(),
            new FakeResultBarSink(), settings);
        var coordinator = new CaptureCoordinator(
            new FakeScreenCapture(), new ScriptedSelectionOverlay(), router, clipboard, settings: settings,
            captureOnBackground: (_, _) => Task.FromResult(new RgbaBitmap(10, 10)));
        _app = new AppModel(_hotKeys, coordinator, new FakeOcrService(), settings, delay: (_, _) => Task.CompletedTask);
    }

    [Fact]
    public async Task 启动时注册失败_记下原因并等待重试()
    {
        _hotKeys.FailRegistration = true;

        await _app.StartAsync();

        Assert.True(_app.HotKeyRegistrationPending);
        Assert.Equal(_hotKeys.FailureMessage, _app.HotKeyRegistrationError);
        Assert.Equal(AppModel.HotKeyRegistrationFailedStatus, _app.StatusText);
    }

    [Fact]
    public async Task 占用者还在时重试失败_退出后重试成功并恢复状态()
    {
        _hotKeys.FailRegistration = true;
        await _app.StartAsync();

        Assert.False(_app.RetryHotKeyRegistration());
        Assert.True(_app.HotKeyRegistrationPending);

        _hotKeys.FailRegistration = false;
        Assert.True(_app.RetryHotKeyRegistration());

        Assert.False(_app.HotKeyRegistrationPending);
        Assert.Null(_app.HotKeyRegistrationError);
        Assert.Equal(AppModel.ReadyStatusText, _app.StatusText);
        Assert.NotNull(_hotKeys.RegisteredHandler);
    }

    [Fact]
    public async Task 启动时注册成功就不再重试()
    {
        await _app.StartAsync();
        var registrations = _hotKeys.RegisterCount;

        Assert.False(_app.HotKeyRegistrationPending);
        Assert.False(_app.RetryHotKeyRegistration());
        Assert.Equal(registrations, _hotKeys.RegisterCount);
    }
}
