using System.Runtime.InteropServices;

namespace Ta.Platform.Overlay;

/// <summary>排版用的字体。<c>Face</c> 为 null 是系统默认。</summary>
internal readonly record struct TextFont(string? Face, double Size, bool Bold)
{
    public static implicit operator TextFont(double size) => new(null, size, false);

    public static TextFont Of(Ta.Core.Agent.AnnotationTextOperation text) => new(text.Font, text.FontSize, text.Bold);
}

/// <summary>
/// 标注文字的排版：每个字多宽、在哪折行、光标在哪。字体和行距与配方渲染器一致
/// （行距 1.2 em），所以输入时的光标、选中框和最终图片对得上。
/// </summary>
internal static class TextLayout
{
    public const double LineSpacing = 1.2;

    /// <summary>一行：在整段文字里的起点和字数（不含换行符）。</summary>
    internal readonly record struct Line(int Start, int Length);

    private static readonly object Gate = new();
    private static readonly Dictionary<(string Face, int Size, bool Bold, char Char), int> Widths = new();
    private static readonly Dictionary<(string Face, bool Bold, char Char), bool> Drawable = new();
    private static IntPtr _dc;
    private static IntPtr _font;
    private static (string Face, int Size, bool Bold) _selected;

    /// <summary>前 i 个字的总宽，长度是字数 + 1。</summary>
    public static int[] Offsets(string line, TextFont font)
    {
        var result = new int[line.Length + 1];
        var size = (int)Math.Max(1, Math.Round(font.Size, MidpointRounding.AwayFromZero));
        lock (Gate)
        {
            for (var i = 0; i < line.Length; i++)
            {
                var key = (FaceOf(line[i], font.Face, font.Bold), size, font.Bold, line[i]);
                if (!Widths.TryGetValue(key, out var width))
                {
                    SelectFont((key.Item1, size, font.Bold));
                    Native.GetTextExtentPoint32W(_dc, line[i].ToString(), 1, out var extent);
                    width = Widths[key] = extent.cx;
                }

                result[i + 1] = result[i] + width;
            }
        }

        return result;
    }

    /// <summary>这个字用哪个字体画：选的字体里没有就用系统默认的。出图的渲染器也问这里，两边才一样宽。</summary>
    public static string FaceOf(char c, string? face, bool bold)
    {
        if (face is null)
        {
            return FaceName;
        }

        lock (Gate)
        {
            if (!Drawable.TryGetValue((face, bold, c), out var has))
            {
                SelectFont((face, 20, bold));
                var glyph = new ushort[1];
                GetGlyphIndicesW(_dc, c.ToString(), 1, glyph, 1 /* 没有的字标成 0xFFFF */);
                has = Drawable[(face, bold, c)] = glyph[0] != 0xFFFF;
            }

            return has ? face : FaceName;
        }
    }

    /// <summary>按宽度折行；手动换行照样保留。英文尽量在空格处断。</summary>
    public static IReadOnlyList<Line> Wrap(string text, TextFont font, double maxWidth)
    {
        var lines = new List<Line>();
        var start = 0;
        foreach (var paragraph in text.Split('\n'))
        {
            var begin = 0;
            while (true)
            {
                var rest = paragraph[begin..];
                var offsets = Offsets(rest, font);
                if (offsets[^1] <= maxWidth || rest.Length <= 1)
                {
                    lines.Add(new Line(start + begin, rest.Length));
                    break;
                }

                var fit = 1;
                while (fit < rest.Length - 1 && offsets[fit + 1] <= maxWidth)
                {
                    fit++;
                }

                // 断在单词中间时退到前一个空格；整行没有空格就照断。
                if (char.IsAsciiLetterOrDigit(rest[fit]) && char.IsAsciiLetterOrDigit(rest[fit - 1]))
                {
                    var space = rest.LastIndexOf(' ', fit - 1);
                    if (space > 0)
                    {
                        fit = space + 1;
                    }
                }
                else if (char.IsLowSurrogate(rest[fit]) && fit > 1)
                {
                    fit--;
                }

                lines.Add(new Line(start + begin, fit));
                begin += fit;
            }

            start += paragraph.Length + 1;
        }

        return lines;
    }

    /// <summary>折好行的文字（每行之间一个换行符）。</summary>
    public static string Join(string text, IReadOnlyList<Line> lines) =>
        string.Join('\n', lines.Select(line => text.Substring(line.Start, line.Length)));

    /// <summary>第 index 个字前面的位置，相对文字左上角。</summary>
    public static (double X, double Y) CaretAt(string text, IReadOnlyList<Line> lines, TextFont font, int index)
    {
        var row = 0;
        while (row + 1 < lines.Count && lines[row + 1].Start <= index)
        {
            row++;
        }

        var line = lines[row];
        var column = Math.Clamp(index - line.Start, 0, line.Length);
        return (Offsets(text.Substring(line.Start, line.Length), font)[column], row * font.Size * LineSpacing);
    }

    /// <summary>离 (x, y) 最近的光标位置。</summary>
    public static int IndexAt(string text, IReadOnlyList<Line> lines, TextFont font, double x, double y)
    {
        var line = lines[Math.Clamp((int)Math.Floor(y / (font.Size * LineSpacing)), 0, lines.Count - 1)];
        var offsets = Offsets(text.Substring(line.Start, line.Length), font);
        var column = 0;
        while (column < line.Length && x > (offsets[column] + offsets[column + 1]) / 2.0)
        {
            column++;
        }

        return line.Start + column;
    }

    private static void SelectFont((string Face, int Size, bool Bold) wanted)
    {
        if (_dc == IntPtr.Zero)
        {
            _dc = CreateCompatibleDC(IntPtr.Zero);
        }

        if (_selected == wanted)
        {
            return;
        }

        var font = Native.CreateFontW(
            -wanted.Size, 0, 0, 0, wanted.Bold ? 700 : 400, 0, 0, 0, 1 /* DEFAULT_CHARSET */, 0, 0, 0, 0, wanted.Face);
        Native.SelectObject(_dc, font);
        if (_font != IntPtr.Zero)
        {
            Native.DeleteObject(_font);
        }

        _font = font;
        _selected = wanted;
    }

    /// <summary>系统界面字体，中文系统上是微软雅黑。</summary>
    internal static string FaceName { get; } = System.Drawing.SystemFonts.MessageBoxFont?.Name ?? "Microsoft YaHei";

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetGlyphIndicesW(IntPtr hdc, string text, int count, [Out] ushort[] glyphs, uint flags);
}
