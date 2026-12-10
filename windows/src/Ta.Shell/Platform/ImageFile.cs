using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Ta.Core.Imaging;

namespace Ta.Shell.Platform;

/// <summary>把存下来的图片读回内存（读完即放开文件，不占着）。</summary>
public static class ImageFile
{
    public static RgbaBitmap Load(string path)
    {
        using var stream = new MemoryStream(File.ReadAllBytes(path), writable: false);
        using var source = new System.Drawing.Bitmap(stream);
        var result = new RgbaBitmap(source.Width, source.Height);
        var data = source.LockBits(
            new System.Drawing.Rectangle(0, 0, source.Width, source.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < source.Height; y++)
            {
                Marshal.Copy(data.Scan0 + (y * data.Stride), result.Pixels, y * result.Stride, result.Stride);
            }
        }
        finally
        {
            source.UnlockBits(data);
        }

        // GDI+ 是 BGRA，换成 RGBA。
        for (var i = 0; i < result.Pixels.Length; i += RgbaBitmap.BytesPerPixel)
        {
            (result.Pixels[i], result.Pixels[i + 2]) = (result.Pixels[i + 2], result.Pixels[i]);
        }

        return result;
    }
}
