using Ta.Core.Capture;

namespace Ta.Recording;

/// <summary>录屏区域的像素换算（纯函数，可单测）。</summary>
public static class RecordingRegion
{
    /// <summary>录屏区域的最小边长（像素）。再小的视频播放器里几乎看不见。</summary>
    public const int MinimumSide = 16;

    /// <summary>向下取偶数：H.264 4:2:0 要求宽高都是偶数。</summary>
    public static int EvenSize(int value) => value & ~1;

    /// <summary>
    /// 把选区换算成虚拟桌面上的物理像素矩形。
    /// 与冻结帧裁剪同一个比例法（<see cref="FrozenDisplayCropper"/>），混合 DPI 多屏下同样正确；
    /// 再把宽高裁成偶数。<paramref name="monitorPixels"/> 是该显示器在 Per-Monitor 感知下的物理矩形。
    /// 太小或不在屏上时返回 null。
    /// </summary>
    public static RectI? ToPhysicalPixels(CaptureSelection selection, RectI monitorPixels)
    {
        if (!FrozenDisplayCropper.TryPixelRect(selection, monitorPixels.Width, monitorPixels.Height, out var local))
        {
            return null;
        }

        var width = EvenSize(local.Width);
        var height = EvenSize(local.Height);
        if (width < MinimumSide || height < MinimumSide)
        {
            return null;
        }

        var left = monitorPixels.Left + local.Left;
        var top = monitorPixels.Top + local.Top;
        return new RectI(left, top, left + width, top + height);
    }
}
