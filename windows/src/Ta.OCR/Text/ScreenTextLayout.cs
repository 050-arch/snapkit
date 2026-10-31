namespace Ta.OCR.Text;

/// <summary>一段识别出的文字及其位置（任意一致的单位，通常是像素；原点左上、Y 向下）。</summary>
public readonly record struct LayoutSegment(string Text, double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;

    public double Bottom => Top + Height;
}

/// <summary>排好的一行：缩进、行前空行，以及这一行里从左到右的各段和段前空格。</summary>
/// <param name="Height">这一行文字框的高度（中位数），用来判断标题。</param>
public sealed record LayoutRow(int Indent, bool BlankLineBefore, IReadOnlyList<LayoutItem> Items, double Height = 0);

/// <param name="Segment">在输入列表里的下标。</param>
/// <param name="SpacesBefore">与前一段之间的空格数（行首段为 0）。0 表示紧挨着。</param>
public readonly record struct LayoutItem(int Segment, int SpacesBefore);

/// <summary>
/// 按位置把截图里的文字段还原成与原图一致的纯文本（snapkit O1，纯逻辑，可单测）。
///
/// 规则（只排版，<b>不改任何一个字符</b>）：
/// <list type="bullet">
///   <item>垂直方向重叠一半以上的段算同一行，行内从左到右；</item>
///   <item>同一行里分开的两段（左右两栏、表格的列）之间按水平距离补空格，宽的空隙补得多；</item>
///   <item>行首按离最左边文字的距离缩进（列表、代码缩进、居中标题都保住位置）；</item>
///   <item>两行之间的空隙明显大于正常行距时插一个空行（段落、分组之间的空白）。</item>
/// </list>
/// 宽度单位是“半角字宽”：从各段的宽度和字数估出来（汉字、全角符号算 2 个半角）。
///
/// 翻译用同一份排版（<see cref="Render(IReadOnlyList{string})"/>），译文与原文行数、位置一一对应。
/// </summary>
public sealed class ScreenTextLayout
{
    /// <summary>行间空隙比正常行距多出行高的这个比例时插空行。</summary>
    public const double ParagraphGapRatio = 0.45;

    /// <summary>同一行两段之间、行首缩进最多补的空格数，免得一个远处的角标把行拉得很长。</summary>
    public const int MaximumSpaces = 24;

    private readonly IReadOnlyList<LayoutSegment> _segments;
    private readonly double _unit;

    private ScreenTextLayout(IReadOnlyList<LayoutSegment> segments, IReadOnlyList<LayoutRow> rows, double unit = 1)
    {
        _segments = segments;
        Rows = rows;
        _unit = unit;
    }

    public IReadOnlyList<LayoutRow> Rows { get; }

    /// <summary>排出原文。</summary>
    public string Text => Render(_segments.Select(segment => segment.Text).ToList());

