using Ta.Core.Imaging;
using Ta.OCR.Engines.Paddle;
using Ta.OCR.Models;

namespace Ta.OCR.Engines;

/// <summary>
/// 内置本地引擎（snapkit O1）：优先 PaddleOCR（<see cref="PaddleOnnxOcrEngine"/>），
/// 模型文件缺失或运行出错时退回 Windows 自带 OCR，保证总能出结果。
/// </summary>
public sealed class BuiltInOcrEngine : IOCRTextEngine
{
    private readonly PaddleOnnxOcrEngine _primary;
    private readonly IOCRTextEngine _fallback;

    public BuiltInOcrEngine(PaddleOnnxOcrEngine? primary = null, IOCRTextEngine? fallback = null)
    {
        _primary = primary ?? new PaddleOnnxOcrEngine();
        _fallback = fallback ?? new WindowsMediaOcrEngine();
    }

    /// <summary>主引擎（供预热和诊断）。</summary>
    public PaddleOnnxOcrEngine Primary => _primary;

    /// <summary>最近一次退回 Windows OCR 的原因（没退回过为 null）。</summary>
    public string? LastFallbackReason { get; private set; }

    /// <inheritdoc />
    public bool IsAvailable => _primary.IsAvailable || _fallback.IsAvailable;

    public void Prewarm() => _primary.Prewarm();

    /// <inheritdoc />
    public async Task<OCRResult> RecognizeAsync(RgbaBitmap image, OCRRecognizeOptions options, CancellationToken cancellationToken)
    {
        if (_primary.IsAvailable)
        {
            try
            {
                return await _primary.RecognizeAsync(image, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                LastFallbackReason = error.Message;
            }
        }
        else
        {
            LastFallbackReason = "缺少 PaddleOCR 模型文件";
        }

        var result = await _fallback.RecognizeAsync(image, options, cancellationToken).ConfigureAwait(false);
        return result with { EngineLabel = "Windows 自带 OCR（备用）" };
    }
}
