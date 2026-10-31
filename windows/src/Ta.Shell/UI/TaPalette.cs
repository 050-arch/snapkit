using System.Drawing;

namespace Ta.Shell.UI;

/// <summary>
/// 品牌调色板。逐字对齐移植参考文档 §12.2（Mac 版 <c>TaPalette</c>，TaPalette.swift:11-18）。
///
/// ⚠️ RGB 值是精确契约，不能「看着差不多」就调整 —— 朱砂是品牌主色，
/// 出现在托盘徽章、结果条拓字、菜单强调项上，改动会被一眼看出。
/// </summary>
public static class TaPalette
{
    /// <summary>ink —— 主文字色 <c>rgb(26, 26, 26)</c> = #1A1A1A。</summary>
    public static readonly Color Ink = Color.FromArgb(255, 26, 26, 26);

    /// <summary>paper —— 面板底色 <c>rgb(250, 246, 238)</c> = #FAF6EE。</summary>
    public static readonly Color Paper = Color.FromArgb(255, 250, 246, 238);

    /// <summary>elevatedPaper —— 徽章底色 <c>rgb(255, 253, 248)</c> = #FFFDF8。</summary>
    public static readonly Color ElevatedPaper = Color.FromArgb(255, 255, 253, 248);

    /// <summary>
    /// 品牌主色。snapkit M6：上游为朱砂 <c>rgb(214, 64, 47)</c>，现为 snapkit 蓝
    /// <c>rgb(0, 110, 230)</c> = #006EE6（与应用图标渐变的深端一致）。字段名沿用上游。
    /// </summary>
    public static readonly Color Cinnabar = Color.FromArgb(255, 0, 110, 230);

    /// <summary>mutedInk —— 次要文字 <c>rgb(104, 100, 94)</c> = #68645E。</summary>
    public static readonly Color MutedInk = Color.FromArgb(255, 104, 100, 94);

    /// <summary>
    /// hairline —— 发丝描边，ink @ 0.10 透明度。
    /// 对应 Mac 版 <c>TaPalette.hairline = ink @ 0.10</c>。
    /// </summary>
    public static readonly Color Hairline = Color.FromArgb(26, 26, 26, 26);

    /// <summary>悬停底色：品牌色 @ 0.07。对应 MenuBarContentView.swift:199。</summary>
    public static readonly Color CinnabarHover = Color.FromArgb(18, 0, 110, 230);

    /// <summary>强调项底色：ink 不透明。对应 MenuBarContentView.swift:198。</summary>
    public static readonly Color InkEmphasis = Color.FromArgb(255, 26, 26, 26);

    /// <summary>强调项描边：品牌色 @ 0.20。对应 MenuBarContentView.swift:205。</summary>
    public static readonly Color CinnabarBorder = Color.FromArgb(51, 0, 110, 230);

    /// <summary>关闭按钮底色：ink @ 0.055。对应 ResultBarView.swift:100。</summary>
    public static readonly Color InkCloseButton = Color.FromArgb(14, 26, 26, 26);

    // ─────────────────────────────────────────────────────────────────────────
    // 品牌
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>产品名（snapkit M6：上游为「拓」）。</summary>
    public const string BrandName = "snapkit";

    /// <summary>英文名。snapkit 中英文同名；保留字段供上游代码引用。</summary>
    public const string BrandEnglishName = "snapkit";

    /// <summary>Tagline。</summary>
    public const string Tagline = "一键截图，信息到手。";

    private static readonly Lazy<Image?> BrandIconImage = new(LoadBrandIcon);

    /// <summary>
    /// 品牌图标（256 px，内嵌资源 snapkit-256.png）。托盘弹层头部、结果条徽章、回退托盘图标都画它
    /// —— 上游在这些位置画单字「拓」，换成英文名后单字徽章放不下。读不到时为 null。
    /// </summary>
    public static Image? BrandIcon => BrandIconImage.Value;

    private static Image? LoadBrandIcon()
    {
        try
        {
            using var stream = typeof(TaPalette).Assembly.GetManifestResourceStream("snapkit.BrandIcon.png");
            return stream is null ? null : new Bitmap(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>以高质量插值把品牌图标画进 <paramref name="bounds"/>。没有图标时返回 false。</summary>
    public static bool DrawBrandIcon(Graphics g, RectangleF bounds)
    {
        if (BrandIcon is not { } icon)
        {
            return false;
        }

        var previous = g.InterpolationMode;
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.DrawImage(icon, bounds);
        g.InterpolationMode = previous;
        return true;
    }

    /// <summary>
    /// 标题字体。对应 Mac 版 <c>.system(.headline, design: .serif, weight: .bold)</c>
    /// （参考文档 §12.3）。
    ///
    /// Windows 上等价的中文衬线粗体是「宋体」族的 <c>SimSun</c>（加粗），
    /// 但对中文而言宋体加粗笔画极细、在 14pt 下可读性差；
    /// 因此这里选 <c>Microsoft YaHei</c> 的粗体作为视觉最接近的替代，
    /// 并在 <see cref="BrandSerifGlyph"/> 单独用宋体渲染「拓」这个单字徽章
    /// （单字、字号大，宋体的衬线感才能体现出来）。
    /// </summary>
    public static Font BrandTitleFont(double size) => new("Microsoft YaHei", (float)size, FontStyle.Bold, GraphicsUnit.Point);

    /// <summary>单字徽章用的衬线体。渲染 38pt 的「拓」与 22×22 的小徽章。</summary>
    public static Font BrandSerifFont(double size) => new("SimSun", (float)size, FontStyle.Bold, GraphicsUnit.Point);

    /// <summary>正文。</summary>
    public static Font BodyFont(double size, FontStyle style = FontStyle.Regular) =>
        new("Microsoft YaHei", (float)size, style, GraphicsUnit.Point);
}
