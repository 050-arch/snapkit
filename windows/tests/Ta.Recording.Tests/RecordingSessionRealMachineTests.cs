using System.Runtime.InteropServices;
using Ta.Core.Capture;

namespace Ta.Recording.Tests;

/// <summary>
/// 真窗口：录屏会话弹出控制条与区域边框（都排除捕获），点控制条上的按钮结束。
/// 点击用 PostMessage 模拟，不移动真实鼠标；控制条只在屏幕左上角出现约一秒。
/// </summary>
public sealed class RecordingSessionRealMachineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "snapkit-rec-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData(RecordingHudButton.Finish)]
    [InlineData(RecordingHudButton.Cancel)]
    public async Task 点控制条按钮结束录屏(RecordingHudButton button)
    {
        var path = Path.Combine(_dir, $"{button}.mp4");
        var selection = new CaptureSelection
        {
            GlobalRect = new RectD(40, 40, 360, 200),
            ScreenFrame = new RectD(0, 0, GetSystemMetrics(0), GetSystemMetrics(1)),
        };
        var session = new RecordingSession();

        var running = session.RunAsync(selection, new RecordingOptions { OutputPath = path });

        var hud = await WaitForWindowAsync("SnapkitRecordingHud");
        var frame = await WaitForWindowAsync("SnapkitRecordingFrame");
        Assert.True(session.IsActive);

        // 两个窗口都不进录屏画面。
        Assert.True(GetWindowDisplayAffinity(hud, out var hudAffinity));
        Assert.Equal(WDA_EXCLUDEFROMCAPTURE, hudAffinity);
        Assert.True(GetWindowDisplayAffinity(frame, out var frameAffinity));
        Assert.Equal(WDA_EXCLUDEFROMCAPTURE, frameAffinity);

        // 控制条在选区下方；边框比选区大一圈。
        GetWindowRect(hud, out var hudRect);
        Assert.Equal(40 + 200 + RecordingHudLayout.Margin, hudRect.Top);
        GetWindowRect(frame, out var frameRect);
        Assert.Equal(38, frameRect.Left);
        Assert.Equal(40 + 360 + 2, frameRect.Right);

        await Task.Delay(700);

        // 按钮从右往左：取消（宽 52）、完成（宽 64），间距 6，右边距 6。
        var x = button == RecordingHudButton.Cancel
            ? RecordingHudLayout.Width - 6 - 26
            : RecordingHudLayout.Width - 6 - 52 - 6 - 32;
        var point = (IntPtr)((RecordingHudLayout.Height / 2 << 16) | x);

        // 只有松开（点工具栏时的那一下）不算点按钮。
        PostMessage(hud, WM_LBUTTONUP, IntPtr.Zero, point);
        await Task.Delay(300);
        Assert.True(session.IsActive);

        PostMessage(hud, WM_LBUTTONDOWN, (IntPtr)1, point);
        PostMessage(hud, WM_LBUTTONUP, IntPtr.Zero, point);

        var outcome = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(session.IsActive);
        Assert.False(IsWindow(hud) && IsWindowVisible(hud));

        if (button == RecordingHudButton.Finish)
        {
            Assert.NotNull(outcome.Result);
            Assert.True(File.Exists(path));
            Assert.InRange(outcome.Result!.Duration.TotalSeconds, 0.5, 3);
            Assert.Equal(360, outcome.Result.Width);
            Assert.Equal(200, outcome.Result.Height);
        }
        else
        {
            Assert.True(outcome.WasCancelled);
            Assert.False(File.Exists(path));
        }
    }

    [Fact]
    public async Task RequestFinish结束并保存()
    {
        var path = Path.Combine(_dir, "hotkey.mp4");
        var session = new RecordingSession();
        var running = session.RunAsync(
            new CaptureSelection
            {
                GlobalRect = new RectD(40, 40, 240, 160),
                ScreenFrame = new RectD(0, 0, GetSystemMetrics(0), GetSystemMetrics(1)),
            },
            new RecordingOptions { OutputPath = path });

        await WaitForWindowAsync("SnapkitRecordingHud");
        await Task.Delay(500);
        session.RequestFinish();

        var outcome = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(outcome.Result);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task 区域太小时直接失败且不弹窗口()
    {
        var session = new RecordingSession();
        var outcome = await session.RunAsync(
            new CaptureSelection
            {
                GlobalRect = new RectD(40, 40, 6, 6),
                ScreenFrame = new RectD(0, 0, GetSystemMetrics(0), GetSystemMetrics(1)),
            },
            new RecordingOptions { OutputPath = Path.Combine(_dir, "tiny.mp4") });

        Assert.NotNull(outcome.FailureMessage);
        Assert.Contains("太小", outcome.FailureMessage);
        Assert.False(session.IsActive);
    }

    private static async Task<IntPtr> WaitForWindowAsync(string className)
    {
        for (var i = 0; i < 100; i++)
        {
            var hwnd = FindWindowW(className, null);
            if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd))
            {
                return hwnd;
            }

            await Task.Delay(30);
        }

        throw new TimeoutException($"等不到窗口 {className}");
    }

    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
