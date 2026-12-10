using Ta.Core.Imaging;
using Ta.Core.LongCapture;

namespace Ta.LongSession;

/// <summary>
/// 拼接引擎抽象。控制器只依赖本接口，测试可注入假实现。
/// 默认实现见 <see cref="BitmapStitchEngine"/>（基于 Ta.Core 的
/// BitmapLongCapture —— 记账已在 143 个测试中锁定）。
/// </summary>
public interface IScrollStitchEngine
{
    void Reset();

    /// <summary>追加一帧。返回 Mac 版一致的四种 disposition。</summary>
    FrameDisposition Append(
        RgbaBitmap bitmap,
        ScrollConstraint constraint = ScrollConstraint.Any,
        int minimumShift = 0);

    int OutputPixelHeight { get; }

    /// <summary>当前长图由哪些条带组成（预览用）。</summary>
    IReadOnlyList<(RgbaBitmap Frame, int SourceY, int Height)> Strips { get; }

    IReadOnlyList<RgbaBitmap> MakeImages(int maximumPixelHeight = ScrollingImageStitcher.DefaultMaximumPartPixelHeight);
}

/// <summary>
/// 基于 Ta.Core.Imaging.BitmapLongCapture 的默认实现。
/// </summary>
public sealed class BitmapStitchEngine : IScrollStitchEngine
{
    private readonly BitmapLongCapture _capture;

    public BitmapStitchEngine(VerticalScrollMatcher? matcher = null)
    {
        _capture = new BitmapLongCapture(matcher);
    }

    public ScrollingImageStitcher Stitcher => _capture.Stitcher;

    public void Reset() => _capture.Reset();

    public FrameDisposition Append(RgbaBitmap bitmap, ScrollConstraint constraint, int minimumShift)
    {
        var frame = new BitmapStitchFrame { Bitmap = bitmap };
        return _capture.Stitcher.Append(frame, constraint, minimumShift: minimumShift);
    }

    public int OutputPixelHeight => _capture.Stitcher.OutputPixelHeight;

    public IReadOnlyList<(RgbaBitmap Frame, int SourceY, int Height)> Strips => _capture.Stitcher.MakeStrips()
        .Select(strip => (((BitmapStitchFrame)strip.Frame).Bitmap, strip.SourceY, strip.Height))
        .ToList();

    public IReadOnlyList<RgbaBitmap> MakeImages(int maximumPixelHeight) =>
        _capture.ComposeParts(maximumPixelHeight);
}
