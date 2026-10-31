namespace Ta.Recording;

/// <summary>
/// 把几路同采样率的 16 位立体声音轨逐样本相加成一路（snapkit V2c：电脑声音 + 麦克风；纯逻辑，可单测）。
///
/// - 每一路都来自一个 <see cref="AudioTrackBuilder"/>，从第 0 帧起连续、与录制时钟对齐，
///   所以第 n 帧对第 n 帧直接相加即可。
/// - 只输出所有路都已到达的部分；<c>final</c> 时把剩下的全部输出，短的一路按静音补齐。
/// - 相加后超出 16 位范围的样本截断（削顶），不压低整体音量。
/// - 只有一路时原样透传。
/// </summary>
internal sealed class AudioMixer
{
    private const int BytesPerFrame = AudioCapture.BytesPerFrame;

    private readonly int _sampleRate;
    private readonly Action<byte[], int, TimeSpan> _emit;
    private readonly byte[][] _pending;
    private readonly int[] _pendingBytes;
    private byte[] _output = new byte[16 * 1024];
    private long _emittedFrames;

    /// <param name="emit">（数据, 字节数, 时间戳）。数据数组在回调返回后会被复用。</param>
    public AudioMixer(int sources, int sampleRate, Action<byte[], int, TimeSpan> emit)
    {
        if (sources < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(sources));
        }

        _sampleRate = sampleRate;
        _emit = emit;
        _pending = Enumerable.Range(0, sources).Select(_ => new byte[16 * 1024]).ToArray();
        _pendingBytes = new int[sources];
    }

    /// <summary>已输出的时长。</summary>
    public TimeSpan EmittedDuration => TimeSpan.FromTicks(_emittedFrames * TimeSpan.TicksPerSecond / _sampleRate);

    /// <summary>第 <paramref name="source"/> 路的下一段数据（紧接上一段）。</summary>
    public void Add(int source, ReadOnlySpan<byte> pcm)
    {
        var needed = _pendingBytes[source] + pcm.Length;
        if (_pending[source].Length < needed)
        {
            Array.Resize(ref _pending[source], Math.Max(needed, _pending[source].Length * 2));
        }

        pcm.CopyTo(_pending[source].AsSpan(_pendingBytes[source]));
        _pendingBytes[source] = needed;
    }

    /// <summary>输出所有路都已到达的部分；<paramref name="final"/> 时全部输出。</summary>
    public void Flush(bool final = false)
    {
        var bytes = final ? _pendingBytes.Max() : _pendingBytes.Min();
        bytes -= bytes % BytesPerFrame;
        if (bytes == 0)
        {
            return;
        }

        if (_output.Length < bytes)
        {
            _output = new byte[Math.Max(bytes, _output.Length * 2)];
        }

        for (var i = 0; i < bytes; i += 2)
        {
            var sum = 0;
            for (var s = 0; s < _pending.Length; s++)
            {
                if (i < _pendingBytes[s])
                {
                    sum += (short)(_pending[s][i] | (_pending[s][i + 1] << 8));
                }
            }

            var sample = (short)Math.Clamp(sum, short.MinValue, short.MaxValue);
            _output[i] = (byte)sample;
            _output[i + 1] = (byte)(sample >> 8);
        }

        _emit(_output, bytes, EmittedDuration);
        _emittedFrames += bytes / BytesPerFrame;

        for (var s = 0; s < _pending.Length; s++)
        {
            var used = Math.Min(bytes, _pendingBytes[s]);
            Buffer.BlockCopy(_pending[s], used, _pending[s], 0, _pendingBytes[s] - used);
            _pendingBytes[s] -= used;
        }
    }
}
