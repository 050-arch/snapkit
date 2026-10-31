namespace Ta.Settings.Brand;

/// <summary>
/// 品牌常量。对应 macOS <c>TaBrand</c>（TaDesignSystem.swift:3-9）与参考文档 §12.1。
/// </summary>
public static class TaBrand
{
    /// <summary>产品名（snapkit M6：上游为「拓」）。</summary>
    public const string Name = "snapkit";

    /// <summary>英文名。snapkit 中英文同名；保留字段供上游代码引用。</summary>
    public const string EnglishName = "snapkit";

    /// <summary>Tagline。</summary>
    public const string Tagline = "一键截图，信息到手。";

    /// <summary>一句话描述。</summary>
    public const string ProductDescription = "截图、识别、翻译与标注，一步完成";
}
