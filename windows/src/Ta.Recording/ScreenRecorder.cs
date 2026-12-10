using System.Runtime.InteropServices;
using Ta.Core.Capture;

namespace Ta.Recording;

/// <summary>录屏参数。</summary>
public sealed record RecordingOptions
{
    /// <summary>输出到哪：.mp4 是视频，.gif 是动图（没有声音）。</summary>
    public required string OutputPath { get; init; }

    internal bool IsGif => Path.GetExtension(OutputPath).Equals(".gif", StringComparison.OrdinalIgnoreCase);

    /// <summary>帧率。30 对教程、演示足够，文件也小。</summary>
    public int FrameRate { get; init; } = 30;

    /// <summary>是否把鼠标指针录进画面。</summary>
    public bool ShowCursor { get; init; } = true;

    /// <summary>是否录电脑正在播放的声音（WASAPI 回环）。打不开播放设备时只录画面。</summary>
    public bool CaptureSystemAudio { get; init; } = true;

    /// <summary>是否录麦克风（默认录音设备），与电脑声音混成一条音轨。打不开麦克风时照常录其余部分。</summary>
    public bool CaptureMicrophone { get; init; }
}

/// <summary>一次录屏的结果。</summary>
/// <param name="AudioNote">
/// 要录的声音有哪一路没录到、为什么（“未开启声音”“麦克风：没有找到麦克风”…）；都录到时为 null。
/// </param>
public sealed record RecordingResult(
    string Path,
    TimeSpan Duration,
    int Width,
    int Height,
    int Frames,
    int DroppedFrames,
    bool HasSystemAudio = false,
    string? AudioNote = null,
    bool HasMicrophone = false)
{
    /// <summary>视频里有音轨。</summary>
    public bool HasAudio => HasSystemAudio || HasMicrophone;
}

/// <summary>
/// 录屏引擎（snapkit V2）：专用线程按帧率抓取屏幕区域，交给 <see cref="Mp4FrameWriter"/> 编码。
///
/// 时间戳取自 <see cref="RecordingClock"/>，暂停的时段不计入，恢复后视频无缝接上。
/// 抓帧慢于帧率时（大区域、机器忙）按实际间隔出帧，视频时长仍与真实时间一致。
/// </summary>
public sealed class ScreenRecorder
{
    private readonly RecordingOptions _options;
    private readonly IntPtr _monitor;
    private readonly CaptureSelection _selection;
    private readonly TaskCompletionSource<RecordingResult> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _stopRequested;
    private volatile bool _cancelRequested;
    private Thread? _thread;

    private ScreenRecorder(IntPtr monitor, CaptureSelection selection, RecordingOptions options)
    {
        _monitor = monitor;
        _selection = selection;
        _options = options;
    }

    public RecordingClock Clock { get; } = new();

    /// <summary>实际录制的物理像素区域（启动后有效）。</summary>
    public RectI Region { get; private set; }

    /// <summary>录制线程意外结束（编码器出错、显示器断开）时触发。</summary>
    public event Action<string>? Failed;

    /// <summary>开始录制选区。区域无效或编码器不可用时抛出 <see cref="InvalidOperationException"/>。</summary>
    public static async Task<ScreenRecorder> StartAsync(CaptureSelection selection, RecordingOptions options)
    {
        // 显示器句柄与 DPI 感知无关：在调用方线程上按选区中心取，录制线程里再按物理像素解释。
        var center = new POINT
        {
            X = (int)Math.Round(selection.GlobalRect.X + selection.GlobalRect.Width / 2),
            Y = (int)Math.Round(selection.GlobalRect.Y + selection.GlobalRect.Height / 2),
        };
        var monitor = MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST);

