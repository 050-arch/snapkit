using Ta.Core.Imaging;

namespace Ta.Core.LongCapture;

/// <summary>
/// snapkit：在原图上找“往下滚了多少像素”。
///
/// 上游的 <see cref="VerticalScrollMatcher"/> 先把画面缩到 96 像素宽再比，一行行文字都糊成
/// 差不多的灰条，行距均匀的网页、聊天记录上经常分不清滚了一行还是两行，只好判为接不上。
/// 这里直接比原图上的笔画：位移对了，笔画几乎全部重合；差一个像素都会明显变差。
/// </summary>
public static class PixelScrollMatcher
{
    private const int Bands = 8;
    private const int Blocks = 16;

    /// <summary>亮度差超过它算笔画边缘。</summary>
    private const int EdgeThreshold = 24;

    /// <summary>亮度差不超过它算重合（给压缩噪点、渐变留余量）。</summary>
    private const int SameThreshold = 16;

    /// <summary>重合的笔画至少占这么多才算接上。</summary>
    private const double MinimumScore = 0.6;

    /// <summary>别处的位移也差不多吻合（内容重复）时不猜，判为接不上。</summary>
    private const double MinimumLead = 0.12;

    /// <summary>
    /// 往下滚了多少像素：0 = 没动，null = 接不上（滚太多、往回滚、内容重复得分不清）。
    /// </summary>
    public static int? FindDownwardShift(RgbaBitmap previous, RgbaBitmap current)
    {
        if (previous.Width != current.Width || previous.Height != current.Height)
        {
            return null;
        }

        var height = previous.Height;
        var before = new Plane(previous);
        var after = new Plane(current);
        var top = Math.Max(1, height * 6 / 100);
        var bottom = height - top;

        // 固定的顶栏、侧栏、输入框在滚动前后一模一样，它们只会投“没动”的票，先排除掉。
        if (LiveCells(before, after, height) is not { } live)
        {
            return 0;
        }

        var maximum = bottom - top - Math.Max(40, height * 12 / 100);
        var candidates = new List<(int Shift, double Score)>();
        for (var shift = 0; shift <= maximum; shift++)
        {
            if (Score(before, after, live, shift, top, bottom, rowStep: 6, columnStep: 2, minimumEvidence: 40) is { } score)
            {
                candidates.Add((shift, score));
            }
        }

        var finalists = candidates
            .OrderByDescending(candidate => candidate.Score)
            .Take(12)
            .Select(candidate => (candidate.Shift, Score: Score(
                before, after, live, candidate.Shift, top, bottom, rowStep: 1, columnStep: 1, minimumEvidence: 200) ?? 0))
            .OrderByDescending(candidate => candidate.Score)
            .ToList();
        if (finalists.Count == 0 || finalists[0].Score < MinimumScore)
        {
            return null;
        }

        var best = finalists[0];
        return finalists.Any(other => Math.Abs(other.Shift - best.Shift) > 3 && other.Score > best.Score - MinimumLead)
            ? null
            : best.Shift;
    }

    /// <summary>哪些格子里的画面变了。几乎全没变（顶多光标闪了一下）时返回 null。</summary>
    private static bool[]? LiveCells(Plane before, Plane after, int height)
    {
        var edges = new int[Bands * Blocks];
        var changed = new int[Bands * Blocks];
        for (var y = 1; y < height; y++)
        {
            for (var x = 0; x < before.Columns; x++)
            {
                var i = (y * before.Columns) + x;
                if (before.Edge[i] || after.Edge[i])
                {
                    var cell = Cell(x, y, before.Columns, height);
                    edges[cell]++;
                    if (Math.Abs(before.Luma[i] - after.Luma[i]) > SameThreshold)
                    {
                        changed[cell]++;
                    }
                }
            }
        }

        if (changed.Sum() <= edges.Sum() * 0.005)
        {
            return null;
        }

        return edges.Zip(changed, (all, moved) => moved > all * 0.02).ToArray();
    }

    private static int Cell(int x, int y, int columns, int height) =>
        (y * Blocks / height * Bands) + (x * Bands / columns);

    /// <summary>这个位移下笔画重合的比例；可比的笔画太少时返回 null。</summary>
    private static double? Score(
        Plane before, Plane after, bool[] live, int shift, int top, int bottom,
        int rowStep, int columnStep, int minimumEvidence)
    {
        var columns = before.Columns;
        var height = before.Luma.Length / columns;
        var total = 0;
        var same = 0;
        for (var y = top; y < bottom - shift; y += rowStep)
        {
            var afterRow = y * columns;
            var beforeRow = (y + shift) * columns;
            var block = y * Blocks / height * Bands;
            for (var x = 0; x < columns; x += columnStep)
            {
                if ((before.Edge[beforeRow + x] || after.Edge[afterRow + x]) && live[block + (x * Bands / columns)])
                {
                    total++;
                    if (Math.Abs(before.Luma[beforeRow + x] - after.Luma[afterRow + x]) <= SameThreshold)
                    {
                        same++;
                    }
                }
            }
        }

        return total < minimumEvidence ? null : same / (double)total;
    }

    /// <summary>一帧的亮度和笔画边缘。横向隔几列取一列（约 300 列），纵向一行不落。</summary>
    private sealed class Plane
    {
        public Plane(RgbaBitmap image)
        {
            var step = Math.Max(1, image.Width / 300);
            var left = Math.Max(1, image.Width * 4 / 100);
            Columns = Math.Max(1, (image.Width - (2 * left)) / step);
            Luma = new byte[Columns * image.Height];
            Edge = new bool[Columns * image.Height];

            for (var y = 0; y < image.Height; y++)
            {
                for (var x = 0; x < Columns; x++)
                {
                    var offset = (y * image.Stride) + ((left + (x * step)) * RgbaBitmap.BytesPerPixel);
                    var i = (y * Columns) + x;
                    Luma[i] = LumaAt(image.Pixels, offset);
                    Edge[i] = Math.Abs(Luma[i] - LumaAt(image.Pixels, offset - RgbaBitmap.BytesPerPixel)) >= EdgeThreshold
                        || (y > 0 && Math.Abs(Luma[i] - Luma[i - Columns]) >= EdgeThreshold);
                }
            }
        }

        public int Columns { get; }

        public byte[] Luma { get; }

        public bool[] Edge { get; }

        private static byte LumaAt(byte[] pixels, int offset) =>
            (byte)(((54 * pixels[offset]) + (183 * pixels[offset + 1]) + (19 * pixels[offset + 2])) >> 8);
    }
}
