using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

/// <summary>
/// snapkit 应用图标生成器（M6）。
///
/// 图案：蓝色圆角方块 + 白色取景框四角 + 中间一个小选区 —— “框选截图”的意思。
/// 每个尺寸单独按像素网格绘制（不是从 256 缩小），小尺寸也清晰。
///
/// 用法：<c>dotnet run -c Release --project windows\tools\MakeIcon -- [输出目录]</c>（默认 windows\assets）
///
/// 输出（相对仓库根）：
///   windows/assets/app.ico          多尺寸 ICO（16/20/24/32/40/48/64/128/256，PNG 压缩条目）
///   windows/assets/snapkit-256.png  设置窗/欢迎页用的品牌图
/// </summary>
internal static class Program
{
    private static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };

    private static int Main(string[] args)
    {
        var assets = args.Length > 0
            ? args[0]
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "assets"));
        Directory.CreateDirectory(assets);

        var images = Sizes.Select(size => (size, png: Render(size))).ToList();

        // 文件名沿用 app.ico：Ta.Shell / Ta.Settings 的 ApplicationIcon 指向它。
        var icoPath = Path.Combine(assets, "app.ico");
        WriteIco(icoPath, images);
        File.WriteAllBytes(Path.Combine(assets, "snapkit-256.png"), images.Last().png);

        Console.WriteLine($"已生成 {icoPath}（{images.Count} 个尺寸）");
        return 0;
    }

    private static byte[] Render(int size)
    {
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);

            float s = size;
            var inset = Math.Max(0.5f, s * 0.03f);
            var tile = new RectangleF(inset, inset, s - inset * 2, s - inset * 2);

            using (var path = RoundedRect(tile, s * 0.22f))
            using (var fill = new LinearGradientBrush(tile, Color.FromArgb(255, 41, 151, 255), Color.FromArgb(255, 0, 102, 230), 90f))
            {
                g.FillPath(fill, path);
            }

            // 取景框四角：线宽随尺寸，小图标至少 1.5 px。
            var stroke = Math.Max(1.5f, s * 0.085f);
            var margin = s * 0.24f;
            var arm = s * 0.17f;
            float l = margin, t = margin, r = s - margin, b = s - margin;

            using (var pen = new Pen(Color.White, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(pen, new[] { new PointF(l, t + arm), new PointF(l, t), new PointF(l + arm, t) });
                g.DrawLines(pen, new[] { new PointF(r - arm, t), new PointF(r, t), new PointF(r, t + arm) });
                g.DrawLines(pen, new[] { new PointF(l, b - arm), new PointF(l, b), new PointF(l + arm, b) });
                g.DrawLines(pen, new[] { new PointF(r - arm, b), new PointF(r, b), new PointF(r, b - arm) });
            }

            // 中间的小选区（16 px 太挤，省略）。
            if (size >= 24)
            {
                var inner = s * 0.17f;
                var c = s / 2;
                using var innerFill = new SolidBrush(Color.FromArgb(235, 255, 255, 255));
                using var innerPath = RoundedRect(new RectangleF(c - inner / 2, c - inner / 2, inner, inner), inner * 0.2f);
                g.FillPath(innerFill, innerPath);
            }
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    /// <summary>ICO 文件：ICONDIR + ICONDIRENTRY[] + PNG 数据（Vista 起支持 PNG 条目）。</summary>
    private static void WriteIco(string path, IReadOnlyList<(int size, byte[] png)> images)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);

        writer.Write((ushort)0);              // reserved
        writer.Write((ushort)1);              // type = icon
        writer.Write((ushort)images.Count);

        var offset = 6 + 16 * images.Count;
        foreach (var (size, png) in images)
        {
            writer.Write((byte)(size >= 256 ? 0 : size)); // 0 表示 256
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0);            // palette
            writer.Write((byte)0);            // reserved
            writer.Write((ushort)1);          // planes
            writer.Write((ushort)32);         // bpp
            writer.Write(png.Length);
            writer.Write(offset);
            offset += png.Length;
        }

        foreach (var (_, png) in images)
        {
            writer.Write(png);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
