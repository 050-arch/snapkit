using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ta.AI;
using Dom = Ta.Settings.Core;

namespace Ta.Settings.Services;

/// <summary>
/// snapkit：「测试并保存 / 测试连接」的真实实现 —— 真的发请求到模型服务。
/// 上游设置窗这里是假实现（只检查模型名是否填写），填错 Key 也会显示「已连通」。
///
/// 按档案的 Provider 种类走 Ta.AI 的四套协议（OpenAI 兼容 / Azure / Claude / Gemini），
/// 与主程序截图时使用的客户端完全相同。API Key 从 <see cref="IProviderStore"/> 读
/// （测试前 ModelsPage 已先持久化草稿）。
/// </summary>
public sealed class ProviderConnectionTests : IRecognitionService, ITranslationService
{
    /// <summary>测试图上的文字；视觉模型应能读出来。</summary>
    public const string TestImageText = "SNAPKIT 2026";

    private readonly IProviderStore _providers;
    private readonly MultimodalProviderClient _vision;
    private readonly TranslationProviderClient _text;

    /// <param name="providers">读 API Key。</param>
    /// <param name="httpClient">不传则新建；测试注入 mock handler。</param>
    public ProviderConnectionTests(IProviderStore providers, HttpClient? httpClient = null)
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        var http = httpClient ?? new HttpClient();
        _vision = new MultimodalProviderClient(http);
        _text = new TranslationProviderClient(http);
    }

    /// <inheritdoc />
    public Task<ConnectionTestResult> TestConnectionAsync(
        Dom.AiProviderProfile profile,
        CancellationToken cancellationToken = default) => TestVisionAsync(profile, cancellationToken);

    /// <inheritdoc />
    public Task<ConnectionTestResult> TestVisionModelAsync(
        Dom.AiProviderProfile profile,
        CancellationToken cancellationToken = default) => TestVisionAsync(profile, cancellationToken);

    /// <inheritdoc />
    public async Task<ConnectionTestResult> TestTextModelAsync(
        Dom.AiProviderProfile profile,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profile.TextModel))
        {
            return new ConnectionTestResult(false, "请填写文字模型，截图翻译需要同时使用文字与视觉模型。");
        }

        if (ApiKeyFor(profile) is not { } apiKey)
        {
            return new ConnectionTestResult(false, "请粘贴 API Key。");
        }

        try
        {
            var reply = await _text
                .TestConnectionAsync(profile.BaseUrl, profile.TextModel, apiKey, ToVision(profile.ProviderKind), cancellationToken)
                .ConfigureAwait(false);
            return new ConnectionTestResult(true, reply);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return new ConnectionTestResult(false, Describe(error));
        }
    }

    private async Task<ConnectionTestResult> TestVisionAsync(
        Dom.AiProviderProfile profile,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(profile.VisionModel))
        {
            return new ConnectionTestResult(false, "请填写一个支持图片输入的视觉模型。");
        }

        if (ApiKeyFor(profile) is not { } apiKey)
        {
            return new ConnectionTestResult(false, "请粘贴 API Key。");
        }

        try
        {
            var image = RenderTestImageJpeg();
            var reply = await _vision
                .RecognizeAsync(
                    ToVision(profile.ProviderKind),
                    profile.BaseUrl,
                    profile.VisionModel,
                    apiKey,
                    image,
                    MultimodalConnectionTest.Prompt,
                    "image/jpeg",
                    cancellationToken)
                .ConfigureAwait(false);
            return new ConnectionTestResult(true, reply);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return new ConnectionTestResult(false, Describe(error));
        }
    }

    private string? ApiKeyFor(Dom.AiProviderProfile profile)
    {
        var key = _providers.ApiKey(profile.Id);
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }

    /// <summary>网络层异常换成用户能看懂的话；Ta.AI 自己的异常 Message 已是界面文案。</summary>
    internal static string Describe(Exception error) => error switch
    {
        TaskCanceledException or TimeoutException => "连接超时，请检查网络或 Base URL。",
        HttpRequestException http => $"无法连接到模型服务：{http.Message}",
        _ => error.Message,
    };

    internal static VisionProviderKind ToVision(Dom.ProviderKind kind) => kind switch
    {
        Dom.ProviderKind.AzureOpenAI => VisionProviderKind.AzureOpenAI,
        Dom.ProviderKind.Anthropic => VisionProviderKind.Anthropic,
        Dom.ProviderKind.GoogleGemini => VisionProviderKind.GoogleGemini,
        _ => VisionProviderKind.OpenAICompatible,
    };

    /// <summary>白底黑字的测试图（JPEG），与 Mac 版连接测试图同一思路：读出图上的英文和数字。</summary>
    public static byte[] RenderTestImageJpeg()
    {
        // WPF 绘制要求 STA；从线程池调用时换一条临时 STA 线程。
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return RenderOnSta();
        }

        byte[]? result = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = RenderOnSta();
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result ?? throw new InvalidOperationException("生成测试图失败。", failure);
    }

    private static byte[] RenderOnSta()
    {
        const int width = 480;
        const int height = 160;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            var text = new FormattedText(
                TestImageText,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                56,
                Brushes.Black,
                1.0);
            context.DrawText(text, new Point((width - text.Width) / 2, (height - text.Height) / 2));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
