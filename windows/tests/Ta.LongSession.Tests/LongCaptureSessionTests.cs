using Ta.Core.Capture;
using Ta.Core.Imaging;
using Ta.LongSession;

namespace Ta.LongSession.Tests;

/// <summary>
/// snapkit：长截图会话。用一张假网页（随机“文字”，逐行都不一样）加假滚轮跑完整流程，
/// 拼出来的图必须和网页逐像素一致。
/// </summary>
public sealed class LongCaptureSessionTests
{
    private const int ViewWidth = 600;
    private const int ViewHeight = 500;

    [Fact]
    public async Task 手动往下滚_拼出来和网页逐像素一致()
    {
        var page = new FakePage(2300);
        var (session, hud) = Begin(page);

        foreach (var step in new[] { 0, 110, 137, 203, 90, 251, 64 })
        {
            page.ScrollBy(step);
            Settle(session);
        }

        var image = await Finish(session);
        Assert.Equal(ViewHeight + 110 + 137 + 203 + 90 + 251 + 64, image.Height);
        AssertSamePixels(page.Page, image, image.Height);
        Assert.Equal(LongCaptureHint.Growing, hud.Last!.Hint);
    }

    [Fact]
    public async Task 滚动动画途中每次只挪一点_也不丢不重()
    {
        var page = new FakePage(2300);
        var (session, _) = Begin(page);
        Settle(session);

        // 平滑滚动：每 0.1 秒挪 37 像素，一共 20 次，然后停。
        for (var i = 0; i < 20; i++)
        {
            page.ScrollBy(37);
            session.Tick();
        }

        Settle(session);

        var image = await Finish(session);
        Assert.Equal(ViewHeight + (20 * 37), image.Height);
        AssertSamePixels(page.Page, image, image.Height);
    }

    [Fact]
    public async Task 滚太快没接上会提示_往回滚一点就接着截()
    {
        var page = new FakePage(3000);
        var (session, hud) = Begin(page);
        Settle(session);

        page.ScrollBy(900); // 超过一屏，没有重叠
        Settle(session);
        Assert.Equal(LongCaptureHint.LostTrack, hud.Last!.Hint);
        Assert.Equal(ViewHeight, hud.Last.PixelHeight);

        page.ScrollBy(-700);
        Settle(session);
        Assert.Equal(LongCaptureHint.Growing, hud.Last.Hint);

        page.ScrollBy(200);
        Settle(session);

        var image = await Finish(session);
        Assert.Equal(ViewHeight + 400, image.Height);
        AssertSamePixels(page.Page, image, image.Height);
    }

    [Fact]
    public async Task 往回滚再滚下来_不重复()
    {
        var page = new FakePage(2300);
        var (session, _) = Begin(page);

        foreach (var step in new[] { 0, 200, -150, 150, 200 })
        {
            page.ScrollBy(step);
            Settle(session);
        }

        var image = await Finish(session);
        Assert.Equal(ViewHeight + 400, image.Height);
        AssertSamePixels(page.Page, image, image.Height);
    }

    [Fact]
    public async Task 画面一直不动_长图就是一屏()
    {
        var page = new FakePage(2300);
        var (session, _) = Begin(page);
        for (var i = 0; i < 30; i++)
        {
            session.Tick();
        }

        Assert.Equal(ViewHeight, (await Finish(session)).Height);
    }

    [Fact]
    public async Task 空白页不动_不会凭空长出几行()
    {
        var page = new FakePage(2300, blank: true);
        var (session, _) = Begin(page);
        for (var i = 0; i < 30; i++)
        {
            session.Tick();
        }

        Assert.Equal(ViewHeight, (await Finish(session)).Height);
    }

    [Fact]
    public async Task 固定的顶栏只出现一次()
    {
        var page = new FakePage(2300, headerHeight: 60);
        var (session, _) = Begin(page);

        foreach (var step in new[] { 0, 150, 150, 150 })
        {
            page.ScrollBy(step);
            Settle(session);
        }

        var image = await Finish(session);
        Assert.Equal(ViewHeight + 450, image.Height);
        Assert.Equal(60, Enumerable.Range(0, image.Height).Count(y => FakePage.IsHeaderRow(image, y)));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(40)]
    [InlineData(230)]
    public async Task 自动滚动一直截到底(int pixelsPerNotch)
    {
        var page = new FakePage(3217) { PixelsPerNotch = pixelsPerNotch };
        var clock = new ManualClock();
        var (session, hud) = Begin(page, clock);
        Settle(session);

        session.ToggleAutoScroll();
        for (var i = 0; i < 400 && hud.Last!.Hint != LongCaptureHint.ReachedBottom; i++)
        {
            clock.Advance(0.1);
            session.Tick();
        }

        Assert.Equal(LongCaptureHint.ReachedBottom, hud.Last!.Hint);
        Assert.False(hud.Last.IsAutoScrolling);

        var image = await Finish(session);
        Assert.Equal(3217, image.Height);
        AssertSamePixels(page.Page, image, image.Height);
    }

