using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Ta.Recording;

/// <summary>
/// 把一串 BGRA 帧编码成 H.264 MP4（snapkit V2 录屏）。
///
/// 用系统自带的 Media Foundation 编码器（WinRT <see cref="MediaTranscoder"/> +
/// <see cref="MediaStreamSource"/>），不打包 ffmpeg：安装包不变大，也没有 GPL 许可问题。
/// 编码器按需拉帧（SampleRequested），帧由调用方从任意线程 <see cref="Write"/> 推入；
/// 中间是一个有界队列，编码跟不上时丢最新帧而不是无限占内存。
/// </summary>
public sealed class Mp4FrameWriter : IAsyncDisposable
{
    /// <summary>编码器跟不上时最多缓存的帧数（1080p 约 8 MB/帧）。</summary>
    public const int MaxQueuedFrames = 12;

    /// <summary>
    /// 系统 H.264 编码器能接受的最小画面（实测宽约 150、高约 60 以下直接拒绝）。
    /// 更小的录屏区域居中放进这个尺寸的黑底里。
    /// </summary>
    public const int MinimumEncodedWidth = 160;

    /// <inheritdoc cref="MinimumEncodedWidth"/>
    public const int MinimumEncodedHeight = 96;

    /// <summary>音轨声道数（立体声）。</summary>
    public const int AudioChannels = 2;

    private readonly BlockingCollection<Frame> _frames = new(MaxQueuedFrames);

    // 音频块很小（40 ms ≈ 7.5 KB），不设上限也不丢：丢声音比丢画面明显得多。
    private readonly BlockingCollection<AudioChunk> _audio = new();
    private readonly int _frameBytes;
    private readonly int _encodedBytes;
    private IRandomAccessStream? _stream;
    private Task? _transcode;
    private TimeSpan _lastTimestamp = TimeSpan.MinValue;
    private int _written;
    private int _dropped;

    private Mp4FrameWriter(int width, int height, int frameRate)
    {
        Width = width;
        Height = height;
        EncodedWidth = Math.Max(width, MinimumEncodedWidth);
        EncodedHeight = Math.Max(height, MinimumEncodedHeight);
        FrameRate = frameRate;
        _frameBytes = width * height * 4;
        _encodedBytes = EncodedWidth * EncodedHeight * 4;
    }

    /// <summary>输入帧宽度（录屏区域）。</summary>
    public int Width { get; }

    /// <summary>输入帧高度（录屏区域）。</summary>
    public int Height { get; }

    /// <summary>视频画面宽度：区域太小时补黑边到 <see cref="MinimumEncodedWidth"/>。</summary>
    public int EncodedWidth { get; }

    /// <summary>视频画面高度：区域太小时补黑边到 <see cref="MinimumEncodedHeight"/>。</summary>
    public int EncodedHeight { get; }

    public int FrameRate { get; }

    /// <summary>已交给编码器的帧数。</summary>
    public int WrittenFrames => _written;

    /// <summary>因编码跟不上而丢弃的帧数。</summary>
    public int DroppedFrames => _dropped;

    /// <summary>
    /// 创建 MP4 文件并启动编码。尺寸必须是偶数（H.264 4:2:0 要求），见 <see cref="RecordingRegion.EvenSize"/>。
    /// </summary>
    /// <param name="audioSampleRate">
    /// 大于 0 时加一条 AAC 音轨，输入为该采样率的 16 位立体声 PCM（<see cref="WriteAudio"/>）。
    /// </param>
    public static async Task<Mp4FrameWriter> CreateAsync(
        string path, int width, int height, int frameRate, int audioSampleRate = 0)
    {
        if (width < 2 || height < 2 || width % 2 != 0 || height % 2 != 0)
        {
            throw new ArgumentException($"视频尺寸必须是不小于 2 的偶数：{width}×{height}");
        }

        var writer = new Mp4FrameWriter(width, height, frameRate);
        await writer.StartAsync(path, audioSampleRate).ConfigureAwait(false);
        return writer;
    }

