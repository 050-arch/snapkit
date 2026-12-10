using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Ta.Core.Agent;

namespace Ta.Platform.Overlay;

/// <summary>二级栏里除了粗细和色块以外的按钮（U5）。</summary>
public enum OptionsPart
{
    Font,
    Smaller,
    Size,
    Larger,
    Bold,
    Plate,
    MoreColors,
}

/// <summary>二级栏弹出的小菜单：字体、字号、更多颜色（U5）。直接画在覆盖层上，不抢键盘。</summary>
internal sealed class OptionsMenu
{
    private const int FontRows = 10;
    private const int ColorColumns = 8;
    private const int Pad = 6;

    private static readonly double[] Sizes = { 12, 14, 16, 18, 22, 26, 30, 36, 48, 64, 96 };

    private readonly int _columns;
    private readonly int _cellWidth;
    private readonly int _cellHeight;
    private readonly int _visibleRows;
    private int _firstRow;

    private OptionsMenu(OptionsPart part, int count, int columns, int cellWidth, int cellHeight, int maxRows,
        PixelRect anchor, PixelRect bar, int screenWidth, int screenHeight)
    {
        Part = part;
        Count = count;
        _columns = columns;
        _cellWidth = cellWidth;
        _cellHeight = cellHeight;

        // 放二级栏下面；放不下就放上面；两边都窄就少显示几行。
        var below = screenHeight - bar.Bottom - 8;
        var above = bar.Top - 8;
        var goesAbove = below < Math.Min(Rows, maxRows) * cellHeight + Pad * 2 && above > below;
        _visibleRows = Math.Max(1, Math.Min(Math.Min(Rows, maxRows), ((goesAbove ? above : below) - Pad * 2) / cellHeight));

        var width = columns * cellWidth + Pad * 2;
        var height = _visibleRows * cellHeight + Pad * 2;
        var x = Math.Clamp(anchor.Left, 4, Math.Max(4, screenWidth - width - 4));
        var y = goesAbove ? bar.Top - 4 - height : bar.Bottom + 4;
        Bounds = new PixelRect(x, y, x + width, y + height);
    }

    public OptionsPart Part { get; }

    public PixelRect Bounds { get; }

    public int Hover { get; set; } = -1;

    private int Count { get; }

    private int Rows => (Count + _columns - 1) / _columns;

    public static OptionsMenu Open(OptionsPart part, OptionsBarLayout bar, AnnotationSession session, int screenWidth, int screenHeight)
    {
        var anchor = bar.Parts[part];
        var menu = part switch
        {
            OptionsPart.Font => new OptionsMenu(part, Fonts.Value.Count, 1, 210, 30, FontRows, anchor, bar.Bounds, screenWidth, screenHeight),
            OptionsPart.Size => new OptionsMenu(part, Sizes.Length, 1, 64, 26, Sizes.Length, anchor, bar.Bounds, screenWidth, screenHeight),
            _ => new OptionsMenu(part, Colors.Count, ColorColumns, 26, 26, 99, anchor, bar.Bounds, screenWidth, screenHeight),
        };

        // 打开时让当前选着的那项露出来。
        menu._firstRow = Math.Clamp(menu.Current(session) / menu._columns - menu._visibleRows / 2, 0, menu.Rows - menu._visibleRows);
        return menu;
    }

    public bool Contains(int x, int y) => Bounds.Contains(x, y);

    public int HitTest(int x, int y)
    {
        var column = (x - Bounds.Left - Pad) / _cellWidth;
        var row = (y - Bounds.Top - Pad) / _cellHeight;
        if (x < Bounds.Left + Pad || y < Bounds.Top + Pad || column >= _columns || row >= _visibleRows)
        {
            return -1;
        }

        var index = (_firstRow + row) * _columns + column;
        return index < Count ? index : -1;
    }

    public void Scroll(int rows) => _firstRow = Math.Clamp(_firstRow + rows, 0, Math.Max(0, Rows - _visibleRows));

