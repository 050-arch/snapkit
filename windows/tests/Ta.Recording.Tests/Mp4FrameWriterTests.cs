using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;

namespace Ta.Recording.Tests;

/// <summary>
/// 真编码：用系统 H.264 编码器写 MP4，再用系统解码器读回，核对时长、方向和颜色通道。
/// </summary>
public sealed class Mp4FrameWriterTests : IDisposable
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

    [Fact]
    public async Task 两秒帧编码成MP4_时长方向颜色都正确()
    {
        const int width = 320, height = 240, fps = 30;
        var path = Path.Combine(_dir, "two-seconds.mp4");

        await using (var writer = await Mp4FrameWriter.CreateAsync(path, width, height, fps))
        {
            var frame = TwoBandFrame(width, height);
            for (var i = 0; i < fps * 2; i++)
            {
                // 编码器积压时 Write 会丢帧；测试里慢一点推，确保每帧都进去。
                while (!writer.Write(frame, TimeSpan.FromSeconds(i / (double)fps)))
                {
                    await Task.Delay(5);
                }
            }

            await writer.CompleteAsync();
            Assert.Equal(fps * 2, writer.WrittenFrames);
        }

        Assert.True(new FileInfo(path).Length > 1000);

        var file = await StorageFile.GetFileFromPathAsync(path);
        var clip = await MediaClip.CreateFromFileAsync(file);
        Assert.InRange(clip.OriginalDuration.TotalSeconds, 1.9, 2.1);

        var (top, bottom) = await SampleBandsAsync(clip, width, height);

        // 上半红、下半蓝：画面没有上下颠倒，且 BGRA 通道顺序对。
        Assert.True(top.R > 180 && top.B < 80, $"顶部应为红色，实际 {top}");
        Assert.True(bottom.B > 180 && bottom.R < 80, $"底部应为蓝色，实际 {bottom}");
    }

    [Fact]
    public async Task 带音轨编码_视频里有一条AAC音轨()
    {
        const int rate = 48000;
        var path = Path.Combine(_dir, "with-audio.mp4");

        await using (var writer = await Mp4FrameWriter.CreateAsync(path, 320, 240, 30, rate))
        {
            Assert.Equal(rate, writer.AudioSampleRate);
            var frame = TwoBandFrame(320, 240);

            // 440 Hz 正弦，40 ms 一块，共 1.5 秒。
            var chunkFrames = rate / 25;
            var pcm = new byte[chunkFrames * 4];
            for (var chunk = 0; chunk < 37; chunk++)
            {
                for (var i = 0; i < chunkFrames; i++)
                {
                    var t = (chunk * chunkFrames + i) / (double)rate;
                    var s = (short)(Math.Sin(2 * Math.PI * 440 * t) * 8000);
                    pcm[i * 4] = pcm[i * 4 + 2] = (byte)s;
                    pcm[i * 4 + 1] = pcm[i * 4 + 3] = (byte)(s >> 8);
                }

                writer.WriteAudio(pcm, TimeSpan.FromTicks(chunk * chunkFrames * TimeSpan.TicksPerSecond / rate));
            }

            for (var i = 0; i < 45; i++)
            {
                while (!writer.Write(frame, TimeSpan.FromSeconds(i / 30.0)))
                {
                    await Task.Delay(5);
                }
            }

            await writer.CompleteAsync();
        }

        var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(path));
        Assert.Single(clip.EmbeddedAudioTracks);
        Assert.InRange(clip.OriginalDuration.TotalSeconds, 1.4, 1.6);
    }

    [Fact]
    public async Task 奇数尺寸被拒绝()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Mp4FrameWriter.CreateAsync(Path.Combine(_dir, "odd.mp4"), 321, 240, 30));
    }

    [Theory]
    [InlineData(32, 32)]
    [InlineData(128, 128)]
    [InlineData(400, 40)]
    public async Task 小区域补黑边后照样能编码(int width, int height)
    {
        var path = Path.Combine(_dir, $"small-{width}x{height}.mp4");
        await using (var writer = await Mp4FrameWriter.CreateAsync(path, width, height, 30))
        {
            Assert.Equal(Math.Max(width, Mp4FrameWriter.MinimumEncodedWidth), writer.EncodedWidth);
            Assert.Equal(Math.Max(height, Mp4FrameWriter.MinimumEncodedHeight), writer.EncodedHeight);

            var frame = TwoBandFrame(width, height);
            for (var i = 0; i < 10; i++)
            {
                while (!writer.Write(frame, TimeSpan.FromSeconds(i / 30.0)))
                {
                    await Task.Delay(5);
                }
            }

            await writer.CompleteAsync();
        }

        var clip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(path));
        Assert.True(clip.OriginalDuration.TotalSeconds > 0.2);
    }

    [Fact]
    public async Task 时间戳不递增的帧被丢弃()
    {
        await using var writer = await Mp4FrameWriter.CreateAsync(Path.Combine(_dir, "ts.mp4"), 64, 64, 30);
        var frame = new byte[64 * 64 * 4];
        Assert.True(writer.Write(frame, TimeSpan.FromMilliseconds(100)));
        Assert.False(writer.Write(frame, TimeSpan.FromMilliseconds(100)));
        Assert.False(writer.Write(frame, TimeSpan.FromMilliseconds(50)));
    }

    private static byte[] TwoBandFrame(int width, int height)
    {
        var bgra = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var red = y < height / 2;
                bgra[i] = red ? (byte)0 : (byte)255;     // B
                bgra[i + 1] = 0;                         // G
                bgra[i + 2] = red ? (byte)255 : (byte)0; // R
                bgra[i + 3] = 255;
            }
        }

        return bgra;
    }

    private static async Task<((int R, int G, int B) Top, (int R, int G, int B) Bottom)> SampleBandsAsync(
        MediaClip clip, int width, int height)
    {
        var composition = new MediaComposition();
        composition.Clips.Add(clip);
        using var thumbnail = await composition.GetThumbnailAsync(
            TimeSpan.FromSeconds(1), width, height, VideoFramePrecision.NearestFrame);
        var decoder = await BitmapDecoder.CreateAsync(thumbnail);
        var data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var pixels = data.DetachPixelData();
        var w = (int)decoder.PixelWidth;
        var h = (int)decoder.PixelHeight;

        (int, int, int) At(int y)
        {
            var i = (y * w + w / 2) * 4;
            return (pixels[i + 2], pixels[i + 1], pixels[i]);
        }

        return (At(h / 4), At(h * 3 / 4));
    }
}