    /// <summary>音轨采样率；0 表示没有音轨。</summary>
    public int AudioSampleRate { get; private set; }

    private async Task StartAsync(string path, int audioSampleRate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        var input = VideoEncodingProperties.CreateUncompressed(
            MediaEncodingSubtypes.Bgra8, (uint)EncodedWidth, (uint)EncodedHeight);
        input.FrameRate.Numerator = (uint)FrameRate;
        input.FrameRate.Denominator = 1;
        var videoDescriptor = new VideoStreamDescriptor(input);

        MediaStreamSource source;
        if (audioSampleRate > 0)
        {
            // 16 位立体声 PCM 输入，编成 AAC 128 kbps。
            AudioSampleRate = audioSampleRate;
            var audioInput = AudioEncodingProperties.CreatePcm((uint)audioSampleRate, AudioChannels, 16);
            source = new MediaStreamSource(videoDescriptor, new AudioStreamDescriptor(audioInput));
        }
        else
        {
            source = new MediaStreamSource(videoDescriptor);
        }

        source.BufferTime = TimeSpan.Zero;
        source.CanSeek = false;
        source.Starting += (_, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);
        source.SampleRequested += OnSampleRequested;

        var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
        profile.Audio = audioSampleRate > 0
            ? AudioEncodingProperties.CreateAac((uint)audioSampleRate, AudioChannels, 128_000)
            : null;
        profile.Video.Width = (uint)EncodedWidth;
        profile.Video.Height = (uint)EncodedHeight;
        profile.Video.FrameRate.Numerator = (uint)FrameRate;
        profile.Video.FrameRate.Denominator = 1;
        profile.Video.Bitrate = Bitrate(EncodedWidth, EncodedHeight, FrameRate);
        profile.Video.PixelAspectRatio.Numerator = 1;
        profile.Video.PixelAspectRatio.Denominator = 1;

        _stream = await FileRandomAccessStream.OpenAsync(
            path, FileAccessMode.ReadWrite, StorageOpenOptions.None, FileOpenDisposition.CreateAlways);

        // 先试硬件编码；个别显卡驱动对非常规尺寸拒绝时退回软件编码。
        PrepareTranscodeResult? prepared = null;
        Exception? error = null;
        foreach (var hardware in new[] { true, false })
        {
            try
            {
                var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = hardware, AlwaysReencode = true };
                prepared = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, _stream, profile);
                if (prepared.CanTranscode)
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                error = ex;
                prepared = null;
            }
        }

        if (prepared is null || !prepared.CanTranscode)
        {
            _stream.Dispose();
            throw new InvalidOperationException(
                $"系统视频编码器不可用：{prepared?.FailureReason.ToString() ?? error?.Message}", error);
        }

        _transcode = prepared.TranscodeAsync().AsTask();
    }

    /// <summary>码率：约 0.1 bit/像素/帧，夹在 1–16 Mbps（录屏画面以文字界面为主，这个量足够清晰）。</summary>
    internal static uint Bitrate(int width, int height, int frameRate) =>
        (uint)Math.Clamp((long)width * height * frameRate / 10, 1_000_000, 16_000_000);

    /// <summary>
    /// 推入一帧。<paramref name="bgra"/> 是自上而下、紧密排列的 BGRA（长度 = 宽×高×4）。
    /// 时间戳必须递增；不递增的帧直接丢弃。编码器积压时丢帧并返回 false。
    /// </summary>
    public bool Write(ReadOnlySpan<byte> bgra, TimeSpan timestamp)
    {
        if (bgra.Length != _frameBytes)
        {
            throw new ArgumentException($"帧长度 {bgra.Length} ≠ {_frameBytes}");
        }

        if (_frames.IsAddingCompleted || timestamp <= _lastTimestamp)
        {
            return false;
        }

        if (_frames.Count >= MaxQueuedFrames)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        // Media Foundation 的未压缩 RGB 默认自下而上：逐行倒序拷贝，录出来的视频才是正的。
        // 补了黑边时内容居中，边上清零（租来的数组里是旧数据）。
        var buffer = ArrayPool<byte>.Shared.Rent(_encodedBytes);
        var padded = EncodedWidth != Width || EncodedHeight != Height;
        if (padded)
        {
            Array.Clear(buffer, 0, _encodedBytes);
        }

        var stride = Width * 4;
        var encodedStride = EncodedWidth * 4;
        var offsetX = (EncodedWidth - Width) / 2 * 4;
        var offsetY = (EncodedHeight - Height) / 2;
        for (var y = 0; y < Height; y++)
        {
            var row = EncodedHeight - 1 - (offsetY + y);
            bgra.Slice(y * stride, stride).CopyTo(buffer.AsSpan(row * encodedStride + offsetX, stride));
        }
        if (!_frames.TryAdd(new Frame(buffer, timestamp)))
        {
            ArrayPool<byte>.Shared.Return(buffer);
            Interlocked.Increment(ref _dropped);
            return false;
        }

        _lastTimestamp = timestamp;
        return true;
    }

    /// <summary>推入一段 16 位立体声 PCM。时间戳 = 这段的第一个采样在录制时间轴上的位置。</summary>
    public void WriteAudio(ReadOnlySpan<byte> pcm, TimeSpan timestamp)
    {
        if (AudioSampleRate == 0 || pcm.IsEmpty || _audio.IsAddingCompleted)
        {
            return;
        }

        _audio.TryAdd(new AudioChunk(pcm.ToArray(), timestamp));
    }

    private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        // 等帧可能要很久（用户在录），不能阻塞 Media Foundation 的线程：取延期，到线程池上等。
        var request = args.Request;
        var deferral = request.GetDeferral();
        if (request.StreamDescriptor is AudioStreamDescriptor)
        {
            _ = Task.Run(() => ServeAudio(request, deferral));
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                if (_frames.TryTake(out var frame, Timeout.Infinite))
                {
                    var sample = MediaStreamSample.CreateFromBuffer(
                        frame.Pixels.AsBuffer(0, _encodedBytes), frame.Timestamp);
                    sample.Duration = TimeSpan.FromSeconds(1.0 / FrameRate);
                    sample.Processed += (_, _) => ArrayPool<byte>.Shared.Return(frame.Pixels);
                    request.Sample = sample;
                    Interlocked.Increment(ref _written);
                }
                else
                {
                    // 队列已关闭且取空：返回 null 样本表示流结束，编码器收尾写 moov。
                    request.Sample = null;
                }
            }
            catch (InvalidOperationException)
            {
                request.Sample = null;
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private void ServeAudio(MediaStreamSourceSampleRequest request, MediaStreamSourceSampleRequestDeferral deferral)
    {
        try
        {
            if (_audio.TryTake(out var chunk, Timeout.Infinite))
            {
                var sample = MediaStreamSample.CreateFromBuffer(chunk.Pcm.AsBuffer(), chunk.Timestamp);
                sample.Duration = TimeSpan.FromTicks(
                    chunk.Pcm.Length / (AudioChannels * 2) * TimeSpan.TicksPerSecond / AudioSampleRate);
                request.Sample = sample;
            }
            else
            {
                request.Sample = null;
            }
        }
        catch (InvalidOperationException)
        {
            request.Sample = null;
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>结束输入并等编码器写完文件。</summary>
    public async Task CompleteAsync()
    {
        _frames.CompleteAdding();
        _audio.CompleteAdding();
        if (_transcode is { } transcode)
        {
            await transcode.ConfigureAwait(false);
        }

        if (_stream is { } stream)
        {
            await stream.FlushAsync();
            stream.Dispose();
            _stream = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await CompleteAsync().ConfigureAwait(false);
        }
        catch
        {
            // 收尾失败（例如磁盘满）时由调用方从 CompleteAsync 拿到异常；这里只保证释放。
        }

        _frames.Dispose();
        _audio.Dispose();
    }

    private readonly record struct Frame(byte[] Pixels, TimeSpan Timestamp);

    private readonly record struct AudioChunk(byte[] Pcm, TimeSpan Timestamp);
}
