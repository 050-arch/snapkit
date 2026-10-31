using Ta.Core.Capture;

namespace Ta.Recording.Tests;

public sealed class RecordingLogicTests
{
    [Fact]
    public void 暂停的时段不计入时长()
    {
        var now = TimeSpan.Zero;
        var clock = new RecordingClock(() => now);

        Assert.Equal(TimeSpan.Zero, clock.Elapsed);
        clock.Start();
        now = TimeSpan.FromSeconds(3);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Elapsed);

        clock.Pause();
        Assert.True(clock.IsPaused);
        now = TimeSpan.FromSeconds(10);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Elapsed);

        clock.Resume();
        Assert.False(clock.IsPaused);
        now = TimeSpan.FromSeconds(12);
        Assert.Equal(TimeSpan.FromSeconds(5), clock.Elapsed);
    }

    [Fact]
    public void 未开始时暂停和继续都无效()
    {
        var now = TimeSpan.Zero;
        var clock = new RecordingClock(() => now);
        clock.Pause();
        clock.Resume();
        now = TimeSpan.FromSeconds(4);
        Assert.False(clock.IsRunning);
        Assert.False(clock.IsPaused);
        Assert.Equal(TimeSpan.Zero, clock.Elapsed);
    }

    [Fact]
    public void 重复暂停不重复扣时()
    {
        var now = TimeSpan.Zero;
        var clock = new RecordingClock(() => now);
        clock.Start();
        now = TimeSpan.FromSeconds(2);
        clock.Pause();
        now = TimeSpan.FromSeconds(5);
        clock.Pause();
        clock.Resume();
        clock.Resume();
        now = TimeSpan.FromSeconds(6);
        Assert.Equal(TimeSpan.FromSeconds(3), clock.Elapsed);
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(65, "01:05")]
    [InlineData(3599, "59:59")]
    [InlineData(3725, "1:02:05")]
    public void 时长文本(int seconds, string expected) =>
        Assert.Equal(expected, RecordingClock.Format(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void 区域按比例换算成物理像素并裁成偶数()
    {
        // 150% 缩放的副屏：逻辑 1280×720 → 物理 1920×1080，位于虚拟桌面 x=1920。
        var selection = new CaptureSelection
        {
            GlobalRect = new RectD(1280 + 101, 51, 201, 101),
            ScreenFrame = new RectD(1280, 0, 1280, 720),
            BackingScaleFactor = 1.5,
        };
        var monitor = new RectI(1920, 0, 3840, 1080);

        var region = RecordingRegion.ToPhysicalPixels(selection, monitor);

        Assert.NotNull(region);
        Assert.Equal(1920 + 151, region!.Value.Left);
        Assert.Equal(76, region.Value.Top);
        Assert.Equal(0, region.Value.Width % 2);
        Assert.Equal(0, region.Value.Height % 2);
        Assert.InRange(region.Value.Width, 300, 304);
        Assert.InRange(region.Value.Height, 150, 154);
    }

    [Fact]
    public void 太小或不在屏上的区域返回null()
    {
        var screen = new RectD(0, 0, 1920, 1080);
        var monitor = new RectI(0, 0, 1920, 1080);

        Assert.Null(RecordingRegion.ToPhysicalPixels(
            new CaptureSelection { GlobalRect = new RectD(10, 10, 8, 300), ScreenFrame = screen }, monitor));
        Assert.Null(RecordingRegion.ToPhysicalPixels(
            new CaptureSelection { GlobalRect = new RectD(3000, 10, 300, 300), ScreenFrame = screen }, monitor));
    }

    [Fact]
    public void 默认保存到视频目录下的snapkit()
    {
        var path = ScreenRecorder.DefaultOutputPath(new DateTime(2026, 10, 30, 14, 5, 9));
        Assert.EndsWith(Path.Combine("snapkit", "snapkit 录屏 20261030-140509.mp4"), path);
    }

    [Fact]
    public void 控制条在选区下方居中()
    {
        var (x, y) = RecordingHudLayout.Place(new RectD(500, 100, 400, 300), new RectD(0, 0, 1920, 1040));
        Assert.Equal(500 + (400 - RecordingHudLayout.Width) / 2, x);
        Assert.Equal(100 + 300 + RecordingHudLayout.Margin, y);
    }

    [Fact]
    public void 下方放不下时放到选区上方()
    {
        var (_, y) = RecordingHudLayout.Place(new RectD(500, 600, 400, 420), new RectD(0, 0, 1920, 1040));
        Assert.Equal(600 - RecordingHudLayout.Margin - RecordingHudLayout.Height, y);
    }

    [Fact]
    public void 全屏选区时放进选区底部内侧_并夹在屏幕内()
    {
        var work = new RectD(0, 0, 1920, 1040);
        var (x, y) = RecordingHudLayout.Place(new RectD(0, 0, 1920, 1080), work);
        Assert.Equal(1040 - RecordingHudLayout.Margin - RecordingHudLayout.Height, y);
        Assert.InRange(x, 0, 1920 - RecordingHudLayout.Width);

        var (edgeX, _) = RecordingHudLayout.Place(new RectD(1850, 100, 60, 60), work);
        Assert.Equal(1920 - RecordingHudLayout.Width - 4, edgeX);
    }

    [Fact]
    public void 码率随画面变化且有上下限()
    {
        Assert.Equal(1_000_000u, Mp4FrameWriter.Bitrate(160, 96, 30));
        Assert.Equal(6_220_800u, Mp4FrameWriter.Bitrate(1920, 1080, 30));
        Assert.Equal(16_000_000u, Mp4FrameWriter.Bitrate(3840, 2160, 60));
    }
}