        var recorder = new ScreenRecorder(monitor, selection, options);
        recorder._thread = new Thread(recorder.Run) { IsBackground = true, Name = "snapkit 录屏" };
        recorder._thread.Start();
        await recorder._started.Task.ConfigureAwait(false);
        return recorder;
    }

    public void Pause() => Clock.Pause();

    public void Resume() => Clock.Resume();

    /// <summary>停止并写完文件。</summary>
    public Task<RecordingResult> StopAsync()
    {
        _stopRequested = true;
        return _finished.Task;
    }

    /// <summary>停止并删除已写的文件。</summary>
    public async Task CancelAsync()
    {
        _cancelRequested = true;
        _stopRequested = true;
        try
        {
            await _finished.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 取消时不关心编码结果。
        }

        try
        {
            File.Delete(_options.OutputPath);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Run()
    {
        var previousDpi = ScreenRegionGrabber.EnterPerMonitorAware();
        timeBeginPeriod(1);
        IFrameWriter? writer = null;
        ScreenRegionGrabber? grabber = null;
        AudioCapture? system = null;
        AudioCapture? microphone = null;
        Thread? audioThread = null;
        var started = false;

        try
        {
            var monitorRect = ScreenRegionGrabber.MonitorRect(_monitor)
                ?? throw new InvalidOperationException("找不到选区所在的显示器。");
            Region = RecordingRegion.ToPhysicalPixels(_selection, monitorRect)
                ?? throw new InvalidOperationException($"录屏区域太小（至少 {RecordingRegion.MinimumSide}×{RecordingRegion.MinimumSide} 像素）。");

            var notes = new List<string>();
            if (_options.CaptureSystemAudio)
            {
                system = AudioCapture.TryCreateSystem(out var error);
                if (system is null)
                {
                    notes.Add(error ?? "无法打开系统声音");
                }
            }

            if (_options.CaptureMicrophone)
            {
                // 麦克风跟随电脑声音的采样率，两路才能逐样本混音。
                microphone = AudioCapture.TryCreateMicrophone(system?.SampleRate ?? 48000, out var error);
                if (microphone is null)
                {
                    notes.Add($"麦克风：{error ?? "无法打开"}");
                }
            }

            if (!_options.CaptureSystemAudio && !_options.CaptureMicrophone)
            {
                notes.Add("未开启声音");
            }

            var sources = new[] { system, microphone }.OfType<AudioCapture>().ToArray();
            grabber = new ScreenRegionGrabber(Region);
            writer = CreateWriter(sources.FirstOrDefault()?.SampleRate ?? 0);
            if (sources.Length > 0 && writer is not Mp4FrameWriter { AudioSampleRate: > 0 })
            {
                // 带音轨的编码器起不来：退回只录画面，不让整个录屏失败。
                foreach (var source in sources)
                {
                    source.Dispose();
                }

                system = microphone = null;
                sources = Array.Empty<AudioCapture>();
                notes.Add("系统音频编码器不可用");
            }

            foreach (var source in sources)
            {
                source.Start();
            }

            Clock.Start();
            started = true;
            _started.TrySetResult();

            if (sources.Length > 0)
            {
                var activeWriter = (Mp4FrameWriter)writer;
                audioThread = new Thread(() => AudioLoop(sources, activeWriter)) { IsBackground = true, Name = "snapkit 录屏声音" };
                audioThread.Start();
            }

            CaptureLoop(grabber, writer);
            audioThread?.Join();

            writer.CompleteAsync().GetAwaiter().GetResult();
            _finished.TrySetResult(new RecordingResult(
                _options.OutputPath, Clock.Elapsed, Region.Width, Region.Height, writer.WrittenFrames, writer.DroppedFrames,
                HasSystemAudio: system is not null,
                AudioNote: notes.Count > 0 ? string.Join("；", notes) : null,
                HasMicrophone: microphone is not null));
        }
        catch (Exception error)
        {
            if (!started)
            {
                _started.TrySetException(error);
            }
            else if (!_cancelRequested)
            {
                Failed?.Invoke(error.Message);
            }

            _finished.TrySetException(error);
        }
        finally
        {
            _stopRequested = true;
            audioThread?.Join();
            system?.Dispose();
            microphone?.Dispose();
            grabber?.Dispose();
            if (writer is not null)
            {
                writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            timeEndPeriod(1);
            if (previousDpi != IntPtr.Zero)
            {
                SetThreadDpiAwarenessContext(previousDpi);
            }
        }
    }

    private IFrameWriter CreateWriter(int audioSampleRate)
    {
        if (_options.IsGif)
        {
            return new GifFrameWriter(_options.OutputPath, Region.Width, Region.Height);
        }

        if (audioSampleRate > 0)
        {
            try
            {
                return Mp4FrameWriter.CreateAsync(
                        _options.OutputPath, Region.Width, Region.Height, _options.FrameRate, audioSampleRate)
                    .GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                // 落到下面只录画面。
            }
        }

        return Mp4FrameWriter.CreateAsync(_options.OutputPath, Region.Width, Region.Height, _options.FrameRate)
            .GetAwaiter().GetResult();
    }

    /// <summary>
    /// 每 10 ms 取一次各路声音，每路按录制时钟整理成连续音轨（补静音、丢弃暂停），
    /// 再逐样本混成一路交给编码器。
    /// </summary>
    private void AudioLoop(AudioCapture[] sources, Mp4FrameWriter writer)
    {
        var mixer = new AudioMixer(
            sources.Length,
            writer.AudioSampleRate,
            (pcm, length, timestamp) => writer.WriteAudio(pcm.AsSpan(0, length), timestamp));
        var tracks = sources
            .Select((_, index) => new AudioTrackBuilder(
                writer.AudioSampleRate,
                AudioCapture.BytesPerFrame,
                (pcm, length, _) => mixer.Add(index, pcm.AsSpan(0, length))))
            .ToArray();
        var alive = sources.Select(_ => true).ToArray();

        void Step(bool final)
        {
            var paused = Clock.IsPaused;
            var elapsed = Clock.Elapsed;
            for (var i = 0; i < sources.Length; i++)
            {
                if (alive[i])
                {
                    try
                    {
                        var track = tracks[i];
                        sources[i].Drain(pcm => track.Accept(pcm, paused));
                    }
                    catch (COMException)
                    {
                        // 设备被拔掉等：这一路之后只补静音，其余声音和画面继续录完。
                        alive[i] = false;
                    }
                }

                tracks[i].Pump(elapsed, final);
            }

            mixer.Flush(final);
        }

        try
        {
            while (!_stopRequested)
            {
                Step(final: false);
                Thread.Sleep(10);
            }

            Step(final: true);
        }
        catch (InvalidOperationException)
        {
            // 编码器已关闭：声音停在这里。
        }
    }

    private void CaptureLoop(ScreenRegionGrabber grabber, IFrameWriter writer)
    {
        var interval = TimeSpan.FromSeconds(1.0 / _options.FrameRate);
        var nextDue = TimeSpan.Zero;

        while (!_stopRequested)
        {
            if (Clock.IsPaused)
            {
                Thread.Sleep(20);
                nextDue = Clock.Elapsed;
                continue;
            }

            var now = Clock.Elapsed;
            if (now < nextDue)
            {
                Thread.Sleep(Math.Max(1, (int)(nextDue - now).TotalMilliseconds));
                continue;
            }

            var frame = grabber.Grab(_options.ShowCursor);
            if (!frame.IsEmpty)
            {
                writer.Write(frame, now);
            }

            nextDue += interval;
            if (nextDue <= now)
            {
                // 抓帧跟不上帧率：从现在重新排期，不连发补帧。
                nextDue = now + interval;
            }
        }
    }

    /// <summary>默认保存位置：视频\snapkit\snapkit 录屏 yyyyMMdd-HHmmss.mp4。</summary>
    public static string DefaultOutputPath(DateTime now)
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
        {
            videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        }

        return Path.Combine(videos, "snapkit", $"snapkit 录屏 {now:yyyyMMdd-HHmmss}.mp4");
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);
}
