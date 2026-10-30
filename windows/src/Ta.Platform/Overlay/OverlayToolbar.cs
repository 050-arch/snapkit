using System.Drawing;
using System.Drawing.Drawing2D;

namespace Ta.Platform.Overlay;

/// <summary>工具栏按钮的图标。全部用 GDI+ 路径绘制，不依赖图片资源与图标字体，任意 DPI 下都清晰。</summary>
public enum ToolbarIcon
{
    Annotate,
    Translate,
    ExtractText,
    AiVision,
    LongCapture,
    Beautify,
    Save,
    Pin,
    Cancel,
    Done,
}

/// <summary>
/// 工具栏按钮（snapkit M2b）。
/// </summary>
/// <param name="Icon">图标。</param>
/// <param name="Tooltip">悬停提示。</param>
/// <param name="Action">动作索引，由宿主定义并映射回动作枚举；<see cref="CancelAction"/> 表示退出截图。</param>
/// <param name="StartsGroup">是否在本按钮前画分组分隔线（对标微信：标注 | 智能 | 文件 | 取消/完成）。</param>
public sealed record ToolbarItem(ToolbarIcon Icon, string Tooltip, int Action, bool StartsGroup = false)
{
    /// <summary>覆盖层本地处理的“取消”，不回传给宿主。</summary>
    public const int CancelAction = -1;
}

/// <summary>工具栏布局结果（覆盖层客户区坐标）。</summary>
public sealed record ToolbarLayout(PixelRect Bounds, IReadOnlyList<PixelRect> Buttons, IReadOnlyList<int> SeparatorXs, bool IsAbove)
{
    public const int ButtonSize = 32;
    public const int Gap = 2;
    public const int Padding = 4;
    public const int GroupSpacing = 9;
    public const int Margin = 8;

    public static int Height => ButtonSize + Padding * 2;

    /// <summary>
    /// 计算工具栏位置。对标微信：右对齐选区右下角；下方放不下时翻到选区上方，
    /// 上方也放不下（选区几乎占满屏）时放进选区内底部。水平方向始终在屏幕内。
    /// </summary>
    public static ToolbarLayout Compute(IReadOnlyList<ToolbarItem> items, PixelRect selection, int screenWidth, int screenHeight)
    {
        var width = Padding * 2;
        for (var i = 0; i < items.Count; i++)
        {
            width += ButtonSize;
            if (i > 0)
            {
                width += items[i].StartsGroup ? GroupSpacing : Gap;
            }
        }

        var x = Math.Clamp(selection.Right - width, 4, Math.Max(4, screenWidth - width - 4));

        var isAbove = false;
        var y = selection.Bottom + Margin;
        if (y + Height > screenHeight)
        {
            y = selection.Top - Margin - Height;
            isAbove = true;
        }

        if (y < 0)
        {
            y = Math.Max(4, selection.Bottom - Margin - Height);
            isAbove = false;
        }

        var buttons = new List<PixelRect>(items.Count);
        var separators = new List<int>();
        var cursor = x + Padding;
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                if (items[i].StartsGroup)
                {
                    separators.Add(cursor + GroupSpacing / 2);
                    cursor += GroupSpacing;
                }
                else
                {
                    cursor += Gap;
                }
            }

