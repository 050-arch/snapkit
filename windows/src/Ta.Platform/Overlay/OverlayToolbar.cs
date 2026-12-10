using System.Drawing;
using System.Drawing.Drawing2D;

namespace Ta.Platform.Overlay;

/// <summary>工具栏按钮的图标。全部用 GDI+ 路径绘制，不依赖图片资源与图标字体，任意 DPI 下都清晰。</summary>
public enum ToolbarIcon
{
    Annotate,
    Rectangle,
    Ellipse,
    Arrow,
    Pen,
    Highlighter,
    Mosaic,
    MosaicBox,
    Blur,
    Text,
    Number,
    Magnify,
    Eraser,
    Crop,
    Emoji,
    Undo,
    Redo,
    Translate,
    ExtractText,
    AiVision,
    FullScreen,
    LongCapture,
    Record,
    Gif,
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
/// <param name="Tool">非 null 时这是一个标注工具开关（snapkit M3a），点击只切换工具，不结束截图。</param>
/// <param name="WholeScreen">不管选区多大，对整个屏幕执行动作。</param>
public sealed record ToolbarItem(
    ToolbarIcon Icon,
    string Tooltip,
    int Action,
    bool StartsGroup = false,
    AnnotationTool? Tool = null,
    bool WholeScreen = false)
{
    /// <summary>覆盖层本地处理的“取消”，不回传给宿主。</summary>
    public const int CancelAction = -1;

    /// <summary>覆盖层本地处理的“撤销上一个标注”。</summary>
    public const int UndoAction = -2;

    /// <summary>标注工具按钮的动作占位（实际由 <see cref="Tool"/> 决定）。</summary>
    public const int ToolAction = -3;

    public static ToolbarItem ForTool(AnnotationTool tool, ToolbarIcon icon, string tooltip, bool startsGroup = false) =>
        new(icon, tooltip, ToolAction, startsGroup, tool);
}

/// <summary>
/// 标注工具的二级栏（snapkit M3a）：粗细 + 调色板（马赛克是粗细 + 力度）。
/// 放在工具栏外侧（工具栏在选区下方时放在其下方，反之放在上方），左对齐当前工具按钮。
/// </summary>
public sealed record OptionsBarLayout(
    PixelRect Bounds,
    IReadOnlyList<PixelRect> Sizes,
    IReadOnlyList<PixelRect> Colors,
    IReadOnlyDictionary<OptionsPart, PixelRect> Parts)
{
    /// <summary>文字工具在色块前面的按钮：字体、字号、加粗、底色（U5）。</summary>
    private static readonly (OptionsPart Part, int Width)[] TextParts =
    {
        (OptionsPart.Font, 116), (OptionsPart.Smaller, Cell), (OptionsPart.Size, 34), (OptionsPart.Larger, Cell),
        (OptionsPart.Bold, Cell), (OptionsPart.Plate, Cell),
    };

    public const int Cell = 26;
    public const int Padding = 4;
    public const int SectionSpacing = 9;
    public const int Margin = 4;

    public static int Height => Cell + Padding * 2;

    public static OptionsBarLayout Compute(
        ToolbarLayout toolbar,
        PixelRect anchorButton,
        int colorCount,
        int screenWidth,
        int screenHeight,
        AnnotationTool tool)
    {
        var isText = tool == AnnotationTool.Text;
        var moreColors = colorCount > 0 && tool is not (AnnotationTool.Emoji or AnnotationTool.Mosaic);
        var width = Padding * 2
                    + (isText ? TextParts.Sum(part => part.Width) : AnnotationSession.SizeCount(tool) * Cell)
                    + (colorCount > 0 ? SectionSpacing + colorCount * Cell : 0)
                    + (moreColors ? Cell : 0);

        var x = Math.Clamp(anchorButton.Left - Padding, 4, Math.Max(4, screenWidth - width - 4));
        var y = toolbar.IsAbove
            ? toolbar.Bounds.Top - Margin - Height
            : toolbar.Bounds.Bottom + Margin;

        // 外侧放不下时贴到工具栏另一侧（例如工具栏已贴屏幕底边）。
        if (y < 0 || y + Height > screenHeight)
        {
            y = toolbar.IsAbove ? toolbar.Bounds.Bottom + Margin : toolbar.Bounds.Top - Margin - Height;
        }

        var cursor = x + Padding;
        var top = y + Padding;
        var parts = new Dictionary<OptionsPart, PixelRect>();

        void Place(OptionsPart part, int partWidth)
        {
            parts[part] = new PixelRect(cursor, top, cursor + partWidth, top + Cell);
            cursor += partWidth;
        }

        if (isText)
        {
            foreach (var (part, partWidth) in TextParts)
            {
                Place(part, partWidth);
            }
        }

        var sizes = new List<PixelRect>();
        for (var i = 0; !isText && i < AnnotationSession.SizeCount(tool); i++)
        {
            sizes.Add(new PixelRect(cursor, top, cursor + Cell, top + Cell));
            cursor += Cell;
        }

        var colors = new List<PixelRect>();
        if (colorCount > 0)
        {
            cursor += SectionSpacing;
            for (var i = 0; i < colorCount; i++)
            {
                colors.Add(new PixelRect(cursor, top, cursor + Cell, top + Cell));
                cursor += Cell;
            }
        }

        if (moreColors)
        {
            Place(OptionsPart.MoreColors, Cell);
        }

        return new OptionsBarLayout(new PixelRect(x, y, x + width, y + Height), sizes, colors, parts);
    }

    public bool Contains(int x, int y) => Bounds.Contains(x, y);

    public int HitSize(int x, int y) => Sizes.ToList().FindIndex(r => r.Contains(x, y));

    public int HitColor(int x, int y) => Colors.ToList().FindIndex(r => r.Contains(x, y));

    public OptionsPart? HitPart(int x, int y)
    {
        foreach (var (part, rect) in Parts)
        {
            if (rect.Contains(x, y))
            {
                return part;
            }
        }

        return null;
    }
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
    private static readonly Color RecordColor = Color.FromArgb(255, 230, 60, 50);

    private static readonly Font GlyphFont = new("Microsoft YaHei", 10.5f, FontStyle.Regular, GraphicsUnit.Point);
    private static readonly Font GlyphBoldFont = new("Microsoft YaHei", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
    private static readonly Font TooltipFont = new("Microsoft YaHei", 9f, FontStyle.Regular, GraphicsUnit.Point);

    private static readonly Color Active = Color.FromArgb(255, 214, 234, 255);
    private static readonly Color Disabled = Color.FromArgb(255, 190, 190, 190);

    /// <param name="activeTool">当前选中的标注工具，对应按钮画成按下状态。</param>
    /// <param name="canUndo">撤销按钮是否可用（不可用时画成灰色）。</param>
    public static void Draw(
        Graphics g,
        ToolbarLayout layout,
        IReadOnlyList<ToolbarItem> items,
        int hover,
        int screenWidth,
        AnnotationTool? activeTool = null,
        bool canUndo = false)
    {
        DrawButtons(g, layout, items, hover,
            item => item.Tool is { } tool && tool == activeTool,
            item => item.Action != ToolbarItem.UndoAction || canUndo);

        if (hover >= 0 && hover < items.Count)
        {
            DrawTooltip(g, layout, layout.Buttons[hover], items[hover].Tooltip, screenWidth);
        }
    }

    /// <summary>底板和一排图标按钮，不带提示文字。</summary>
    public static void DrawButtons(
        Graphics g,
        ToolbarLayout layout,
        IReadOnlyList<ToolbarItem> items,
        int hover,
        Func<ToolbarItem, bool> isPressed,
        Func<ToolbarItem, bool> isEnabled)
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
            var item = items[i];
            var enabled = isEnabled(item);
            var pressed = isPressed(item);

            if (pressed || (i == hover && enabled))
            {
                using var hoverPath = RoundedRect(new RectangleF(r.Left, r.Top, r.Width, r.Height), 4);
                using var hoverFill = new SolidBrush(pressed ? Active : Hover);
                g.FillPath(hoverFill, hoverPath);
            }

            // 图标在 20×20 的格子里绘制，居中于按钮。
            var box = new RectangleF(r.Left + (r.Width - 20) / 2f, r.Top + (r.Height - 20) / 2f, 20, 20);
            DrawIcon(g, item.Icon, box, enabled ? null : Disabled);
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

    /// <summary>
    /// 标注工具的二级栏：三档粗细（实心圆点大小递增）+ 调色板（选中的色块带外圈）。
    /// </summary>
    public static void DrawOptions(
        Graphics g, OptionsBarLayout layout, AnnotationSession session, int hoverSize, int hoverColor,
        OptionsPart? hoverPart, OptionsPart? openPart)
    {
        var b = layout.Bounds;
        using (var path = RoundedRect(new RectangleF(b.Left, b.Top, b.Width, b.Height), 6))
        using (var fill = new SolidBrush(Background))
        using (var border = new Pen(Border, 1))
        {
            g.FillPath(fill, path);
            g.DrawPath(border, path);
        }

        var swatch = session.ActiveTool is AnnotationTool.Mosaic or AnnotationTool.Emoji ? IconColor : ToColor(session.Color);
        for (var i = 0; i < layout.Sizes.Count; i++)
        {
            var r = layout.Sizes[i];
            if (i == session.SizeLevel || i == hoverSize)
            {
                using var cell = RoundedRect(new RectangleF(r.Left + 1, r.Top + 1, r.Width - 2, r.Height - 2), 4);
                using var cellFill = new SolidBrush(i == session.SizeLevel ? Active : Hover);
                g.FillPath(cellFill, cell);
            }

            // 档数多时（马赛克）圆点长得慢一点，最大的也不出格。
            var diameter = 4 + i * (layout.Sizes.Count > 4 ? 3f : 4f);
            // 白色圆点在浅色底上看不见，改用图标色。
            using var dot = new SolidBrush(swatch.ToArgb() == Color.White.ToArgb() ? IconColor : swatch);
            g.FillEllipse(dot, r.Left + (r.Width - diameter) / 2f, r.Top + (r.Height - diameter) / 2f, diameter, diameter);
        }

        foreach (var (part, rect) in layout.Parts)
        {
            DrawPart(g, part, rect, session, part == hoverPart, part == openPart);
        }

        if (layout.Colors.Count > 0)
        {
            using var separator = new Pen(Border, 1);
            var sx = layout.Colors[0].Left - OptionsBarLayout.SectionSpacing / 2;
            g.DrawLine(separator, sx, b.Top + 8, sx, b.Bottom - 8);
        }

        if (session.ActiveTool == AnnotationTool.Emoji)
        {
            DrawEmojiChoices(g, layout, session, hoverColor);
            return;
        }

        if (session.ActiveTool == AnnotationTool.Mosaic)
        {
            DrawMosaicStrengths(g, layout, session, hoverColor);
            return;
        }

        for (var i = 0; i < layout.Colors.Count; i++)
        {
            var r = layout.Colors[i];
            var color = ToColor(AnnotationSession.Palette[i]);
            const float size = 16;
            var left = r.Left + (r.Width - size) / 2f;
            var top = r.Top + (r.Height - size) / 2f;

            using (var fill = new SolidBrush(color))
            {
                g.FillRectangle(fill, left, top, size, size);
            }

            using (var edge = new Pen(Border, 1))
            {
                g.DrawRectangle(edge, left, top, size, size);
            }

            if (i == session.ColorIndex || i == hoverColor)
            {
                using var ring = new Pen(i == session.ColorIndex ? Color.FromArgb(255, 0, 122, 255) : Border, 2);
                g.DrawRectangle(ring, left - 3, top - 3, size + 6, size + 6);
            }
        }
    }

    internal static readonly string[] MosaicTips = { "轻", "中", "强", "最强" };

    /// <summary>马赛克的四档力度：格子越来越大，最后一档是一整块。</summary>
    private static void DrawMosaicStrengths(Graphics g, OptionsBarLayout layout, AnnotationSession session, int hover)
    {
        int[] cells = { 4, 3, 2, 1 };
        for (var i = 0; i < layout.Colors.Count; i++)
        {
            var r = layout.Colors[i];
            if (i == session.MosaicStrength || i == hover)
            {
                using var cell = RoundedRect(new RectangleF(r.Left + 1, r.Top + 1, r.Width - 2, r.Height - 2), 4);
                using var cellFill = new SolidBrush(i == session.MosaicStrength ? Active : Hover);
                g.FillPath(cellFill, cell);
            }

            const int size = 16;
            var left = r.Left + (r.Width - size) / 2f;
            var top = r.Top + (r.Height - size) / 2f;
            var n = cells[i];
            var step = size / (float)n;
            using var light = new SolidBrush(Color.FromArgb(255, 190, 190, 190));
            using var dark = new SolidBrush(IconColor);
            for (var k = 0; k < n * n; k++)
            {
                g.FillRectangle((k % n + k / n) % 2 == 0 ? dark : light, left + k % n * step, top + k / n * step, step, step);
            }
        }

        if (hover >= 0 && hover < layout.Colors.Count)
        {
            var r = layout.Colors[hover];
            var size = g.MeasureString(MosaicTips[hover], TooltipFont);
            var box = new RectangleF((r.Left + r.Right - size.Width) / 2f - 5, r.Bottom + Padding + 4, size.Width + 10, size.Height + 4);
            using var path = RoundedRect(box, 3);
            using var fill = new SolidBrush(Color.FromArgb(230, 40, 40, 40));
            using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.FillPath(fill, path);
            g.DrawString(MosaicTips[hover], TooltipFont, Brushes.White, box, center);
        }
    }

    /// <summary>二级栏上的一个按钮（U5）。</summary>
    private static void DrawPart(Graphics g, OptionsPart part, PixelRect rect, AnnotationSession session, bool hover, bool open)
    {
        var r = new RectangleF(rect.Left, rect.Top, rect.Width, rect.Height);
        var on = open || (part == OptionsPart.Bold && session.TextBold) || (part == OptionsPart.Plate && session.TextPlate);
        if (on || hover)
        {
            using var path = RoundedRect(new RectangleF(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2), 4);
            using var fill = new SolidBrush(on ? Active : Hover);
            g.FillPath(fill, path);
        }

        using var ink = new SolidBrush(IconColor);
        using var line = new Pen(IconColor, 1.5f);
        using var center = new StringFormat(StringFormatFlags.NoWrap)
        {
            Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
        };
        var cx = r.X + r.Width / 2;
        var cy = r.Y + r.Height / 2;

        switch (part)
        {
            case OptionsPart.Font:
            {
                using var left = new StringFormat(StringFormatFlags.NoWrap)
                {
                    LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter,
                };
                g.DrawString(OptionsMenu.LabelOf(session.TextFace), TooltipFont, ink,
                    new RectangleF(r.X + 6, r.Y, r.Width - 24, r.Height), left);
                g.DrawLines(line, new[] { new PointF(r.Right - 15, cy - 2), new PointF(r.Right - 11, cy + 2), new PointF(r.Right - 7, cy - 2) });
                break;
            }

            case OptionsPart.Size:
                g.DrawString(session.FontSize.ToString("0"), TooltipFont, ink, r, center);
                break;

            case OptionsPart.Smaller:
            case OptionsPart.Larger:
                g.DrawLine(line, cx - 5, cy, cx + 5, cy);
                if (part == OptionsPart.Larger)
                {
                    g.DrawLine(line, cx, cy - 5, cx, cy + 5);
                }

                break;

            case OptionsPart.Bold:
            {
                using var bold = new Font("Arial", 15, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("B", bold, ink, new RectangleF(r.X, r.Y + 1, r.Width, r.Height), center);
                break;
            }

            case OptionsPart.Plate:
            {
                using var plate = RoundedRect(new RectangleF(cx - 8, cy - 8, 16, 16), 3);
                using var letter = new Font("Arial", 12, FontStyle.Bold, GraphicsUnit.Pixel);
                g.FillPath(ink, plate);
                g.DrawString("A", letter, Brushes.White, new RectangleF(cx - 8, cy - 7, 16, 16), center);
                break;
            }

            case OptionsPart.MoreColors:
            {
                // 自己挑的颜色就显示它；否则一个彩色小方块。
                var square = new RectangleF(cx - 8, cy - 8, 16, 16);
                if (session.ColorIndex < 0)
                {
                    using var custom = new SolidBrush(ToColor(session.Color));
                    using var ring = new Pen(Color.FromArgb(255, 0, 122, 255), 2);
                    g.FillRectangle(custom, square);
                    g.DrawRectangle(ring, square.X - 3, square.Y - 3, square.Width + 6, square.Height + 6);
                    break;
                }

                Color[] wheel = { Color.Crimson, Color.Orange, Color.Gold, Color.MediumSeaGreen, Color.DodgerBlue, Color.MediumPurple };
                for (var i = 0; i < wheel.Length; i++)
                {
                    using var slice = new SolidBrush(wheel[i]);
                    g.FillPie(slice, square.X, square.Y, square.Width, square.Height, i * 60 - 90, 61);
                }

                break;
            }
        }

        if (hover && !open)
        {
            var tip = TipOf(part);
            var size = g.MeasureString(tip, TooltipFont);
            var box = new RectangleF(cx - size.Width / 2 - 5, r.Bottom + Padding + 4, size.Width + 10, size.Height + 4);
            using var path = RoundedRect(box, 3);
            using var dark = new SolidBrush(Color.FromArgb(230, 40, 40, 40));
            g.FillPath(dark, path);
            g.DrawString(tip, TooltipFont, Brushes.White, box, center);
        }
    }

    internal static string TipOf(OptionsPart part) => part switch
    {
        OptionsPart.Font => "字体",
        OptionsPart.Smaller => "小一点",
        OptionsPart.Size => "字号",
        OptionsPart.Larger => "大一点",
        OptionsPart.Bold => "加粗",
        OptionsPart.Plate => "垫一块底色，字更清楚",
        _ => "更多颜色",
    };

    private const int Padding = OptionsBarLayout.Padding;

    /// <summary>表情工具的二级栏：彩色 emoji 选择（snapkit M3c），选中项带蓝色底。</summary>
    private static void DrawEmojiChoices(Graphics g, OptionsBarLayout layout, AnnotationSession session, int hover)
    {
        const int size = 20;
        for (var i = 0; i < layout.Colors.Count; i++)
        {
            var r = layout.Colors[i];
            if (i == session.EmojiIndex || i == hover)
            {
                using var cell = RoundedRect(new RectangleF(r.Left + 1, r.Top + 1, r.Width - 2, r.Height - 2), 4);
                using var cellFill = new SolidBrush(i == session.EmojiIndex ? Active : Hover);
                g.FillPath(cellFill, cell);
            }

            if (EmojiImage(AnnotationSession.EmojiPalette[i], size) is { } image)
            {
                g.DrawImage(image, r.Left + (r.Width - size) / 2, r.Top + (r.Height - size) / 2, size, size);
            }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), Bitmap?> EmojiImages = new();

    /// <summary>彩色 emoji 的 GDI+ 位图（按 emoji 与尺寸缓存），用于二级栏和拖动预览。</summary>
    internal static Bitmap? EmojiImage(string emoji, int size) =>
        EmojiImages.GetOrAdd((emoji, size), key =>
            Ta.Platform.Drawing.EmojiRasterizer.Rasterize(key.Item1, key.Item2) is { } rgba ? ToBitmap(rgba) : null);

    /// <summary>非预乘 RGBA → GDI+ 32bppArgb（BGRA）。</summary>
    internal static Bitmap ToBitmap(Ta.Core.Imaging.RgbaBitmap image)
    {
        var bitmap = new Bitmap(image.Width, image.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, image.Width, image.Height),
            System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var row = new byte[image.Stride];
            for (var y = 0; y < image.Height; y++)
            {
                Array.Copy(image.Pixels, (long)y * image.Stride, row, 0, image.Stride);
                for (var i = 0; i < row.Length; i += 4)
                {
                    (row[i], row[i + 2]) = (row[i + 2], row[i]); // RGBA → BGRA
                }

                System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        return bitmap;
    }

    internal static Color ToColor(Ta.Core.Agent.AnnotationColor c) => Color.FromArgb(
        (int)Math.Round(Math.Clamp(c.Alpha, 0, 1) * 255),
        (int)Math.Round(Math.Clamp(c.Red, 0, 1) * 255),
        (int)Math.Round(Math.Clamp(c.Green, 0, 1) * 255),
        (int)Math.Round(Math.Clamp(c.Blue, 0, 1) * 255));

    private static void DrawIcon(Graphics g, ToolbarIcon icon, RectangleF box, Color? overrideColor = null)
    {
        var color = overrideColor ?? icon switch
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
            case ToolbarIcon.Rectangle:
                g.DrawRectangle(pen, x + 3.5f, y + 4.5f, 13, 11);
                break;

            case ToolbarIcon.Ellipse:
                g.DrawEllipse(pen, x + 3, y + 4, 14, 12);
                break;

            case ToolbarIcon.Arrow:
                // 右上方向的箭头：杆 + 两片箭羽
                g.DrawLine(pen, P(4, 16), P(15.5f, 4.5f));
                g.DrawLines(pen, new[] { P(9, 4.5f), P(15.5f, 4.5f), P(15.5f, 11) });
                break;

            case ToolbarIcon.Mosaic:
                // 3×3 棋盘格
                for (var row = 0; row < 3; row++)
                {
                    for (var col = 0; col < 3; col++)
                    {
                        if ((row + col) % 2 == 0)
                        {
                            g.FillRectangle(brush, x + 3.5f + col * 4.5f, y + 3.5f + row * 4.5f, 4.5f, 4.5f);
                        }
                    }
                }

                g.DrawRectangle(pen, x + 3.5f, y + 3.5f, 13.5f, 13.5f);
                break;

            case ToolbarIcon.Text:
                // 衬线 “T”：横 + 竖 + 底部短横
                g.DrawLine(pen, P(4.5f, 4.5f), P(15.5f, 4.5f));
                g.DrawLine(pen, P(4.5f, 4.5f), P(4.5f, 6.5f));
                g.DrawLine(pen, P(15.5f, 4.5f), P(15.5f, 6.5f));
                g.DrawLine(pen, P(10, 4.5f), P(10, 15.5f));
                g.DrawLine(pen, P(7.5f, 15.5f), P(12.5f, 15.5f));
                break;

            case ToolbarIcon.Emoji:
                // 线性笑脸：圆 + 两只眼睛 + 微笑
                g.DrawEllipse(pen, x + 3, y + 3, 14, 14);
                g.FillEllipse(brush, x + 7, y + 7.5f, 1.8f, 1.8f);
                g.FillEllipse(brush, x + 11.2f, y + 7.5f, 1.8f, 1.8f);
                g.DrawArc(pen, x + 6.5f, y + 8, 7, 5.5f, 20, 140);
                break;

            case ToolbarIcon.Undo:
                // 逆时针弯箭头
                g.DrawArc(pen, x + 4, y + 5, 12, 11, 200, 250);
                g.DrawLines(pen, new[] { P(3.5f, 5), P(4.8f, 9.5f), P(9, 8) });
                break;

            case ToolbarIcon.Redo:
                // 撤销的镜像
                g.DrawArc(pen, x + 4, y + 5, 12, 11, 90, 250);
                g.DrawLines(pen, new[] { P(16.5f, 5), P(15.2f, 9.5f), P(11, 8) });
                break;

            case ToolbarIcon.Highlighter:
                // 粗头笔 + 底下一道
                g.DrawPolygon(pen, new[] { P(12.5f, 2.5f), P(16.5f, 6.5f), P(10.5f, 12.5f), P(6.5f, 12.5f), P(6.5f, 8.5f) });
                using (var wide = new Pen(color, 2.6f))
                {
                    g.DrawLine(wide, P(3, 16.5f), P(17, 16.5f));
                }

                break;

            case ToolbarIcon.MosaicBox:
                // 虚线框 + 里面的格子
                using (var dashed = new Pen(color, 1.4f) { DashPattern = new[] { 2.2f, 1.6f } })
                {
                    g.DrawRectangle(dashed, x + 2.5f, y + 2.5f, 15, 15);
                }

                g.FillRectangle(brush, x + 6, y + 6, 4, 4);
                g.FillRectangle(brush, x + 10, y + 10, 4, 4);
                break;

            case ToolbarIcon.Blur:
                // 水滴
                using (var drop = new GraphicsPath())
                {
                    drop.AddBezier(P(10, 2.5f), P(11.5f, 5.5f), P(15.5f, 8.5f), P(15.5f, 12));
                    drop.AddArc(x + 4.5f, y + 6.5f, 11, 11, 0, 180);
                    drop.AddBezier(P(4.5f, 12), P(4.5f, 8.5f), P(8.5f, 5.5f), P(10, 2.5f));
                    g.DrawPath(pen, drop);
                }

                break;

            case ToolbarIcon.Number:
                g.DrawEllipse(pen, x + 2.5f, y + 2.5f, 15, 15);
                g.DrawLines(pen, new[] { P(8.3f, 7.8f), P(10.4f, 6.2f), P(10.4f, 13.8f) });
                break;

            case ToolbarIcon.Magnify:
                g.DrawEllipse(pen, x + 3, y + 3, 10.5f, 10.5f);
                g.DrawLine(pen, P(12, 12), P(17, 17));
                g.DrawLine(pen, P(6, 8.2f), P(10.5f, 8.2f));
                g.DrawLine(pen, P(8.25f, 6), P(8.25f, 10.5f));
                break;

            case ToolbarIcon.Eraser:
                // 斜放的橡皮 + 底线
                g.DrawPolygon(pen, new[] { P(11.5f, 3), P(16.5f, 8), P(9, 15.5f), P(6, 15.5f), P(3, 12.5f), P(3, 11.5f) });
                g.DrawLine(pen, P(7, 7.5f), P(12, 12.5f));
                g.DrawLine(pen, P(6, 16.8f), P(16.5f, 16.8f));
                break;

            case ToolbarIcon.Crop:
                g.DrawLines(pen, new[] { P(5.5f, 2), P(5.5f, 14.5f), P(18, 14.5f) });
                g.DrawLines(pen, new[] { P(2, 5.5f), P(14.5f, 5.5f), P(14.5f, 18) });
                break;

            case ToolbarIcon.Pen:
            case ToolbarIcon.Annotate:
                // 铅笔：斜向笔杆 + 笔尖 + 笔尾分隔线
                g.DrawPolygon(pen, new[] { P(13.5f, 3.5f), P(16.5f, 6.5f), P(7f, 16f), P(3.5f, 16.5f), P(4f, 13f) });
                g.DrawLine(pen, P(11.5f, 5.5f), P(14.5f, 8.5f));
                break;

            case ToolbarIcon.FullScreen:
                // 显示器：屏幕 + 底座（旁边两个按钮已经是四角方框，不再用四角）
                g.DrawRectangle(pen, x + 2.5f, y + 3.5f, 15, 10);
                g.DrawLine(pen, P(10, 13.5f), P(10, 16.5f));
                g.DrawLine(pen, P(6.5f, 16.5f), P(13.5f, 16.5f));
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

            case ToolbarIcon.Record:
                // 录屏：外圈 + 实心红点（禁用时整体变灰）
                g.DrawEllipse(pen, x + 2.5f, y + 2.5f, 15, 15);
                using (var dot = new SolidBrush(overrideColor ?? RecordColor))
                {
                    g.FillEllipse(dot, x + 6, y + 6, 8, 8);
                }

                break;

            case ToolbarIcon.Gif:
                // 胶片
                g.DrawRectangle(pen, x + 2.5f, y + 4.5f, 15, 11);
                g.DrawLine(pen, P(6.5f, 4.5f), P(6.5f, 15.5f));
                g.DrawLine(pen, P(13.5f, 4.5f), P(13.5f, 15.5f));
                foreach (var line in new[] { 8.2f, 11.8f })
                {
                    g.DrawLine(pen, P(2.5f, line), P(6.5f, line));
                    g.DrawLine(pen, P(13.5f, line), P(17.5f, line));
                }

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
