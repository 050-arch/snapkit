using System.Runtime.InteropServices;

namespace Ta.Platform.Overlay;

/// <summary>
/// 标注文字的排版：每个字多宽、在哪折行、光标在哪。字体和行距与配方渲染器一致
/// （系统界面字体，行距 1.2 em），所以输入时的光标、选中框和最终图片对得上。
/// </summary>
internal static class TextLayout
{
    public const double LineSpacing = 1.2;

    /// <summary>一行：在整段文字里的起点和字数（不含换行符）。</summary>
    internal readonly record struct Line(int Start, int Length);

    private static readonly object Gate = new();
    private static IntPtr _dc;
    private static IntPtr _font;
    private static int _fontSize;

    /// <summary>前 i 个字的总宽，长度是字数 + 1。</summary>
    public static int[] Offsets(string line, double fontSize)
    {
        var result = new int[line.Length + 1];
        if (line.Length == 0)
        {
            return result;
        }

        lock (Gate)
        {
            SelectFont((int)Math.Max(1, Math.Round(fontSize, MidpointRounding.AwayFromZero)));
            var widths = new int[line.Length];
            GetTextExtentExPointW(_dc, line, line.Length, 0, IntPtr.Zero, widths, out _);
            widths.CopyTo(result, 1);
        }

        return result;
    }

    /// <summary>按宽度折行；手动换行照样保留。英文尽量在空格处断。</summary>
    public static IReadOnlyList<Line> Wrap(string text, double fontSize, double maxWidth)
    {
        var lines = new List<Line>();
        var start = 0;
        foreach (var paragraph in text.Split('\n'))
        {
            var begin = 0;
            while (true)
            {
                var rest = paragraph[begin..];
                var offsets = Offsets(rest, fontSize);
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
    public static (double X, double Y) CaretAt(string text, IReadOnlyList<Line> lines, double fontSize, int index)
    {
        var row = 0;
        while (row + 1 < lines.Count && lines[row + 1].Start <= index)
        {
            row++;
        }

        var line = lines[row];
        var column = Math.Clamp(index - line.Start, 0, line.Length);
        return (Offsets(text.Substring(line.Start, line.Length), fontSize)[column], row * fontSize * LineSpacing);
    }

    /// <summary>离 (x, y) 最近的光标位置。</summary>
    public static int IndexAt(string text, IReadOnlyList<Line> lines, double fontSize, double x, double y)
    {
        var line = lines[Math.Clamp((int)Math.Floor(y / (fontSize * LineSpacing)), 0, lines.Count - 1)];
        var offsets = Offsets(text.Substring(line.Start, line.Length), fontSize);
        var column = 0;
        while (column < line.Length && x > (offsets[column] + offsets[column + 1]) / 2.0)
        {
            column++;
        }

        return line.Start + column;
    }

    private static void SelectFont(int size)
    {
        if (_dc == IntPtr.Zero)
        {
            _dc = CreateCompatibleDC(IntPtr.Zero);
        }

        if (_fontSize == size)
        {
            return;
        }

        var font = Native.CreateFontW(-size, 0, 0, 0, 400, 0, 0, 0, 1 /* DEFAULT_CHARSET */, 0, 0, 0, 0, FaceName);
        Native.SelectObject(_dc, font);
        if (_font != IntPtr.Zero)
        {
            Native.DeleteObject(_font);
        }

        _font = font;
        _fontSize = size;
    }

    /// <summary>系统界面字体，中文系统上是微软雅黑。</summary>
    internal static string FaceName { get; } = System.Drawing.SystemFonts.MessageBoxFont?.Name ?? "Microsoft YaHei";

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextExtentExPointW(
        IntPtr hdc, string text, int length, int maxExtent, IntPtr fit, [Out] int[] widths, out Native.SIZE size);
}