    public static ScreenTextLayout Build(IReadOnlyList<LayoutSegment> segments)
    {
        var usable = Enumerable.Range(0, segments.Count)
            .Where(i => segments[i].Text.Length > 0 && segments[i].Height > 0)
            .ToList();
        if (usable.Count == 0)
        {
            return new ScreenTextLayout(segments, Array.Empty<LayoutRow>());
        }

        // 1. 分行：按上沿排序，与已有行垂直重叠 ≥ 较矮者高度一半的并进那一行。
        var rows = new List<RowBuilder>();
        foreach (var index in usable.OrderBy(i => segments[i].Top))
        {
            var segment = segments[index];
            RowBuilder? target = null;
            for (var r = rows.Count - 1; r >= Math.Max(0, rows.Count - 4); r--)
            {
                var overlap = Math.Min(rows[r].Bottom, segment.Bottom) - Math.Max(rows[r].Top, segment.Top);
                if (overlap >= 0.5 * Math.Min(rows[r].MedianHeight(segments), segment.Height))
                {
                    target = rows[r];
                    break;
                }
            }

            if (target is null)
            {
                target = new RowBuilder();
                rows.Add(target);
            }

            target.Add(index, segment);
        }

        rows.Sort((a, b) => a.Top.CompareTo(b.Top));

        // 2. 半角字宽、正常行高、正常行间空隙。
        var unit = EstimateUnitWidth(segments, usable);
        var lineHeight = Median(rows.Select(row => row.MedianHeight(segments)).ToList());
        var leftmost = usable.Min(i => segments[i].Left);
        var paragraphGap = ParagraphGapThreshold(rows, lineHeight);

        // 3. 每行：缩进、段间空格、行前空行。
        var result = new List<LayoutRow>(rows.Count);
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            var ordered = row.Indexes.OrderBy(i => segments[i].Left).ToList();
            var items = new List<LayoutItem>(ordered.Count);
            for (var k = 0; k < ordered.Count; k++)
            {
                var spaces = 0;
                if (k > 0)
                {
                    var gap = segments[ordered[k]].Left - segments[ordered[k - 1]].Right;
                    spaces = SpacesForGap(gap, unit);
                }

                items.Add(new LayoutItem(ordered[k], spaces));
            }

            var indentUnits = (segments[ordered[0]].Left - leftmost) / unit;
            var indent = indentUnits < 1.5 ? 0 : Math.Min(MaximumSpaces, (int)Math.Round(indentUnits));

            var blankBefore = r > 0 && row.Top - rows[r - 1].Bottom > paragraphGap;
            result.Add(new LayoutRow(indent, blankBefore, items, row.MedianHeight(segments)));
        }

