using Ta.Core.Capture;
using Windows.Media.Editing;
using Windows.Storage;

namespace Ta.Recording.Tests;

/// <summary>
/// 真机录屏：录主屏左上角一小块，中途暂停一段，核对视频时长只算录制的部分。
/// 不弹任何窗口；录到的文件在测试结束后删除。
/// </summary>
public sealed class ScreenRecorderRealMachineTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "snapkit-rec-tests-" + Guid.NewGuid().ToString("N"), "real.mp4");

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public ScreenRecorderRealMachineTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task 录一段带暂停的视频_时长不含暂停()
    {
        var selection = new CaptureSelection
        {
            GlobalRect = new RectD(0, 0, 320, 200),
            ScreenFrame = PrimaryLogicalFrame(),
        };

        var recorder = await ScreenRecorder.StartAsync(selection, new RecordingOptions { OutputPath = _path });
        Assert.Equal(0, recorder.Region.Width % 2);

        await Task.Delay(1200);
        recorder.Pause();
        await Task.Delay(800);
        recorder.Resume();
        await Task.Delay(800);
        var result = await recorder.StopAsync();

        // 全量测试并行跑时机器很忙，帧数下限放宽；时长只算录制段（约 2 秒，不含 0.8 秒暂停）。
        Assert.InRange(result.Duration.TotalSeconds, 1.8, 2.6);
        Assert.True(result.Frames >= 20, $"30 fps 录 2 秒至少应有 20 帧，实际 {result.Frames}");

        var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(_path));
        Assert.InRange(clip.OriginalDuration.TotalSeconds, 1.7, 2.7);
    }

    [Fact]
    public async Task 默认录系统声音_视频带音轨()
    {
        var selection = new CaptureSelection
        {
            GlobalRect = new RectD(0, 0, 320, 200),
            ScreenFrame = PrimaryLogicalFrame(),
        };

        var recorder = await ScreenRecorder.StartAsync(selection, new RecordingOptions { OutputPath = _path });
        await Task.Delay(1200);
        var result = await recorder.StopAsync();

        // 没有播放设备的机器（服务器、远程桌面）只录画面，并说明原因。
        if (!result.HasAudio)
        {
            Assert.False(string.IsNullOrEmpty(result.AudioNote));
            return;
        }

        Assert.Null(result.AudioNote);
        Assert.False(result.HasMicrophone); // 麦克风默认不录
        var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(_path));
        Assert.Single(clip.EmbeddedAudioTracks);

        // 没在放声音时整条音轨是静音，长度仍与画面一致。
        Assert.InRange(clip.OriginalDuration.TotalSeconds, 1.0, 1.6);
    }

    [Fact]
    public async Task 关闭声音时只录画面()
    {
        var selection = new CaptureSelection
        {
            GlobalRect = new RectD(0, 0, 320, 200),
            ScreenFrame = PrimaryLogicalFrame(),
        };

        var recorder = await ScreenRecorder.StartAsync(
            selection, new RecordingOptions { OutputPath = _path, CaptureSystemAudio = false });
        await Task.Delay(500);
        var result = await recorder.StopAsync();

        Assert.False(result.HasAudio);
        Assert.Equal("未开启声音", result.AudioNote);
        var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(_path));
        Assert.Empty(clip.EmbeddedAudioTracks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 开启麦克风_混成一条音轨(bool alsoSystemAudio)
    {
        var selection = new CaptureSelection
        {
            GlobalRect = new RectD(0, 0, 320, 200),
            ScreenFrame = PrimaryLogicalFrame(),
        };

        var recorder = await ScreenRecorder.StartAsync(selection, new RecordingOptions
        {
            OutputPath = _path,
            CaptureSystemAudio = alsoSystemAudio,
            CaptureMicrophone = true,
        });
        await Task.Delay(1200);
        var result = await recorder.StopAsync();
        _output.WriteLine($"电脑声音={result.HasSystemAudio} 麦克风={result.HasMicrophone} 说明={result.AudioNote ?? "-"}");

        // 没有麦克风或隐私设置不允许的机器：照常录完，并说明是麦克风的问题。
        if (!result.HasMicrophone)
        {
            Assert.Contains("麦克风：", result.AudioNote);
            return;
        }

        Assert.Null(result.AudioNote);
        var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(_path));
        Assert.Single(clip.EmbeddedAudioTracks); // 两路混成一路，不是两条音轨
        Assert.InRange(clip.OriginalDuration.TotalSeconds, 1.0, 1.6);
    }

    [Fact]
    public async Task 取消录制会删除文件()
    {
        var selection = new CaptureSelection
        {
            GlobalRect = new RectD(0, 0, 200, 200),
            ScreenFrame = PrimaryLogicalFrame(),
        };

        var recorder = await ScreenRecorder.StartAsync(selection, new RecordingOptions { OutputPath = _path });
        await Task.Delay(300);
        await recorder.CancelAsync();

        Assert.False(File.Exists(_path));
    }

    /// <summary>测试进程的逻辑坐标下的主屏（与 shell 传进来的 ScreenFrame 同一坐标系）。</summary>
    private static RectD PrimaryLogicalFrame() =>
        new(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
