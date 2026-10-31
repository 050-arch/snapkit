namespace Ta.Shell.Orchestration;

/// <summary>结果窗与复制用的文字格式（snapkit O2）。</summary>
public enum ResultTextFormat
{
    /// <summary>纯文本：与截图逐行一致（默认，粘到哪里都不变形）。</summary>
    Plain,

    /// <summary>Markdown：标题、列表、表格带标记（Notion / Obsidian / 飞书）。</summary>
    Markdown,

    /// <summary>Tab 分列：同一行各栏用 Tab 隔开（Excel / 表格软件）。</summary>
    Tabbed,
}

/// <summary>
/// 同一份结果的几种写法（snapkit O2）。没有版面信息的结果（AI 识图、整段翻译、报错）只有纯文本，
/// 结果窗此时不显示格式切换。
/// </summary>
public sealed record ResultTexts(string Plain, string? Markdown = null, string? Tabbed = null)
{
    public const string PlainRaw = "plain";
    public const string MarkdownRaw = "markdown";
    public const string TabbedRaw = "tabbed";

    public bool HasAlternatives => Markdown is not null || Tabbed is not null;

    /// <summary>取某种格式；这份结果没有该格式时退回纯文本。</summary>
    public string For(ResultTextFormat format) => format switch
    {
        ResultTextFormat.Markdown => Markdown ?? Plain,
        ResultTextFormat.Tabbed => Tabbed ?? Plain,
        _ => Plain,
    };

    /// <summary>上下两份结果拼成一份（译文在上、原文在下），每种格式各自拼接。</summary>
    public static ResultTexts Stack(ResultTexts top, ResultTexts bottom, string divider)
    {
        string Join(string? a, string? b) => a + "\n\n" + divider + "\n\n" + b;
        return new ResultTexts(
            Join(top.Plain, bottom.Plain),
            top.Markdown is null || bottom.Markdown is null ? null : Join(top.Markdown, bottom.Markdown),
            top.Tabbed is null || bottom.Tabbed is null ? null : Join(top.Tabbed, bottom.Tabbed));
    }

    public static ResultTextFormat ParseFormat(string? raw) => raw switch
    {
        MarkdownRaw => ResultTextFormat.Markdown,
        TabbedRaw => ResultTextFormat.Tabbed,
        _ => ResultTextFormat.Plain,
    };

    public static string Raw(ResultTextFormat format) => format switch
    {
        ResultTextFormat.Markdown => MarkdownRaw,
        ResultTextFormat.Tabbed => TabbedRaw,
        _ => PlainRaw,
    };

    /// <summary>按位置排版的结果 → 三种写法。<paramref name="texts"/> 为 null 时用排版里的原文。</summary>
    public static ResultTexts FromLayout(Ta.OCR.Text.ScreenTextLayout layout, IReadOnlyList<string?>? texts = null)
    {
        var values = texts ?? Array.Empty<string?>();
        return new ResultTexts(layout.Render(values), layout.RenderMarkdown(values), layout.RenderTabbed(values));
    }
}
