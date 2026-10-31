namespace Ta.Recording;

/// <summary>
/// 把断断续续到达的回环声音整理成一条与视频同钟的连续音轨（纯逻辑，可单测）。
///
/// - 时间基准与视频相同：<see cref="RecordingClock.Elapsed"/>（不含暂停）。
/// - 暂停期间到达的声音丢弃，暂停不占音轨时长。
/// - 没有声音在播放时 WASAPI 不出数据：落后时钟超过 <see cref="SilenceGap"/> 就补静音补到时钟，
///   这样之后再出现的声音落在正确的时间点上，音画不会越录越偏。
/// - 攒够 <see cref="ChunkDuration"/> 再交给编码器，减少样本数量。
/// </summary>
internal sealed class AudioTrackBuilder
{
    /// <summary>落后时钟多久视为“这段是静音”。回环数据包间隔约 10 ms，留足余量。</summary>
    public static readonly TimeSpan SilenceGap = TimeSpan.FromMilliseconds(60);

    public static readonly TimeSpan ChunkDuration = TimeSpan.FromMilliseconds(40);

    private readonly int _sampleRate;
    private readonly int _bytesPerFrame;
    private readonly Action<byte[], int, TimeSpan> _emit;
    private byte[] _pending = new byte[16 * 1024];
    private int _pendingBytes;
    private long _emittedFrames;

    /// <param name="emit">（数据, 字节数, 时间戳）。数据数组在回调返回后会被复用，需要保留时自行拷贝。</param>
    public AudioTrackBuilder(int sampleRate, int bytesPerFrame, Action<byte[], int, TimeSpan> emit)
    {
        _sampleRate = sampleRate;
        _bytesPerFrame = bytesPerFrame;
        _emit = emit;
    }

    /// <summary>已交给编码器的时长。</summary>
    public TimeSpan EmittedDuration => FramesToTime(_emittedFrames);

    /// <summary>收到一段 PCM。暂停中直接丢弃。</summary>
    public void Accept(ReadOnlySpan<byte> pcm, bool paused)
    {
        if (paused || pcm.IsEmpty)
        {
            return;
        }

        Append(pcm);
    }

    /// <summary>按当前录制时长补静音并输出攒够的块；<paramref name="final"/> 时把剩下的全部输出。</summary>
    public void Pump(TimeSpan elapsed, bool final = false)
    {
        var expectedFrames = elapsed.Ticks * _sampleRate / TimeSpan.TicksPerSecond;
        var haveFrames = _emittedFrames + _pendingBytes / _bytesPerFrame;
        var gapFrames = SilenceGap.Ticks * _sampleRate / TimeSpan.TicksPerSecond;
        if (haveFrames < expectedFrames - gapFrames || (final && haveFrames < expectedFrames))
        {
            AppendSilence((int)(expectedFrames - haveFrames));
        }

        var chunkBytes = (int)(ChunkDuration.Ticks * _sampleRate / TimeSpan.TicksPerSecond) * _bytesPerFrame;
        while (_pendingBytes >= chunkBytes || (final && _pendingBytes > 0))
        {
            var bytes = final ? _pendingBytes : chunkBytes;
            bytes -= bytes % _bytesPerFrame;
            if (bytes == 0)
            {
                break;
            }

            _emit(_pending, bytes, FramesToTime(_emittedFrames));
            _emittedFrames += bytes / _bytesPerFrame;
            Buffer.BlockCopy(_pending, bytes, _pending, 0, _pendingBytes - bytes);
            _pendingBytes -= bytes;
        }
    }

    private void Append(ReadOnlySpan<byte> pcm)
    {
        Ensure(_pendingBytes + pcm.Length);
        pcm.CopyTo(_pending.AsSpan(_pendingBytes));
        _pendingBytes += pcm.Length;
    }

    private void AppendSilence(int frames)
    {
        var bytes = frames * _bytesPerFrame;
        Ensure(_pendingBytes + bytes);
        _pending.AsSpan(_pendingBytes, bytes).Clear();
        _pendingBytes += bytes;
    }

    private void Ensure(int capacity)
    {
        if (_pending.Length < capacity)
        {
            Array.Resize(ref _pending, Math.Max(capacity, _pending.Length * 2));
        }
    }

    private TimeSpan FramesToTime(long frames) => TimeSpan.FromTicks(frames * TimeSpan.TicksPerSecond / _sampleRate);
}
