using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Ta.Recording.Tests;

/// <summary>写出来的动图用系统解码器读回来看。</summary>
public sealed class GifFrameWriterTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "snapkit-gif-" + Guid.NewGuid().ToString("N") + ".gif");

    public void Dispose() => File.Delete(_path);

    private static byte[] Frame(int w, int h, Func<int, int, int> rgb)
    {
        var data = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var c = rgb(i % w, i / w);
            (data[i * 4], data[(i * 4) + 1], data[(i * 4) + 2], data[(i * 4) + 3]) = ((byte)c, (byte)(c >> 8), (byte)(c >> 16), 255);
        }

        return data;
    }

    private async Task<BitmapDecoder> OpenAsync()
    {
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync((await File.ReadAllBytesAsync(_path)).AsBuffer());
        return await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, stream);
    }

    private static async Task<byte[]> PixelsAsync(BitmapFrame frame) =>
        (await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();

    private static async Task<int> DelayAsync(BitmapFrame frame) =>
        (ushort)(await frame.BitmapProperties.GetPropertiesAsync(["/grctlext/Delay"]))["/grctlext/Delay"].Value;

    [Fact]
    public async Task 颜色少时一个像素都不差_不变的帧并进上一帧()
    {
        var first = Frame(120, 80, (x, y) => ((x / 10 * 7) << 16) | ((y / 10 * 20) << 8) | 40);
        var second = (byte[])first.Clone();
        second[(((30 * 120) + 50) * 4) + 2] = 255;

        await using (var writer = new GifFrameWriter(_path, 120, 80))
        {
            writer.Write(first, TimeSpan.Zero);
            writer.Write(first, TimeSpan.FromMilliseconds(100));
            writer.Write(second, TimeSpan.FromMilliseconds(250));
            await writer.CompleteAsync();
            Assert.Equal(2, writer.WrittenFrames);
        }

        var gif = await OpenAsync();
        Assert.Equal(2u, gif.FrameCount);
        var frame = await gif.GetFrameAsync(0);
        Assert.Equal(first, await PixelsAsync(frame));
        Assert.Equal(25, await DelayAsync(frame));

        // 第二帧只存变了的那一个像素。
        var changed = await gif.GetFrameAsync(1);
        Assert.Equal((1u, 1u), (changed.PixelWidth, changed.PixelHeight));
        Assert.Equal(255, (await PixelsAsync(changed))[2]);
    }

    [Fact]
    public async Task 颜色很多时也接近原图()
    {
        // 够大、够碎，压缩字典会满好几次。
        var random = new Random(7);
        var source = Frame(400, 300, (x, y) => ((x * 255 / 400) << 16) | ((y * 255 / 300) << 8) | random.Next(60));

        await using (var writer = new GifFrameWriter(_path, 400, 300))
        {
            writer.Write(source, TimeSpan.Zero);
            await writer.CompleteAsync();
        }

        var pixels = await PixelsAsync(await (await OpenAsync()).GetFrameAsync(0));
        var error = source.Zip(pixels, (a, b) => Math.Abs(a - b)).Average();
        Assert.InRange(error, 0, 8);
    }

    [Fact]
    public async Task 太大的画面等比缩小()
    {
        await using (var writer = new GifFrameWriter(_path, 1920, 1080))
        {
            writer.Write(Frame(1920, 1080, (_, _) => 0x336699), TimeSpan.Zero);
            await writer.CompleteAsync();
        }

        var frame = await (await OpenAsync()).GetFrameAsync(0);
        Assert.Equal((1000u, 562u), (frame.PixelWidth, frame.PixelHeight));
        Assert.Equal(new byte[] { 0x99, 0x66, 0x33, 255 }, (await PixelsAsync(frame))[..4]);
    }
}