    [Fact]
    public void 自动滚动时鼠标移开就等_移回来继续()
    {
        var page = new FakePage(3000);
        var clock = new ManualClock();
        var (session, hud) = Begin(page, clock);
        Settle(session);
        session.ToggleAutoScroll();
        Assert.True(page.CursorMoved);

        page.CursorOver = false;
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(0.1);
            session.Tick();
        }

        Assert.Equal(LongCaptureHint.AutoWaitingForCursor, hud.Last!.Hint);
        Assert.Equal(0, page.Offset);

        page.CursorOver = true;
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(0.1);
            session.Tick();
        }

        Assert.Equal(LongCaptureHint.AutoScrolling, hud.Last!.Hint);
        Assert.True(page.Offset > 0);
    }

    [Fact]
    public async Task 控制条的按钮_取消不出图_完成出图()
    {
        var (session, hud) = Begin(new FakePage(2300));
        var cancelled = new TaskCompletionSource();
        session.Cancelled += () => cancelled.TrySetResult();
        Settle(session);
        hud.Press(HudButton.Cancel);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(hud.Closed);

        (session, hud) = Begin(new FakePage(2300));
        var completed = new TaskCompletionSource<LongCaptureSessionResult>();
        session.Completed += completed.SetResult;
        Settle(session);
        hud.Press(HudButton.Finish);
        Assert.Single((await completed.Task.WaitAsync(TimeSpan.FromSeconds(5))).Images);
    }

    [Fact]
    public void 预览随长图变长_太长时只留最下面一截()
    {
        var red = new RgbaBitmap(280, 200);
        red.Fill(255, 0, 0);
        var blue = new RgbaBitmap(280, 2000);
        blue.Fill(0, 0, 255);

        var small = LongCapturePreviewWindow.Shrink(new[] { (red, 0, 200), (blue, 0, 100) }, 140, 400);
        Assert.Equal((140, 150), (small.Width, small.Height));
        Assert.Equal(255, small.Pixels[0]);
        Assert.Equal(255, small.Pixels[(149 * small.Stride) + 2]);

        var tail = LongCapturePreviewWindow.Shrink(new[] { (red, 0, 200), (blue, 0, 2000) }, 140, 400);
        Assert.Equal(400, tail.Height);
        Assert.Equal((0, 255), ((int)tail.Pixels[0], (int)tail.Pixels[2]));
    }

    [Fact]
    public void 预览优先放右边_其次左边_都放不下放进选区()
    {
        var work = new RectD(0, 0, 1920, 1040);

        Assert.Equal((910, 100), HudPlacement.PlacePreview(new RectD(100, 100, 800, 600), work, 150, 420));
        Assert.Equal((1000 - 160, 100), HudPlacement.PlacePreview(new RectD(1000, 100, 900, 600), work, 150, 420));
        Assert.Equal((1920 - 160, 4), HudPlacement.PlacePreview(new RectD(0, 0, 1920, 1080), work, 150, 420));
    }

    [Fact]
    public void 真窗口_画得出来_都不进截图()
    {
        using var hud = new LongCaptureHud();
        hud.Start(new CaptureSelection { GlobalRect = new RectD(300, 200, 500, 300), ScreenFrame = new RectD(0, 0, 1920, 1080) });
        try
        {
            foreach (var name in new[] { "SnapkitLongCaptureBar", "SnapkitLongCapturePreview", "SnapkitLongCaptureFrame" })
            {
                var window = FindWindowW(name, null);
                Assert.NotEqual(IntPtr.Zero, window);
                Assert.True(GetWindowDisplayAffinity(window, out var affinity));
                Assert.Equal(0x11u, affinity);
            }
        }
        finally
        {
            hud.Close();
        }
    }

    [Fact]
    public void 只有松开没有按下_不算点了按钮()
    {
        // 工具栏按下鼠标就启动长截图，控制条出现在鼠标下面，松手那一下曾经被当成点了“取消”。
        using var hud = new LongCaptureHud();
        var pressed = new List<HudButton>();
        hud.ButtonPressed += pressed.Add;
        hud.Start(new CaptureSelection { GlobalRect = new RectD(300, 200, 500, 300), ScreenFrame = new RectD(0, 0, 1920, 1080) });
        try
        {
            var bar = FindWindowW("SnapkitLongCaptureBar", null);
            var cancel = (IntPtr)(384 | (30 << 16));
            SendMessageW(bar, 0x202, IntPtr.Zero, cancel);
            Assert.Empty(pressed);

            SendMessageW(bar, 0x201, 1, cancel);
            SendMessageW(bar, 0x202, IntPtr.Zero, cancel);
            Assert.Equal(new[] { HudButton.Cancel }, pressed);
        }
        finally
        {
            hud.Close();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string className, string? title);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);

    // ── 脚手架 ───────────────────────────────────────────────────────────

    private static (LongCaptureSessionController Session, FakeHud Hud) Begin(FakePage page, ManualClock? clock = null)
    {
        var hud = new FakeHud();
        var session = new LongCaptureSessionController(page, wheel: page, hud: hud, clock: clock ?? new ManualClock());
        session.Begin(new CaptureSelection { GlobalRect = new RectD(0, 0, ViewWidth, ViewHeight) });
        return (session, hud);
    }

    /// <summary>画面停稳：同一画面连看三次。</summary>
    private static void Settle(LongCaptureSessionController session)
    {
        for (var i = 0; i < 3; i++)
        {
            session.Tick();
        }
    }

    private static async Task<RgbaBitmap> Finish(LongCaptureSessionController session)
    {
        var completed = new TaskCompletionSource<LongCaptureSessionResult>();
        session.Completed += completed.SetResult;
        session.Finish();
        return Assert.Single((await completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Images);
    }

    private static void AssertSamePixels(RgbaBitmap expected, RgbaBitmap actual, int rows)
    {
        for (var y = 0; y < rows; y++)
        {
            Assert.True(
                expected.Pixels.AsSpan(y * expected.Stride, expected.Stride)
                    .SequenceEqual(actual.Pixels.AsSpan(y * actual.Stride, actual.Stride)),
                $"第 {y} 行不一致");
        }
    }

    private sealed class ManualClock : IClock
    {
        private double _now = 100;

        public double Now() => _now;

        public void Advance(double seconds) => _now += seconds;
    }

    private sealed class FakeHud : ILongCaptureHud
    {
        public event Action<HudButton>? ButtonPressed;

        public LongCaptureHudState? Last { get; private set; }

        public bool Closed { get; private set; }

        public void Start(CaptureSelection selection) => Closed = false;

        public void Update(LongCaptureHudState state) => Last = state;

        public void Close() => Closed = true;

        public void Press(HudButton button) => ButtonPressed?.Invoke(button);
    }

    /// <summary>一张可以滚动的网页：同时充当屏幕截取和滚轮。</summary>
    private sealed class FakePage : IScreenCapture, IWheelDriver
    {
        private readonly int _headerHeight;

        public FakePage(int height, bool blank = false, int headerHeight = 0)
        {
            _headerHeight = headerHeight;
            Page = new RgbaBitmap(ViewWidth, height);
            Page.Fill(255, 255, 255);
            if (blank)
            {
                return;
            }

            // 一行行“文字”：每行高 14、间隔 8，字宽和笔画随机，全页没有两行一样。
            var random = new Random(7);
            for (var top = 6; top + 14 < height; top += 22)
            {
                for (var x = 20; x < ViewWidth - 30;)
                {
                    var glyph = random.Next(5, 13);
                    for (var row = 0; row < 14; row++)
                    {
                        for (var column = 0; column < glyph; column++)
                        {
                            if (random.Next(3) == 0)
                            {
                                var offset = ((top + row) * Page.Stride) + ((x + column) * 4);
                                Page.Pixels[offset] = Page.Pixels[offset + 1] = Page.Pixels[offset + 2] = 30;
                            }
                        }
                    }

                    x += glyph + (random.Next(6) == 0 ? 14 : 2);
                }
            }
        }

        public RgbaBitmap Page { get; }

        public int Offset { get; private set; }

        public int PixelsPerNotch { get; init; } = 100;

        public bool CursorOver { get; set; } = true;

        public bool CursorMoved { get; private set; }

        public void ScrollBy(int pixels) => Offset = Math.Clamp(Offset + pixels, 0, Page.Height - ViewHeight);

        public void Scroll(int notches) => ScrollBy(notches * PixelsPerNotch);

        public bool IsCursorOver(RectD region) => CursorOver;

        public void MoveCursorTo(RectD region) => CursorMoved = true;

        public IReadOnlyList<DisplayInfo> Displays { get; } = new[]
        {
            new DisplayInfo { Id = 1, Frame = new RectD(0, 0, ViewWidth, ViewHeight), PixelScale = 1, IsPrimary = true },
        };

        public IReadOnlyList<WindowInfo> Windows => Array.Empty<WindowInfo>();

        public RgbaBitmap CaptureDisplay(int displayId, double pixelScale)
        {
            var view = Page.Crop(0, Offset, ViewWidth, ViewHeight);
            for (var y = 0; y < _headerHeight; y++)
            {
                for (var x = 0; x < ViewWidth; x++)
                {
                    var i = (y * view.Stride) + (x * 4);
                    view.Pixels[i] = 20;
                    view.Pixels[i + 1] = 90;
                    view.Pixels[i + 2] = 200;
                }
            }

            return view;
        }

        public static bool IsHeaderRow(RgbaBitmap image, int y)
        {
            var i = (y * image.Stride) + (300 * 4);
            return image.Pixels[i] == 20 && image.Pixels[i + 1] == 90 && image.Pixels[i + 2] == 200;
        }

        public RgbaBitmap CropFrozen(RgbaBitmap frozenDisplay, CaptureSelection selection) => frozenDisplay;

        public RgbaBitmap CaptureWindow(IntPtr windowHandle, double pixelScale) => throw new NotSupportedException();

        public RgbaBitmap CaptureFrontmost(double pixelScale) => throw new NotSupportedException();

        public bool HasPermission => true;

        public bool RequestPermission() => true;
    }
}
