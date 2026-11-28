using System.Drawing;
using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.Shell.Fakes;
using Ta.Shell.Models;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;
using Ta.Shell.UI;

namespace Ta.Shell.Tests;

/// <summary>snapkit：托盘面板“最近”区 —— 截图历史的存取、排序和面板布局。</summary>
public sealed class RecentCapturesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"snapkit-recent-{Guid.NewGuid():N}");

    private string Dir(string name) => Path.Combine(_root, name);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Touch(string directory, string name, DateTime time, int bytes = 10)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTime(path, time);
        return path;
    }

    [Fact]
    public void 保存截图_同一秒两张不覆盖()
    {
        var history = new CaptureHistory(Dir("最近截图"));
        var now = new DateTime(2026, 11, 28, 9, 30, 5);

        var first = history.Save(new byte[] { 1 }, now);
        var second = history.Save(new byte[] { 2 }, now);

        Assert.Equal("snapkit 截图 20261128-093005.png", Path.GetFileName(first));
        Assert.Equal("snapkit 截图 20261128-093005-2.png", Path.GetFileName(second));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(first));
    }

    [Fact]
    public void 超出上限删最旧的_只删自己存的()
    {
        var directory = Dir("最近截图");
        var mine = Touch(directory, "snapkit 截图 20200101-000000.png", new DateTime(2020, 1, 1));
        var users = Touch(directory, "我自己放的.png", new DateTime(2019, 1, 1));
        var history = new CaptureHistory(directory, keep: 2);

        history.Save(new byte[] { 1 }, new DateTime(2026, 11, 28, 9, 0, 0));
        history.Save(new byte[] { 2 }, new DateTime(2026, 11, 28, 9, 0, 1));

        Assert.False(File.Exists(mine));
        Assert.True(File.Exists(users));
        Assert.Equal(2, Directory.GetFiles(directory, "snapkit 截图 *.png").Length);
    }

    [Fact]
    public void 最近列表_截图和录屏按时间合并_只取图片和MP4()
    {
        var shots = Dir("snapkit");
        var history = Path.Combine(shots, "最近截图");
        var videos = Dir("videos");
        var t = new DateTime(2026, 11, 28, 9, 0, 0);

        Touch(shots, "snapkit-20261128-090000.png", t);
        Touch(history, "snapkit 截图 20261128-090300.png", t.AddMinutes(3));
        Touch(videos, "snapkit 录屏 20261128-090500.mp4", t.AddMinutes(5), bytes: 2048);
        Touch(videos, "说明.txt", t.AddMinutes(9));
        Touch(history, "旧的.png", t.AddDays(-3));

        var latest = CaptureHistory.Latest(3, new[] { shots, history }, videos);

        Assert.Equal(
            new[] { "snapkit 录屏 20261128-090500.mp4", "snapkit 截图 20261128-090300.png", "snapkit-20261128-090000.png" },
            latest.Select(item => Path.GetFileName(item.Path)));
        Assert.Equal(RecentCaptureKind.Recording, latest[0].Kind);
        Assert.Equal(2048, latest[0].Bytes);
        Assert.Equal(RecentCaptureKind.Screenshot, latest[1].Kind);
    }

    [Fact]
    public void 最近列表_文件夹还不存在时为空()
    {
        Assert.Empty(CaptureHistory.Latest(3, new[] { Dir("没有") }, Dir("也没有")));
    }

    [Fact]
    public async Task 复制截图时存一份_关掉设置就不存()
    {
        var directory = Dir("最近截图");
        var settings = new FakeSettingsStore();
        var router = Router(settings, new CaptureHistory(directory));

        await router.ExecuteAsync(Request(CaptureQuickAction.CopyImage));
        await router.LastHistoryWrite!;
        Assert.Single(Directory.GetFiles(directory));

        settings.Write(SettingKeys.SaveHistory, "false");
        await router.ExecuteAsync(Request(CaptureQuickAction.CopyImage));
        Assert.Single(Directory.GetFiles(directory));
    }

    [Fact]
    public async Task 钉图时也存一份()
    {
        var directory = Dir("最近截图");
        var router = Router(new FakeSettingsStore(), new CaptureHistory(directory));

        await router.ExecuteAsync(Request(CaptureQuickAction.Pin));
        await router.LastHistoryWrite!;

        Assert.Single(Directory.GetFiles(directory));
    }

    private static CaptureActionRouter Router(FakeSettingsStore settings, CaptureHistory history) => new(
        new FakeOcrService(), new FakeMultimodalService(), new FakeTranslationService(), new FakeAnnotationEditor(),
        new FakePinController(), new FakeImageEncoder(), new FakeClipboardService(), new FakeScreenshotExporter(),
        new FakeResultBarSink(), settings, history: history);

    private static CaptureActionRouter.ActionRequest Request(CaptureQuickAction action) =>
        new(action, new RgbaBitmap(40, 30), new CaptureSelection { GlobalRect = new RectD(0, 0, 40, 30) },
            new ClipboardCommitPolicy.ClipboardCommitTicket(0), jobIsLatest: true, jobId: 1);

    // ── 面板布局 ───────────────────────────────────────────────────────────

    [Fact]
    public void 最近区在头部和截图入口之间_面板高度包住底栏()
    {
        var firstRow = MenuBarLayout.RecentRowRect(0);
        var lastRow = MenuBarLayout.RecentRowRect(MenuBarLayout.RecentRowCount - 1);

        Assert.True(firstRow.Top > MenuBarLayout.HeaderHeight);
        Assert.True(lastRow.Bottom <= MenuBarLayout.EntryListTop);
        Assert.True(MenuBarLayout.EntryRect(0).Top >= MenuBarLayout.RecentSectionTop + MenuBarLayout.RecentSectionHeight);
        Assert.Equal(MenuBarLayout.FooterTop(MenuBarLayout.BuildEntries().Count) + MenuBarLayout.FooterHeight,
            MenuBarLayout.Height);
    }

    [Fact]
    public void 最近区命中_整行打开_行尾文件夹_标题行两个文件夹链接()
    {
        var row = MenuBarLayout.RecentRowRect(1);
        var reveal = MenuBarLayout.RecentRevealRect(1);

        Assert.Equal(new RecentHit(RecentHitKind.Open, 1),
            MenuBarLayout.HitTestRecent(3, Point.Round(new PointF(row.X + 20, row.Y + 10))));
        Assert.Equal(new RecentHit(RecentHitKind.Reveal, 1),
            MenuBarLayout.HitTestRecent(3, Point.Round(new PointF(reveal.X + (reveal.Width / 2), reveal.Y + 10))));
        Assert.Equal(RecentHitKind.ScreenshotFolder,
            MenuBarLayout.HitTestRecent(0, Center(MenuBarLayout.RecentFolderLinkRect(0))).Kind);
        Assert.Equal(RecentHitKind.RecordingFolder,
            MenuBarLayout.HitTestRecent(0, Center(MenuBarLayout.RecentFolderLinkRect(1))).Kind);

        // 只有一条时，第二行是空的，点了不算。
        Assert.Equal(RecentHitKind.None,
            MenuBarLayout.HitTestRecent(1, Point.Round(new PointF(row.X + 20, row.Y + 10))).Kind);
    }

    [Fact]
    public void 时间和大小的写法()
    {
        var now = new DateTime(2026, 11, 28, 20, 0, 0);

        Assert.Equal("今天 19:37", MenuBarLayout.FormatWhen(new DateTime(2026, 11, 28, 19, 37, 0), now));
        Assert.Equal("昨天 08:05", MenuBarLayout.FormatWhen(new DateTime(2026, 11, 27, 8, 5, 0), now));
        Assert.Equal("11月3日 10:02", MenuBarLayout.FormatWhen(new DateTime(2026, 11, 3, 10, 2, 0), now));
        Assert.Equal("2025年12月1日", MenuBarLayout.FormatWhen(new DateTime(2025, 12, 1, 10, 2, 0), now));
        Assert.Equal("860 KB", MenuBarLayout.FormatSize(860 * 1024));
        Assert.Equal("23.8 MB", MenuBarLayout.FormatSize(24_956_108));
    }

    private static Point Center(RectangleF rect) =>
        Point.Round(new PointF(rect.X + (rect.Width / 2), rect.Y + (rect.Height / 2)));
}