        return new ScreenTextLayout(segments, result, unit);
    }

    // ── 其他格式（snapkit O2）：结果窗里可切换，复制时按所选格式 ─────────────────

    /// <summary>比正文行高这么多倍以上的单段行算标题。</summary>
    public const double HeadingHeightRatio = 1.35;

    /// <summary>
    /// Tab 分列：同一行里的各段用一个 Tab 隔开（粘到 Excel / 表格软件里正好分列），
    /// 空行照留，不加缩进。<paramref name="texts"/> 语义同 <see cref="Render(IReadOnlyList{string})"/>。
    /// </summary>
    public string RenderTabbed(IReadOnlyList<string?> texts)
    {
        var lines = new List<string>(Rows.Count * 2);
        foreach (var row in Rows)
        {
            if (row.BlankLineBefore)
            {
                lines.Add(string.Empty);
            }

            lines.Add(string.Join("\t", row.Items.Select(item => TextAt(texts, item.Segment))));
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Markdown：在不改文字的前提下补上结构标记，粘到 Notion / Obsidian / 飞书里成为对应格式。
    /// <list type="bullet">
    ///   <item>明显比正文大的单行 → 标题（# / ## / ###）；</item>
    ///   <item>• · ● ▪ – - * 开头 → “- ”列表；“1.”“1、”“1)” 开头 → “1. ”有序列表；</item>
    ///   <item>连续两行以上、段数相同且各列左边对齐 → Markdown 表格（首行作表头）；</item>
    ///   <item>其余行原样，段与段之间留空行。加粗、颜色这类样式识别不出来。</item>
    /// </list>
    /// </summary>
    public string RenderMarkdown(IReadOnlyList<string?> texts)
    {
        var bodyHeight = Median(Rows.Select(row => row.Height).Where(h => h > 0).ToList());
        var tables = FindTables();
        var lines = new List<string>(Rows.Count * 2);

        for (var r = 0; r < Rows.Count; r++)
        {
            var row = Rows[r];
            if (tables.TryGetValue(r, out var end))
            {
                if (lines.Count > 0 && lines[^1].Length > 0)
                {
                    lines.Add(string.Empty);
                }

                for (var t = r; t <= end; t++)
                {
                    lines.Add("| " + string.Join(" | ", Rows[t].Items.Select(item => TextAt(texts, item.Segment).Replace("|", "\\|"))) + " |");
                    if (t == r)
                    {
                        lines.Add("|" + string.Concat(Enumerable.Repeat(" --- |", Rows[t].Items.Count)));
                    }
                }

                lines.Add(string.Empty);
                r = end;
                continue;
            }

            if (row.BlankLineBefore && lines.Count > 0 && lines[^1].Length > 0)
            {
                lines.Add(string.Empty);
            }

            var text = RenderRowWithoutIndent(row, texts);
            var ratio = bodyHeight > 0 ? row.Height / bodyHeight : 1;
            if (row.Items.Count == 1 && ratio >= HeadingHeightRatio && text.Length <= 80)
            {
                var marks = ratio >= 1.9 ? "#" : ratio >= 1.6 ? "##" : "###";
                if (lines.Count > 0 && lines[^1].Length > 0)
                {
                    lines.Add(string.Empty);
                }

                lines.Add($"{marks} {text}");
                lines.Add(string.Empty);
                continue;
            }

            lines.Add(MarkdownListItem(text, row.Indent));
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        // 连续空行压成一个。
        return System.Text.RegularExpressions.Regex.Replace(string.Join("\n", lines), "\n{3,}", "\n\n");
    }

    private string RenderRowWithoutIndent(LayoutRow row, IReadOnlyList<string?> texts)
    {
        var builder = new System.Text.StringBuilder();
        for (var k = 0; k < row.Items.Count; k++)
        {
            var text = TextAt(texts, row.Items[k].Segment);
            if (k > 0)
            {
                builder.Append(row.Items[k].SpacesBefore >= 2 ? "   " : row.Items[k].SpacesBefore == 1 || (IsWordChar(builder[^1]) && text.Length > 0 && IsWordChar(text[0])) ? " " : string.Empty);
            }

            builder.Append(text);
        }

        return builder.ToString().Trim();
    }

    /// <summary>列表项换成 Markdown 写法；有缩进的续行缩进两格（挂在上一项下面）。</summary>
    private static string MarkdownListItem(string text, int indent)
    {
        var bullet = System.Text.RegularExpressions.Regex.Match(text, @"^[•·●▪◦‣–\-\*]\s*(?<rest>.+)$");
        if (bullet.Success)
        {
            return "- " + bullet.Groups["rest"].Value;
        }

        var numbered = System.Text.RegularExpressions.Regex.Match(text, @"^(?<n>\d{1,3})[.、)）]\s*(?<rest>.+)$");
        if (numbered.Success)
        {
            return $"{numbered.Groups["n"].Value}. {numbered.Groups["rest"].Value}";
        }

        // 行首的 # > 会被当成 Markdown 标记，转义掉，保住原文。
        var escaped = text.StartsWith('#') || text.StartsWith('>') ? "\\" + text : text;
        return indent >= 2 ? "  " + escaped : escaped;
    }

    /// <summary>表格：连续 ≥ 2 行、段数相同（≥ 2）、各列左边位置相差不超过 3 个半角宽。返回 起始行 → 结束行。</summary>
    private Dictionary<int, int> FindTables()
    {
        var tables = new Dictionary<int, int>();
        var r = 0;
        while (r < Rows.Count)
        {
            var columns = Rows[r].Items.Count;
            var end = r;
            while (columns >= 2
                   && end + 1 < Rows.Count
                   && Rows[end + 1].Items.Count == columns
                   && ColumnsAlign(Rows[r], Rows[end + 1]))
            {
                end++;
            }

            if (end > r)
            {
                tables[r] = end;
            }

            r = end + 1;
        }

        return tables;
    }

    private bool ColumnsAlign(LayoutRow a, LayoutRow b) =>
        a.Items.Zip(b.Items).All(pair =>
            Math.Abs(_segments[pair.First.Segment].Left - _segments[pair.Second.Segment].Left) <= 3 * _unit);

    /// <summary>
    /// 用同一份排版输出另一组文字（例如译文）：<paramref name="texts"/> 与构建时的段一一对应，
    /// 某段为 null 或空时用原文。
    /// </summary>
    public string Render(IReadOnlyList<string?> texts)
    {
        var lines = new List<string>(Rows.Count * 2);
        foreach (var row in Rows)
        {
            if (row.BlankLineBefore)
            {
                lines.Add(string.Empty);
            }

            var line = new System.Text.StringBuilder();
            line.Append(' ', row.Indent);
            for (var k = 0; k < row.Items.Count; k++)
            {
                var item = row.Items[k];
                var text = TextAt(texts, item.Segment);
                if (k > 0)
                {
                    var spaces = item.SpacesBefore;
                    // 紧挨着的两段英文/数字之间至少留一个空格，免得两个单词粘成一个。
                    if (spaces == 0 && line.Length > 0 && IsWordChar(line[^1]) && text.Length > 0 && IsWordChar(text[0]))
                    {
                        spaces = 1;
                    }

                    line.Append(' ', spaces);
                }

                line.Append(text);
            }

            lines.Add(line.ToString().TrimEnd());
        }

        return string.Join("\n", lines);
    }

    private string TextAt(IReadOnlyList<string?> texts, int index) =>
        index < texts.Count && !string.IsNullOrEmpty(texts[index]) ? texts[index]! : _segments[index].Text;

    /// <summary>
    /// 插空行的空隙门槛：正常行距（各行间空隙的下四分位数，段落空隙再多也不影响它）
    /// 再加上行高的 <see cref="ParagraphGapRatio"/>。只有一处行间空隙时没法比较，按超过 0.8 个行高算。
    /// </summary>
    private static double ParagraphGapThreshold(List<RowBuilder> rows, double lineHeight)
    {
        var gaps = new List<double>();
        for (var r = 1; r < rows.Count; r++)
        {
            gaps.Add(Math.Max(0, rows[r].Top - rows[r - 1].Bottom));
        }

        if (gaps.Count < 2)
        {
            return 0.8 * lineHeight;
        }

        gaps.Sort();
        return gaps[(gaps.Count - 1) / 4] + ParagraphGapRatio * lineHeight;
    }

    /// <summary>两段之间的空格数：几乎相接 → 0；正常词距 → 1；更宽 → 按半角字宽折算，至少 2。</summary>
    public static int SpacesForGap(double gap, double unit)
    {
        var units = gap / unit;
        if (units < 0.8)
        {
            return 0;
        }

        if (units < 2.5)
        {
            return 1;
        }

        return Math.Clamp((int)Math.Round(units), 2, MaximumSpaces);
    }

    /// <summary>汉字、假名、全角符号占 2 个半角宽。</summary>
    public static int VisualUnits(string text)
    {
        var units = 0;
        foreach (var c in text)
        {
            units += IsWide(c) ? 2 : 1;
        }

        return units;
    }

    internal static bool IsWide(char c) =>
        c is >= 'ᄀ' and <= 'ᅟ'
            or >= '⺀' and <= '꓏'
            or >= '가' and <= '힣'
            or >= '豈' and <= '﫿'
            or >= '︰' and <= '﹏'
            or >= '＀' and <= '｠'
            or >= '￠' and <= '￦';

    private static bool IsWordChar(char c) => c < 128 && char.IsLetterOrDigit(c);

    private static double EstimateUnitWidth(IReadOnlyList<LayoutSegment> segments, List<int> usable)
    {
        var perSegment = usable
            .Select(i => (segments[i], Units: VisualUnits(segments[i].Text)))
            .Where(x => x.Units >= 3)
            .Select(x => x.Item1.Width / x.Units)
            .ToList();
        var unit = perSegment.Count > 0
            ? Median(perSegment)
            : Median(usable.Select(i => segments[i].Height).ToList()) * 0.5;
        return unit > 0 ? unit : 1;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        values.Sort();
        return values[values.Count / 2];
    }

    private sealed class RowBuilder
    {
        public List<int> Indexes { get; } = new();

        public double Top { get; private set; } = double.MaxValue;

        public double Bottom { get; private set; } = double.MinValue;

        public void Add(int index, LayoutSegment segment)
        {
            Indexes.Add(index);
            Top = Math.Min(Top, segment.Top);
            Bottom = Math.Max(Bottom, segment.Bottom);
        }

        public double MedianHeight(IReadOnlyList<LayoutSegment> segments) =>
            Median(Indexes.Select(i => segments[i].Height).ToList());
    }
}
