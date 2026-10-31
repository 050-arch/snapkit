using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ta.OCR.Models;
using Ta.OCR.Text;

namespace Ta.OCR.Engines.Oxr;

/// <summary>OXR 返回的一个版面块（像素坐标，原点左上）。</summary>
public sealed record OxrBlock(int Index, string Type, double Left, double Top, double Right, double Bottom, string Content, string Format);

/// <summary>
/// OXR 文档解析服务客户端（snapkit O1，可选的“文档模式”）。
///
/// OXR（SoMark，https://github.com/SoMarkAI/OXR）是文档解析模型，擅长整页文档、表格、公式；
/// 必须跑在服务器上（Linux + 24 GB 显存）。snapkit 只做客户端：把本次框选的 PNG 发到用户配置的
/// <c>{baseUrl}/parse/sync</c>，取 JSON 里带坐标的块。
///
/// SoMark 的免费公共接口（<see cref="FreeBaseUrl"/>）不需要注册，但会排队、不保证稳定，也没有隐私说明，
/// 设置页只在用户明确确认后才填入它。
/// </summary>
public sealed class OxrDocumentClient
{
    public const string FreeBaseUrl = "https://free-oxr.somark.ai/api/v1";

    /// <summary>免费接口不校验 Key，官方示例用 <c>dummy</c>。</summary>
    public const string FreeApiKey = "dummy";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private readonly HttpClient _http;

