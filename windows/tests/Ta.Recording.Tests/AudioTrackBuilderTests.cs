namespace Ta.Recording.Tests;

public sealed class AudioTrackBuilderTests
{
    private const int Rate = 48000;
    private const int FrameBytes = 4;

    private readonly List<(int Bytes, TimeSpan Timestamp, bool Silent)> _chunks = new();
    private readonly AudioTrackBuilder _track;

    public AudioTrackBuilderTests()
    {
        _track = new AudioTrackBuilder(Rate, FrameBytes, (pcm, length, ts) =>
            _chunks.Add((length, ts, pcm.AsSpan(0, length).IndexOfAnyExcept((byte)0) < 0)));
    }

    private static byte[] Tone(int milliseconds) => Enumerable.Repeat((byte)7, Rate * milliseconds / 1000 * FrameBytes).ToArray();

    private TimeSpan Total => TimeSpan.FromTicks(_chunks.Sum(c => (long)c.Bytes / FrameBytes) * TimeSpan.TicksPerSecond / Rate);

    [Fact]
    public void 连续的声音按块输出_时间戳首尾相接()
    {
        for (var ms = 10; ms <= 200; ms += 10)
        {
            _track.Accept(Tone(10), paused: false);
            _track.Pump(TimeSpan.FromMilliseconds(ms));
        }

        Assert.All(_chunks, c => Assert.False(c.Silent));
        Assert.Equal(TimeSpan.Zero, _chunks[0].Timestamp);
        for (var i = 1; i < _chunks.Count; i++)
        {
            Assert.Equal(_chunks[i - 1].Timestamp + AudioTrackBuilder.ChunkDuration, _chunks[i].Timestamp);
        }
    }

    [Fact]
    public void 没有声音时按时钟补静音()
    {
        _track.Pump(TimeSpan.FromSeconds(1));

        Assert.All(_chunks, c => Assert.True(c.Silent));
        Assert.InRange(Total.TotalMilliseconds, 960, 1000);
    }

    [Fact]
    public void 短暂的数据包间隔不补静音()
    {
        // 回环数据包之间的正常抖动（< 60 ms）不能被当成静音插进去，否则声音会断续。
        _track.Accept(Tone(100), paused: false);
        _track.Pump(TimeSpan.FromMilliseconds(150));

        Assert.All(_chunks, c => Assert.False(c.Silent));
    }

    [Fact]
    public void 静音之后的声音落在正确的时间点()
    {
        _track.Pump(TimeSpan.FromSeconds(2));       // 2 秒没有声音
        _track.Accept(Tone(200), paused: false);    // 第 2 秒开始放声音
        _track.Pump(TimeSpan.FromMilliseconds(2200), final: true);

        var firstSound = _chunks.First(c => !c.Silent);
        Assert.InRange(firstSound.Timestamp.TotalMilliseconds, 1940, 2000);
        Assert.InRange(Total.TotalMilliseconds, 2140, 2200);
    }

    [Fact]
    public void 暂停期间的声音丢弃()
    {
        _track.Accept(Tone(500), paused: true);
        _track.Pump(TimeSpan.Zero, final: true);

        Assert.Empty(_chunks);
    }

    [Fact]
    public void 收尾时补齐到录制时长并输出剩余数据()
    {
        _track.Accept(Tone(15), paused: false);
        _track.Pump(TimeSpan.FromMilliseconds(30), final: true);

        Assert.Equal(TimeSpan.FromMilliseconds(30), Total);
    }
}
