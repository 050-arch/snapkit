using Ta.OCR.Engines.Paddle;
using Ta.OCR.Text;

namespace Ta.OCR.Tests.Paddle;

/// <summary>snapkit O1：按位置排版，只排版、不改字。</summary>
public sealed class ScreenTextLayoutTests
{
    // 字高 20、行距 30：正常行间空隙 10。
    private static LayoutSegment Seg(string text, double left, double top, double width = 0, double height = 20) =>
        new(text, left, top, width > 0 ? width : ScreenTextLayout.VisualUnits(text) * 8, height);

    [Fact]
    public void 一行一段时按行输出_文字一个字都不改()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("API KEY 不要改成小写", 10, 10),
            Seg("Second LINE", 10, 40),
        });

        Assert.Equal("API KEY 不要改成小写\nSecond LINE", layout.Text);
    }

    [Fact]
    public void 输入顺序打乱也按从上到下从左到右排()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("第三行", 10, 70),
            Seg("右", 300, 10),
            Seg("左", 10, 11),
            Seg("第二行", 10, 40),
        });

        Assert.StartsWith("左", layout.Text);
        Assert.Equal(new[] { "左", "第二行", "第三行" }, layout.Text.Split('\n').Select(l => l.Split(' ')[0]));
        Assert.EndsWith("右", layout.Text.Split('\n')[0]);
    }

    [Fact]
    public void 明显更大的行间空隙插一个空行()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("第一段第一行", 10, 10),
            Seg("第一段第二行", 10, 40),
            Seg("第二段第一行", 10, 90),
            Seg("第二段第二行", 10, 120),
        });

        Assert.Equal("第一段第一行\n第一段第二行\n\n第二段第一行\n第二段第二行", layout.Text);
    }

    [Fact]
    public void 正常行距不插空行()
    {
        var layout = ScreenTextLayout.Build(Enumerable.Range(0, 5).Select(i => Seg($"第{i}行内容", 10, 10 + i * 30)).ToList());

        Assert.DoesNotContain("\n\n", layout.Text);
    }

    [Fact]
    public void 同一行分开的两栏之间按距离补多个空格()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("名称", 10, 10),
            Seg("状态", 200, 10),
        });

        Assert.Matches("^名称 {10,}状态$", layout.Text);
    }

    [Fact]
    public void 紧挨着的两段英文之间至少一个空格_中文不加()
    {
        var english = ScreenTextLayout.Build(new[] { Seg("Hello", 10, 10), Seg("World", 51, 10) });
        var chinese = ScreenTextLayout.Build(new[] { Seg("你好", 10, 10), Seg("世界", 43, 10) });

        Assert.Equal("Hello World", english.Text);
        Assert.Equal("你好世界", chinese.Text);
    }

    [Fact]
    public void 缩进的行保留行首空格()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("• 第一项很长很长", 10, 10),
            Seg("续行", 26, 40),
            Seg("• 第二项", 10, 70),
        });

        var lines = layout.Text.Split('\n');
        Assert.Equal("  续行", lines[1]);
        Assert.StartsWith("•", lines[2]);
    }

    [Fact]
    public void 译文用同一份排版_行数位置不变_缺的段用原文()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("Name", 10, 10),
            Seg("Status", 200, 10),
            Seg("Hello world", 10, 40),
            Seg("https://example.com", 10, 90),
        });

        var translated = layout.Render(new string?[] { "名称", "状态", "你好，世界", null });
        var lines = translated.Split('\n');

        Assert.Equal(layout.Text.Split('\n').Length, lines.Length);
        Assert.Matches("^名称 {10,}状态$", lines[0]);
        Assert.Equal("你好，世界", lines[1]);
        Assert.Equal(string.Empty, lines[2]);
        Assert.Equal("https://example.com", lines[3]);
    }

    [Fact]
    public void 空输入得到空文本() => Assert.Equal(string.Empty, ScreenTextLayout.Build(Array.Empty<LayoutSegment>()).Text);

    [Fact]
    public void Markdown_大字标题_项目符号和编号变列表_其余原样()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("The First Humans", 10, 10, height: 40),
            Seg("Historians rely primarily on documents", 10, 60),
            Seg("• 仓库是私有的", 10, 110),
            Seg("1.解压到 D:\\snapkit", 10, 140),
            Seg("# 不是标题的井号", 10, 170),
        });

        var markdown = layout.RenderMarkdown(Array.Empty<string?>()).Split('\n');

        Assert.Equal("# The First Humans", markdown[0]);
        Assert.Contains("Historians rely primarily on documents", markdown);
        Assert.Contains("- 仓库是私有的", markdown);
        Assert.Contains("1. 解压到 D:\\snapkit", markdown);
        Assert.Contains("\\# 不是标题的井号", markdown);
    }

    [Fact]
    public void Markdown_对齐的多列连续行成为表格()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("名称", 10, 10), Seg("状态", 200, 10),
            Seg("snapkit.exe", 10, 40), Seg("RUN|NING", 200, 40),
            Seg("说明文字", 10, 90),
        });

        var markdown = layout.RenderMarkdown(Array.Empty<string?>());

        Assert.StartsWith("| 名称 | 状态 |\n| --- | --- |\n| snapkit.exe | RUN\\|NING |\n\n说明文字", markdown);
    }

    [Fact]
    public void Tab分列_同一行各段用Tab隔开_空行保留()
    {
        var layout = ScreenTextLayout.Build(new[]
        {
            Seg("名称", 10, 10), Seg("状态", 200, 10),
            Seg("snapkit.exe", 10, 40), Seg("运行中", 200, 40),
            Seg("说明", 30, 90),
        });

        Assert.Equal("名称\t状态\nsnapkit.exe\t运行中\n\n说明", layout.RenderTabbed(Array.Empty<string?>()));
        Assert.Equal("Name\t状态\nsnapkit.exe\t运行中\n\n说明", layout.RenderTabbed(new string?[] { "Name" }));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 0)]
    [InlineData(12, 1)]
    [InlineData(80, 10)]
    [InlineData(10000, ScreenTextLayout.MaximumSpaces)]
    public void 段间空格数(double gap, int expected) => Assert.Equal(expected, ScreenTextLayout.SpacesForGap(gap, 8));

    [Fact]
    public void 汉字和全角符号按两个半角宽计() => Assert.Equal(2 + 2 + 1 + 2, ScreenTextLayout.VisualUnits("中文A："));
}