    public OxrDocumentClient(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = Timeout };
    }

    public async Task<IReadOnlyList<OxrBlock>> ParseAsync(string baseUrl, string apiKey, byte[] png, CancellationToken cancellationToken)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed + "/parse/sync", UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("请先在「设置 → 识别」填写 OXR 服务地址，例如 http://127.0.0.1:8000/api/v1。");
        }

        using var form = new MultipartFormDataContent
        {
            { new StringContent(string.IsNullOrWhiteSpace(apiKey) ? FreeApiKey : apiKey.Trim()), "api_key" },
            { new StringContent("json"), "output_formats" },
        };
        var file = new ByteArrayContent(png);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "snapkit.png");

        using var response = await _http.PostAsync(endpoint, form, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"OXR 服务返回 {(int)response.StatusCode}：{Shorten(body)}");
        }

        return ParseResponse(body);
    }

    /// <summary>解析 <c>/parse/sync</c> 的 JSON（纯函数，可单测）。<c>code</c> 非 0 时抛出服务端的说明。</summary>
    public static IReadOnlyList<OxrBlock> ParseResponse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0)
        {
            var message = root.TryGetProperty("message", out var m) ? m.GetString() : null;
            throw new InvalidOperationException($"OXR 识别失败：{message ?? "未知错误"}");
        }

        var blocks = new List<OxrBlock>();
        if (!TryGet(root, out var pages, "data", "result", "outputs", "json", "pages") || pages.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("OXR 返回里没有版面结果（data.result.outputs.json.pages）。");
        }

        var pageTop = 0.0;
        foreach (var page in pages.EnumerateArray())
        {
            var pageHeight = TryGet(page, out var size, "page_size") && size.TryGetProperty("h", out var h) ? h.GetDouble() : 0;
            if (page.TryGetProperty("blocks", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in items.EnumerateArray())
                {
                    var bbox = block.TryGetProperty("bbox", out var b) && b.ValueKind == JsonValueKind.Array
                        ? b.EnumerateArray().Select(v => v.GetDouble()).ToArray()
                        : Array.Empty<double>();
                    if (bbox.Length < 4)
                    {
                        continue;
                    }

                    blocks.Add(new OxrBlock(
                        blocks.Count,
                        block.TryGetProperty("type", out var type) ? type.GetString() ?? "Text" : "Text",
                        bbox[0], bbox[1] + pageTop, bbox[2], bbox[3] + pageTop,
                        block.TryGetProperty("content", out var content) ? content.GetString() ?? string.Empty : string.Empty,
                        block.TryGetProperty("format", out var format) ? format.GetString() ?? "text" : "text"));
                }
            }

            pageTop += pageHeight;
        }

        return blocks;
    }

    /// <summary>
    /// 块 → <see cref="OCRResult"/>：图片块丢掉，表格（HTML）转成每行一行、单元格用 Tab 分隔，
    /// 其余块原文照用；再按坐标排版（<see cref="ScreenTextLayout"/>）。
    /// </summary>
    public static OCRResult ToResult(IReadOnlyList<OxrBlock> blocks, int width, int height, IReadOnlyList<string> languages)
    {
        // 实测 OXR 会把界面截图整块判成表格，同时又把其中几行作为正文再给一遍：中心落在表格里的非表格块丢掉，免得重复。
        var tables = blocks.Where(b => b.Type == "Table").ToList();
        bool InsideTable(OxrBlock b) => b.Type != "Table" && tables.Any(t =>
            (b.Left + b.Right) / 2 >= t.Left && (b.Left + b.Right) / 2 <= t.Right
            && (b.Top + b.Bottom) / 2 >= t.Top && (b.Top + b.Bottom) / 2 <= t.Bottom);

        var kept = blocks
            .Where(b => b.Type is not ("Picture" or "Page-header" or "Page-footer") && !InsideTable(b))
            .Select(b => (Block: b, Text: b.Format == "html" || b.Content.Contains("<table", StringComparison.OrdinalIgnoreCase)
                ? TableToText(b.Content)
                : b.Content.Trim()))
            .Where(x => x.Text.Length > 0)
            .ToList();

        var layout = ScreenTextLayout.Build(kept
            .Select(x => new LayoutSegment(x.Text, x.Block.Left, x.Block.Top, x.Block.Right - x.Block.Left, x.Block.Bottom - x.Block.Top))
            .ToList());

        var lines = layout.Rows
            .SelectMany(row => row.Items)
            .Select(item => kept[item.Segment])
            .Select(x => new OCRTextLine(x.Text, 1, NormalizedRect.FromImagePixels(
                x.Block.Left, x.Block.Top, x.Block.Right - x.Block.Left, x.Block.Bottom - x.Block.Top,
                Math.Max(1, width), Math.Max(1, height))))
            .ToList();
        var text = layout.Text;
        var isTable = kept.Any(x => x.Block.Type == "Table");

        return new OCRResult(
            text,
            isTable ? CaptureContentType.Table : new ContentClassifier().Classify(text),
            confidence: lines.Count == 0 ? 0 : 1,
            languages: languages,
            document: lines.Count == 0 ? OCRDocumentLayout.Empty : new OCRDocumentLayout(new[] { new OCRDocumentBlock(lines) }, Array.Empty<OCRTable>()),
            engine: OCREnginePreference.Oxr)
        {
            EngineLabel = "OXR 文档模式",
            // 表格块在 Markdown 里写成 Markdown 表格，其余同排版。
            MarkdownText = layout.RenderMarkdown(kept
                .Select(x => (string?)(x.Block.Type == "Table" ? TabbedToMarkdownTable(x.Text) : null))
                .ToList()),
            TabbedText = text,
        };
    }

    /// <summary>Tab 分列的表格文字 → Markdown 表格（首行作表头）。</summary>
    public static string TabbedToMarkdownTable(string tabbed)
    {
        var rows = tabbed.Split('\n').Select(row => row.Split('\t').Select(cell => cell.Replace("|", "\\|")).ToArray()).ToList();
        if (rows.Count == 0)
        {
            return tabbed;
        }

        var columns = rows.Max(row => row.Length);
        var lines = rows.Select(row => "| " + string.Join(" | ", row.Concat(Enumerable.Repeat(string.Empty, columns - row.Length))) + " |").ToList();
        lines.Insert(1, "|" + string.Concat(Enumerable.Repeat(" --- |", columns)));
        return string.Join("\n", lines);
    }

    /// <summary>HTML 表格 → 每行一行，单元格之间一个 Tab（粘到表格软件里正好分列）。</summary>
    public static string TableToText(string html)
    {
        var rows = Regex.Matches(html, @"<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
            .Select(row => Regex.Matches(row.Groups[1].Value, @"<t[dh][^>]*>(.*?)</t[dh]>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
                .Select(cell => WebUtility.HtmlDecode(Regex.Replace(cell.Groups[1].Value, "<[^>]+>", string.Empty)).Trim()))
            .Select(cells => string.Join("\t", cells))
            .Where(row => row.Length > 0)
            .ToList();
        return rows.Count > 0
            ? string.Join("\n", rows)
            : WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")).Trim();
    }

    private static bool TryGet(JsonElement element, out JsonElement value, params string[] path)
    {
        value = element;
        foreach (var name in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out value))
            {
                return false;
            }
        }

        return true;
    }

    private static string Shorten(string text) => text.Length <= 200 ? text : text[..200] + "…";
}