    /// <summary>选中第 index 项。</summary>
    public void Apply(int index, AnnotationSession session)
    {
        switch (Part)
        {
            case OptionsPart.Font:
                session.SetFont(Fonts.Value[index].Face);
                break;
            case OptionsPart.Size:
                session.SetTextSize(Sizes[index]);
                break;
            default:
                session.SetColor(Colors[index]);
                break;
        }
    }

    private int Current(AnnotationSession session) => Part switch
    {
        OptionsPart.Font => Math.Max(0, Fonts.Value.FindIndex(f => f.Face == session.TextFace)),
        OptionsPart.Size => Array.IndexOf(Sizes, session.FontSize),
        _ => Colors.IndexOf(session.Color),
    };

    // ── 字体 ────────────────────────────────────────────────────────

    /// <summary>字体名（null = 系统默认）和给人看的名字。</summary>
    internal sealed record FontChoice(string? Face, string Label);

    /// <summary>常用的排前面，其余按名字排；图标字体不列。</summary>
    private static readonly Lazy<List<FontChoice>> Fonts = new(LoadFonts);

    public static string LabelOf(string? face) =>
        face is null ? DefaultLabel : Fonts.Value.Find(f => f.Face == face)?.Label ?? face;

    private static string DefaultLabel =>
        TextLayout.FaceName.Contains("YaHei", StringComparison.OrdinalIgnoreCase) ? "微软雅黑" : TextLayout.FaceName;

    private static List<FontChoice> LoadFonts()
    {
        string[] first = { "宋体", "黑体", "楷体", "仿宋", "等线", "Arial", "Times New Roman", "Georgia", "Consolas", "Comic Sans MS" };
        string[] icons = { "MDL2", "Icons", "Wingdings", "Webdings", "Marlett", "Symbol", "Emoji", "MT Extra", "Bookshelf", "Outlook" };

        using var installed = new InstalledFontCollection();
        var all = installed.Families
            .Select(family => new FontChoice(family.Name, family.GetName(0x0804)))
            .Where(f => !f.Face!.StartsWith('@')
                        && !icons.Any(icon => f.Face.Contains(icon, StringComparison.OrdinalIgnoreCase))
                        && f.Label != DefaultLabel && f.Face != TextLayout.FaceName && f.Face != "Microsoft YaHei")
            .DistinctBy(f => f.Label)
            .ToList();

        int Rank(FontChoice f)
        {
            var i = Array.IndexOf(first, f.Label);
            return i >= 0 ? i : first.Length + (f.Label.Any(c => c > 0x2E80) ? 0 : 1);
        }

        return all.OrderBy(Rank).ThenBy(f => f.Label, StringComparer.CurrentCulture)
            .Prepend(new FontChoice(null, DefaultLabel))
            .ToList();
    }

    // ── 颜色 ────────────────────────────────────────────────────────

    /// <summary>一排灰、五排彩色，从深到浅。</summary>
    private static readonly List<AnnotationColor> Colors = BuildColors();