/// <summary>snapkit O1：DB 检测后处理与 CTC 解码。</summary>
public sealed class PaddlePostProcessTests
{
    [Fact]
    public void 两块分开的高概率区域得到两个外扩后的框()
    {
        const int width = 40, height = 20;
        var map = new float[width * height];
        Fill(map, width, 2, 5, 12, 10, 0.9f);
        Fill(map, width, 25, 5, 35, 10, 0.9f);

        var boxes = TextBoxPostProcess.Extract(map, width, height, 0.3, 0.6, 1.5);

        Assert.Equal(2, boxes.Count);
        var first = boxes.OrderBy(b => b.Left).First();
        Assert.True(first.Left < 2 && first.Right > 13, $"外扩后应包住原区域：{first}");
        Assert.True(first.Top < 5 && first.Bottom > 11);
    }

    [Fact]
    public void 平均概率太低或太小的区域丢弃()
    {
        const int width = 30, height = 10;
        var map = new float[width * height];
        Fill(map, width, 2, 2, 12, 6, 0.4f);   // 过了二值化阈值，但平均概率低于 box_thresh
        Fill(map, width, 20, 2, 21, 8, 0.95f); // 宽只有 2 像素

        Assert.Empty(TextBoxPostProcess.Extract(map, width, height, 0.3, 0.6, 1.5));
    }

    [Fact]
    public void CTC去掉空白和连续重复_最后一类是空格()
    {
        var dictionary = new[] { "a", "b" };
        // 类：0 空白，1 a，2 b，3 空格。序列：a a 空白 a b 空格 b → "aab b"
        var sequence = new[] { 1, 1, 0, 1, 2, 3, 2 };
        var logits = new float[sequence.Length * 4];
        for (var t = 0; t < sequence.Length; t++)
        {
            logits[t * 4 + sequence[t]] = 0.9f;
        }

        var (text, confidence) = CtcDecoder.Decode(logits, sequence.Length, 4, dictionary);

        Assert.Equal("aab b", text);
        Assert.Equal(0.9, confidence, 3);
    }

    [Fact]
    public void 字间距远大于字宽时补空格_正常字距不补()
    {
        // 实测位置（48 高、每步 8 像素）：“设置    快捷键”里 置@6 → 快@16；“SHOW MORE” 里 W@42 → M@48；“到 D” 到@15 → D@21。
        var spaced = new List<(string, int)> { ("设", 2), ("置", 6), (" ", 11), ("快", 16), ("捷", 20) };
        var tight = new List<(string, int)> { ("这", 2), ("一", 6), ("行", 11), ("，", 44 - 33), ("用", 50 - 33) };
        var word = new List<(string, int)> { ("O", 39), ("W", 42), (" ", 45), ("M", 48) };
        var mixed = new List<(string, int)> { ("到", 15), (" ", 19), ("D", 21) };

        Assert.Equal("设置    快捷", CtcDecoder.RestoreWideGaps(spaced, 48));
        Assert.Equal("这一行，用", CtcDecoder.RestoreWideGaps(tight, 48));
        Assert.Equal("OW M", CtcDecoder.RestoreWideGaps(word, 48));
        Assert.Equal("到 D", CtcDecoder.RestoreWideGaps(mixed, 48));
    }

    [Theory]
    [InlineData("Error OxC00D3E85", "Error 0xC00D3E85")]
    [InlineData("Ox1F", "0x1F")]
    [InlineData("Oxford", "Oxford")]
    [InlineData("BOxFF", "BOxFF")]
    public void 十六进制前缀Ox纠正为0x(string input, string expected) => Assert.Equal(expected, CtcDecoder.FixHexPrefix(input));

    private static void Fill(float[] map, int width, int x0, int y0, int x1, int y1, float value)
    {
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                map[y * width + x] = value;
            }
        }
    }
}
