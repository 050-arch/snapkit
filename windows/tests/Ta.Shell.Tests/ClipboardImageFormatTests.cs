using System.Drawing;
using System.Drawing.Imaging;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;
using WinFormsClipboard = System.Windows.Forms.Clipboard;

namespace Ta.Shell.Tests;

/// <summary>snapkit：截图复制到剪贴板后，微信、飞书、QQ 等能直接粘贴（它们读 CF_DIB，不读 "PNG"）。</summary>
public sealed class ClipboardImageFormatTests
{
    private static byte[] SamplePng(int width, int height)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                bitmap.SetPixel(x, y, Color.FromArgb(255, x * 40 % 256, y * 60 % 256, 200));
            }
        }

        bitmap.SetPixel(0, 0, Color.Red);                   // 左上
        bitmap.SetPixel(width - 1, height - 1, Color.Blue); // 右下
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    [Fact]
    public void PNG转成24位自下而上的CF_DIB_行补齐到4字节()
    {
        const int width = 5, height = 3; // 每行 15 字节，补齐到 16
        var dib = Win32ClipboardService.BuildDib(SamplePng(width, height));

        Assert.Equal(40 + 16 * height, dib.Length);
        Assert.Equal(40, BitConverter.ToInt32(dib, 0));
        Assert.Equal(width, BitConverter.ToInt32(dib, 4));
        Assert.Equal(height, BitConverter.ToInt32(dib, 8));
        Assert.Equal(24, BitConverter.ToInt16(dib, 14));
        Assert.Equal(0, BitConverter.ToInt32(dib, 16)); // BI_RGB

        // 自下而上：第一行数据是图片最下面一行；像素按 B G R 排。
        var topLeft = 40 + (height - 1) * 16;
        Assert.Equal(new byte[] { 0, 0, 255 }, dib[topLeft..(topLeft + 3)]);
        var bottomRight = 40 + (width - 1) * 3;
        Assert.Equal(new byte[] { 255, 0, 0 }, dib[bottomRight..(bottomRight + 3)]);
    }

    [Fact]
    [Trait("Category", "Live")]
    public void 复制图片后_剪贴板里有普通程序能读出的位图()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            // 测试会占用剪贴板，跑完把原来的文字放回去。
            var previousText = WinFormsClipboard.ContainsText() ? WinFormsClipboard.GetText() : null;
            try
            {
                using var service = new Win32ClipboardService();
                service.Write(new ClipboardPayload(SamplePng(7, 4)));

                Assert.True(WinFormsClipboard.ContainsData(System.Windows.Forms.DataFormats.Dib), "剪贴板里没有 CF_DIB。");
                Assert.True(WinFormsClipboard.ContainsData("PNG"), "剪贴板里没有 PNG。");
                using var image = (Bitmap)WinFormsClipboard.GetImage()!;
                Assert.Equal(7, image.Width);
                Assert.Equal(4, image.Height);
                Assert.Equal(Color.Red.ToArgb(), image.GetPixel(0, 0).ToArgb());
                Assert.Equal(Color.Blue.ToArgb(), image.GetPixel(6, 3).ToArgb());
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                if (previousText is not null)
                {
                    WinFormsClipboard.SetText(previousText);
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw failure;
        }
    }
}
