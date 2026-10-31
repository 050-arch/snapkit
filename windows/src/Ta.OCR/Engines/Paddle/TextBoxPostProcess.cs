namespace Ta.OCR.Engines.Paddle;

/// <summary>像素坐标下的轴对齐文字框（原点左上、Y 向下）。</summary>
public readonly record struct PixelBox(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;

    public double Height => Bottom - Top;
}

/// <summary>
/// DB 文字检测的后处理（纯逻辑，可单测）：概率图 → 文字框。
///
/// 与 PaddleOCR 的 <c>DBPostProcess</c> 同一思路：按 <c>thresh</c> 二值化，取连通区域，
/// 按区域内平均概率（<c>box_thresh</c>）过滤，再按 <c>area × unclip_ratio / perimeter</c> 外扩
/// （DB 训练时把文字区域向内收缩过，外扩是把它还原成完整文字高度）。
///
/// 截图里的文字几乎都是水平的，所以这里用轴对齐矩形，而不是 PaddleOCR 的最小外接旋转矩形。
/// </summary>
public static class TextBoxPostProcess
{
    /// <summary>区域短边（检测图像素）小于这个值视为噪点。对应 DBPostProcess 的 <c>min_size</c>。</summary>
    public const int MinimumSide = 3;

    /// <param name="probability">概率图，行优先，长度 width × height。</param>
    public static List<PixelBox> Extract(
        ReadOnlySpan<float> probability,
        int width,
        int height,
        double binaryThreshold,
        double boxThreshold,
        double unclipRatio)
    {
        var boxes = new List<PixelBox>();
        var visited = new bool[width * height];
        var stack = new Stack<int>();

        for (var start = 0; start < visited.Length; start++)
        {
            if (visited[start] || probability[start] <= binaryThreshold)
            {
                continue;
            }

            // 4 连通区域：DB 的输出在相邻两行文字之间会留出空隙，4 连通不会把斜角相接的两行连成一片。
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            double sum = 0;
            var count = 0;
            visited[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var index = stack.Pop();
                var x = index % width;
                var y = index / width;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
                sum += probability[index];
                count++;

                for (var n = 0; n < 4; n++)
                {
                    var neighbour = n switch
                    {
                        0 => x > 0 ? index - 1 : -1,
                        1 => x < width - 1 ? index + 1 : -1,
                        2 => y > 0 ? index - width : -1,
                        _ => y < height - 1 ? index + width : -1,
                    };
                    if (neighbour >= 0 && !visited[neighbour] && probability[neighbour] > binaryThreshold)
                    {
                        visited[neighbour] = true;
                        stack.Push(neighbour);
                    }
                }
            }

            var boxWidth = maxX - minX + 1;
            var boxHeight = maxY - minY + 1;
            if (Math.Min(boxWidth, boxHeight) < MinimumSide || sum / count < boxThreshold)
            {
                continue;
            }

            var distance = boxWidth * boxHeight * unclipRatio / (2.0 * (boxWidth + boxHeight));
            boxes.Add(new PixelBox(
                Math.Max(0, minX - distance),
                Math.Max(0, minY - distance),
                Math.Min(width, maxX + 1 + distance),
                Math.Min(height, maxY + 1 + distance)));
        }

        return boxes;
    }
}

/// <summary>
/// CTC 贪心解码（纯逻辑，可单测）：每个时间步取最大概率的类，去掉连续重复和空白（类 0）。
/// 类 i（i ≥ 1）对应字典第 i - 1 个字符；字典之后若还多一类，那一类是空格（PaddleOCR 的 <c>use_space_char</c>）。
/// </summary>
public static class CtcDecoder
{
    /// <param name="logits">一行的输出，长度 steps × classes。</param>
    /// <returns>文字与已识别字符的平均概率（没有字符时为 0）。</returns>
    public static (string Text, double Confidence) Decode(
        ReadOnlySpan<float> logits,
        int steps,
        int classes,
        IReadOnlyList<string> dictionary)
    {
        var (characters, confidence) = DecodeWithPositions(logits, steps, classes, dictionary);
        return (string.Concat(characters.Select(c => c.Text)), confidence);
    }