            buttons.Add(new PixelRect(cursor, y + Padding, cursor + ButtonSize, y + Padding + ButtonSize));
            cursor += ButtonSize;
        }

        return new ToolbarLayout(new PixelRect(x, y, x + width, y + Height), buttons, separators, isAbove);
    }

    public int HitTest(int x, int y)
    {
        for (var i = 0; i < Buttons.Count; i++)
        {
            if (Buttons[i].Contains(x, y))
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>工具栏绘制：浅色圆角底（对标微信），深灰线性图标，悬停浅灰底 + 提示文字。</summary>
internal static class ToolbarPainter
{
    private static readonly Color Background = Color.FromArgb(250, 250, 250, 250);
    private static readonly Color Border = Color.FromArgb(255, 214, 214, 214);
    private static readonly Color Hover = Color.FromArgb(255, 230, 230, 230);
    private static readonly Color IconColor = Color.FromArgb(255, 51, 51, 51);
    private static readonly Color CancelColor = Color.FromArgb(255, 230, 60, 50);
    private static readonly Color DoneColor = Color.FromArgb(255, 7, 193, 96);

    private static readonly Font GlyphFont = new("Microsoft YaHei", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
    private static readonly Font GlyphBoldFont = new("Microsoft YaHei", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
    private static readonly Font TooltipFont = new("Microsoft YaHei", 9f, FontStyle.Regular, GraphicsUnit.Point);

    public static void Draw(Graphics g, ToolbarLayout layout, IReadOnlyList<ToolbarItem> items, int hover, int screenWidth)
    {
        var b = layout.Bounds;
        using (var path = RoundedRect(new RectangleF(b.Left, b.Top, b.Width, b.Height), 6))
        using (var fill = new SolidBrush(Background))
        using (var border = new Pen(Border, 1))
        {
            g.FillPath(fill, path);
            g.DrawPath(border, path);
        }

        using (var separator = new Pen(Border, 1))
        {
            foreach (var sx in layout.SeparatorXs)
            {
                g.DrawLine(separator, sx, b.Top + 10, sx, b.Bottom - 10);
            }
        }

        for (var i = 0; i < items.Count; i++)
        {
            var r = layout.Buttons[i];
            if (i == hover)
            {
                using var hoverPath = RoundedRect(new RectangleF(r.Left, r.Top, r.Width, r.Height), 4);
                using var hoverFill = new SolidBrush(Hover);
                g.FillPath(hoverFill, hoverPath);
            }

            // 图标在 20×20 的格子里绘制，居中于按钮。
            var box = new RectangleF(r.Left + (r.Width - 20) / 2f, r.Top + (r.Height - 20) / 2f, 20, 20);
            DrawIcon(g, items[i].Icon, box);
        }

        if (hover >= 0 && hover < items.Count)
        {
            DrawTooltip(g, layout, layout.Buttons[hover], items[hover].Tooltip, screenWidth);
        }
    }

    private static void DrawTooltip(Graphics g, ToolbarLayout layout, PixelRect button, string text, int screenWidth)
    {
        var size = g.MeasureString(text, TooltipFont);
        var width = (int)Math.Ceiling(size.Width) + 10;
        var height = (int)Math.Ceiling(size.Height) + 4;

        var x = Math.Clamp(button.Left + button.Width / 2 - width / 2, 2, Math.Max(2, screenWidth - width - 2));

        // 工具栏在选区下方时提示放在工具栏下方，反之放在上方，避免盖住选区。
        var y = layout.IsAbove ? layout.Bounds.Top - height - 4 : layout.Bounds.Bottom + 4;

        using var path = RoundedRect(new RectangleF(x, y, width, height), 3);
        using var fill = new SolidBrush(Color.FromArgb(230, 40, 40, 40));
        g.FillPath(fill, path);
        g.DrawString(text, TooltipFont, Brushes.White, x + 5, y + 2);
    }

    private static void DrawIcon(Graphics g, ToolbarIcon icon, RectangleF box)
    {
        var color = icon switch
        {
            ToolbarIcon.Cancel => CancelColor,
            ToolbarIcon.Done => DoneColor,
            _ => IconColor,
        };

        using var pen = new Pen(color, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(color);
        float x = box.X, y = box.Y;

        PointF P(float px, float py) => new(x + px, y + py);

        switch (icon)
        {
            case ToolbarIcon.Annotate:
                // 铅笔：斜向笔杆 + 笔尖 + 笔尾分隔线
                g.DrawPolygon(pen, new[] { P(13.5f, 3.5f), P(16.5f, 6.5f), P(7f, 16f), P(3.5f, 16.5f), P(4f, 13f) });
                g.DrawLine(pen, P(11.5f, 5.5f), P(14.5f, 8.5f));
                break;

            case ToolbarIcon.Translate:
                DrawCenteredText(g, "译", GlyphFont, brush, box);
                break;

            case ToolbarIcon.ExtractText:
                // 四角取景框 + 中间 “T”
                DrawCornerBrackets(g, pen, box);
                g.DrawLine(pen, P(6.5f, 6.5f), P(13.5f, 6.5f));
                g.DrawLine(pen, P(10f, 6.5f), P(10f, 14f));
                break;

            case ToolbarIcon.AiVision:
                DrawCornerBrackets(g, pen, box);
                DrawCenteredText(g, "AI", GlyphBoldFont, brush, box);
                break;

            case ToolbarIcon.LongCapture:
                // 竖长纸张 + 向下箭头
                g.DrawRectangle(pen, x + 5, y + 2, 10, 16);
                g.DrawLine(pen, P(10, 6), P(10, 14));
                g.DrawLines(pen, new[] { P(7, 11), P(10, 14), P(13, 11) });
                break;

            case ToolbarIcon.Beautify:
                // 魔法棒 + 两颗星
                g.DrawLine(pen, P(3.5f, 16.5f), P(12.5f, 7.5f));
                DrawSparkle(g, pen, x + 15, y + 5, 3);
                DrawSparkle(g, pen, x + 7, y + 4, 2);
                break;

            case ToolbarIcon.Save:
                // 下载：向下箭头 + 托盘
                g.DrawLine(pen, P(10, 3), P(10, 12));
                g.DrawLines(pen, new[] { P(6, 8.5f), P(10, 12.5f), P(14, 8.5f) });
                g.DrawLines(pen, new[] { P(3.5f, 12), P(3.5f, 16.5f), P(16.5f, 16.5f), P(16.5f, 12) });
                break;

            case ToolbarIcon.Pin:
                // 图钉：钉帽 + 钉身 + 针
                g.DrawLine(pen, P(7, 3.5f), P(13, 3.5f));
                g.DrawPolygon(pen, new[] { P(8, 3.5f), P(8, 9), P(5.5f, 12), P(14.5f, 12), P(12, 9), P(12, 3.5f) });
                g.DrawLine(pen, P(10, 12), P(10, 17));
                break;

            case ToolbarIcon.Cancel:
                using (var thick = new Pen(color, 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(thick, P(5, 5), P(15, 15));
                    g.DrawLine(thick, P(15, 5), P(5, 15));
                }

                break;

            case ToolbarIcon.Done:
                using (var thick = new Pen(color, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    g.DrawLines(thick, new[] { P(3.5f, 10.5f), P(8, 15), P(16.5f, 5.5f) });
                }

                break;
        }
    }

    private static void DrawCornerBrackets(Graphics g, Pen pen, RectangleF box)
    {
        float l = box.X + 2.5f, t = box.Y + 2.5f, r = box.Right - 2.5f, b = box.Bottom - 2.5f, k = 4;
        g.DrawLines(pen, new[] { new PointF(l, t + k), new PointF(l, t), new PointF(l + k, t) });
        g.DrawLines(pen, new[] { new PointF(r - k, t), new PointF(r, t), new PointF(r, t + k) });
        g.DrawLines(pen, new[] { new PointF(l, b - k), new PointF(l, b), new PointF(l + k, b) });
        g.DrawLines(pen, new[] { new PointF(r - k, b), new PointF(r, b), new PointF(r, b - k) });
    }

    private static void DrawSparkle(Graphics g, Pen pen, float cx, float cy, float radius)
    {
        g.DrawLine(pen, cx - radius, cy, cx + radius, cy);
        g.DrawLine(pen, cx, cy - radius, cx, cy + radius);
    }

    private static void DrawCenteredText(Graphics g, string text, Font font, Brush brush, RectangleF box)
    {
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap,
        };
        g.DrawString(text, font, brush, box, format);
    }

    internal static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var diameter = radius * 2;
        if (diameter <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
