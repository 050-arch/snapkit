namespace Ta.Recording.Tests;

/// <summary>snapkit V2c：电脑声音 + 麦克风逐样本混音。</summary>
public sealed class AudioMixerTests
{
    private const int Rate = 48000;

    private readonly List<(short[] Samples, TimeSpan Timestamp)> _emitted = new();

    private AudioMixer Create(int sources) =>
        new(sources, Rate, (data, length, timestamp) => _emitted.Add((ToSamples(data.AsSpan(0, length)), timestamp)));

    [Fact]
    public void 两路逐样本相加()
    {
        var mixer = Create(2);
        mixer.Add(0, Pcm(100, -200, 300, -400));
        mixer.Add(1, Pcm(10, 20, 30, 40));

        mixer.Flush();

        var (samples, timestamp) = Assert.Single(_emitted);
        Assert.Equal(new short[] { 110, -180, 330, -360 }, samples);
        Assert.Equal(TimeSpan.Zero, timestamp);
    }

    [Fact]
    public void 只输出两路都到了的部分_其余留到下次()
    {
        var mixer = Create(2);
        mixer.Add(0, Pcm(1, 1, 2, 2, 3, 3));
        mixer.Add(1, Pcm(10, 10));

        mixer.Flush();
        Assert.Equal(new short[] { 11, 11 }, Assert.Single(_emitted).Samples);

        mixer.Add(1, Pcm(20, 20, 30, 30));
        mixer.Flush();

        Assert.Equal(2, _emitted.Count);
        Assert.Equal(new short[] { 22, 22, 33, 33 }, _emitted[1].Samples);
        Assert.Equal(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / Rate), _emitted[1].Timestamp);
    }

    [Fact]
    public void 一路没到时不输出()
    {
        var mixer = Create(2);
        mixer.Add(0, Pcm(1, 1));

        mixer.Flush();

        Assert.Empty(_emitted);
    }

    [Fact]
    public void 结束时短的一路按静音补齐()
    {
        var mixer = Create(2);
        mixer.Add(0, Pcm(1, 1, 2, 2));
        mixer.Add(1, Pcm(10, 10));

        mixer.Flush(final: true);

        Assert.Equal(new short[] { 11, 11, 2, 2 }, Assert.Single(_emitted).Samples);
        Assert.Equal(TimeSpan.FromTicks(2 * TimeSpan.TicksPerSecond / Rate), mixer.EmittedDuration);
    }

    [Fact]
    public void 超出范围的样本削顶()
    {
        var mixer = Create(2);
        mixer.Add(0, Pcm(30000, -30000));
        mixer.Add(1, Pcm(10000, -10000));

        mixer.Flush();

        Assert.Equal(new short[] { short.MaxValue, short.MinValue }, Assert.Single(_emitted).Samples);
    }

    [Fact]
    public void 只有一路时原样透传()
    {
        var mixer = Create(1);
        mixer.Add(0, Pcm(5, -5, 7, -7));

        mixer.Flush();

        Assert.Equal(new short[] { 5, -5, 7, -7 }, Assert.Single(_emitted).Samples);
    }

    [Fact]
    public void 大块数据也能混()
    {
        var mixer = Create(2);
        var frames = Rate; // 1 秒，远超初始缓冲
        var a = new short[frames * 2];
        var b = new short[frames * 2];
        Array.Fill(a, (short)1000);
        Array.Fill(b, (short)-300);

        mixer.Add(0, Pcm(a));
        mixer.Add(1, Pcm(b));
        mixer.Flush();

        var samples = Assert.Single(_emitted).Samples;
        Assert.Equal(frames * 2, samples.Length);
        Assert.All(samples, s => Assert.Equal(700, s));
        Assert.Equal(TimeSpan.FromSeconds(1), mixer.EmittedDuration);
    }

    private static byte[] Pcm(params short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            bytes[i * 2] = (byte)samples[i];
            bytes[i * 2 + 1] = (byte)(samples[i] >> 8);
        }

        return bytes;
    }

    private static short[] ToSamples(ReadOnlySpan<byte> bytes)
    {
        var samples = new short[bytes.Length / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(bytes[i * 2] | (bytes[i * 2 + 1] << 8));
        }

        return samples;
    }
}