    /// <summary>同 <see cref="Decode"/>，另给出每个字符出现的时间步（用来估算字间距）。</summary>
    public static (IReadOnlyList<(string Text, int Step)> Characters, double Confidence) DecodeWithPositions(
        ReadOnlySpan<float> logits,
        int steps,
        int classes,
        IReadOnlyList<string> dictionary)
    {
        var text = new List<(string Text, int Step)>();
        var previous = -1;
        double sum = 0;
        var kept = 0;

        for (var t = 0; t < steps; t++)
        {
            var row = logits.Slice(t * classes, classes);
            var best = 0;
            var bestValue = row[0];
            for (var c = 1; c < classes; c++)
            {
                if (row[c] > bestValue)
                {
                    bestValue = row[c];
                    best = c;
                }
            }

            if (best != 0 && best != previous)
            {
                var index = best - 1;
                text.Add((index < dictionary.Count ? dictionary[index] : " ", t));
                sum += bestValue;
                kept++;
            }

            previous = best;
        }

        return (text, kept == 0 ? 0 : sum / kept);
    }

    /// <summary>识别模型每个时间步对应输入宽度 8 像素（输入高 48）。</summary>
    public const int PixelsPerStep = 8;

    /// <summary>
    /// 按字符位置补回框内的大段空白（snapkit O1）：同一个检测框里隔了几个空格的两栏
    /// （“名称    状态”），识别模型常把空格吞掉或只给一个。两字之间的实际间距比两字本身的宽度（按偏宽估）多出
    /// 0.6 个输入高以上，就按多出的距离补空格（约 0.25 个输入高一个，至少 2 个）。正常的单个空格不受影响。
    /// 行首行尾的空格去掉（排版另算缩进）。
    /// </summary>
    /// <param name="height">识别输入的高度（像素，即 48）。</param>
    public static string RestoreWideGaps(IReadOnlyList<(string Text, int Step)> characters, int height)
    {
        var builder = new System.Text.StringBuilder();
        (string Text, int Step)? previous = null;
        var spaces = 0;
        foreach (var current in characters)
        {
            if (current.Text == " ")
            {
                spaces++;
                continue;
            }

            if (previous is { } p)
            {
                // 两个非空格字符之间：模型给了几个空格就至少留几个；实际间距明显更宽时按距离补足。
                var distance = (current.Step - p.Step) * PixelsPerStep;
                var expected = (Width(p.Text) + Width(current.Text)) / 2 * height;
                var extra = distance - expected;
                if (extra > 0.6 * height)
                {
                    spaces = Math.Max(spaces, Math.Clamp((int)Math.Round(extra / (0.25 * height)), 2, 8));
                }

                builder.Append(' ', spaces);
            }

            builder.Append(current.Text);
            previous = current;
            spaces = 0;
        }

        return builder.ToString();

        // 字宽占识别输入高度的比例，按真实字符位置量出来的（14 pt 与 9 pt 雅黑一致）：
        // 汉字和全角标点 ≈ 0.7，大写和 m/w ≈ 0.55，小写 ≈ 0.38，i l . : 这类窄字 ≈ 0.18。
        // 实测正常一个空格多出 10–18 像素（≤ 0.38），四个空格的分栏多出 42–46 像素（≥ 0.87），门槛取 0.6。
        static double Width(string text)
        {
            if (text.Length == 0)
            {
                return 0.38;
            }

            var c = text[0];
            if (Text.ScreenTextLayout.IsWide(c))
            {
                return 0.7;
            }

            if (char.IsUpper(c) || c is 'm' or 'w' or '@' or '%')
            {
                return 0.55;
            }

            return c is 'i' or 'l' or 'j' or 't' or 'f' or 'r' or '.' or ',' or ':' or ';' or '\'' or '|' or '!' ? 0.18 : 0.38;
        }
    }

    /// <summary>
    /// 极少数确定的形近字纠正：小字号下 “0x” 开头的十六进制数常被认成 “Ox”。
    /// 只在 “Ox” 后面紧跟至少两个十六进制数字、且前面不是字母时改，普通单词不受影响。
    /// </summary>
    public static string FixHexPrefix(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"(?<![A-Za-z])Ox(?=[0-9A-Fa-f]{2,})", "0x");
}