    private static List<AnnotationColor> BuildColors()
    {
        var colors = new List<AnnotationColor>();
        for (var i = 0; i < ColorColumns; i++)
        {
            var gray = i / (ColorColumns - 1.0);
            colors.Add(new AnnotationColor(gray, gray, gray));
        }

        double[] hues = { 0, 28, 48, 130, 180, 212, 268, 325 };
        foreach (var lightness in new[] { 0.28, 0.4, 0.5, 0.68, 0.85 })
        {
            foreach (var hue in hues)
            {
                var a = 0.9 * Math.Min(lightness, 1 - lightness);

                double Channel(int n)
                {
                    var k = (n + hue / 30) % 12;
                    return Math.Round(lightness - a * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1)), 3);
                }

                colors.Add(new AnnotationColor(Channel(0), Channel(8), Channel(4)));
            }
        }

        return colors;
    }

    // ── 画 ──────────────────────────────────────────────────────────

    private static readonly Font RowFont = new("Microsoft YaHei", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
    private static readonly Color Blue = Color.FromArgb(255, 0, 122, 255);

    public void Draw(Graphics g, AnnotationSession session)
    {
        var box = new RectangleF(Bounds.Left, Bounds.Top, Bounds.Width, Bounds.Height);
        using (var path = ToolbarPainter.RoundedRect(box, 6))
        using (var border = new Pen(Color.FromArgb(255, 214, 214, 214), 1))
        {
            g.FillPath(Brushes.White, path);
            g.DrawPath(border, path);
        }

        var current = Current(session);
        for (var cell = 0; cell < _visibleRows * _columns; cell++)
        {
            var index = _firstRow * _columns + cell;
            if (index >= Count)
            {
                break;
            }

            var r = new RectangleF(
                Bounds.Left + Pad + cell % _columns * _cellWidth,
                Bounds.Top + Pad + cell / _columns * _cellHeight, _cellWidth, _cellHeight);

            if (Part == OptionsPart.MoreColors)
            {
                DrawColor(g, r, Colors[index], index == current, index == Hover);
            }
            else
            {
                DrawRow(g, r, index, index == current, index == Hover);
            }
        }

        // 还有没露出来的：右边一条细细的滚动条。
        if (Rows > _visibleRows)
        {
            var track = box.Height - Pad * 2;
            var thumb = Math.Max(16, track * _visibleRows / Rows);
            var y = box.Top + Pad + (track - thumb) * _firstRow / (Rows - _visibleRows);
            using var bar = new SolidBrush(Color.FromArgb(255, 190, 190, 190));
            g.FillRectangle(bar, box.Right - 5, y, 3, thumb);
        }
    }

    private void DrawRow(Graphics g, RectangleF r, int index, bool current, bool hover)
    {
        if (current || hover)
        {
            using var fill = new SolidBrush(current ? Color.FromArgb(255, 214, 234, 255) : Color.FromArgb(255, 238, 238, 238));
            using var path = ToolbarPainter.RoundedRect(r, 4);
            g.FillPath(fill, path);
        }

        using var format = new StringFormat(StringFormatFlags.NoWrap)
        {
            LineAlignment = StringAlignment.Center,
            Alignment = Part == OptionsPart.Size ? StringAlignment.Center : StringAlignment.Near,
            Trimming = StringTrimming.EllipsisCharacter,
        };
        var inner = RectangleF.Inflate(r, -8, 0);
        if (Part == OptionsPart.Size)
        {
            g.DrawString(Sizes[index].ToString("0"), RowFont, Brushes.Black, r, format);
            return;
        }

        // 字体名就用这个字体来写，一眼看出长什么样。
        var choice = Fonts.Value[index];
        using var font = SampleFont(choice.Face);
        g.DrawString(choice.Label, font ?? RowFont, Brushes.Black, inner, format);
    }

    private static Font? SampleFont(string? face)
    {
        try
        {
            return face is null ? null : new Font(face, 16, FontStyle.Regular, GraphicsUnit.Pixel);
        }
        catch (ArgumentException)
        {
            return null; // 只有粗体或斜体的字体
        }
    }

    private static void DrawColor(Graphics g, RectangleF r, AnnotationColor color, bool current, bool hover)
    {
        var square = RectangleF.Inflate(r, -4, -4);
        using var fill = new SolidBrush(ToolbarPainter.ToColor(color));
        using var edge = new Pen(Color.FromArgb(255, 214, 214, 214), 1);
        g.FillRectangle(fill, square);
        g.DrawRectangle(edge, square.X, square.Y, square.Width, square.Height);
        if (current || hover)
        {
            using var ring = new Pen(current ? Blue : Color.Silver, 2);
            g.DrawRectangle(ring, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
        }
    }
}
