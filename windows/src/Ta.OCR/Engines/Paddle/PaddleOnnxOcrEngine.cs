using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Ta.Core.Imaging;
using Ta.OCR.Models;
using Ta.OCR.Text;

namespace Ta.OCR.Engines.Paddle;

/// <summary>识别出的一段文字（原图像素坐标）。</summary>
public readonly record struct RecognizedSegment(string Text, double Confidence, PixelBox Box);

/// <summary>
/// 内置本地识别引擎（snapkit O1）：PaddleOCR 的检测 + 识别模型，经 ONNX Runtime 在 CPU 上运行。
///
/// 取代 Windows 自带 OCR 作为默认引擎：中文识别准确得多，汉字之间不插空格，字母大小写、标点、
/// 网址原样输出。识别结果按位置排版（<see cref="ScreenTextLayout"/>），换行、缩进、空行、分栏与原图一致。
///
/// 流程：
/// <list type="number">
///   <item>检测：图像（BGR，ImageNet 均值方差归一化）缩放到 32 的倍数 → 概率图 → <see cref="TextBoxPostProcess"/>；</item>
///   <item>识别：每个框裁出来缩放到高 48，(x/255 − 0.5)/0.5 归一化，按宽度分批 → <see cref="CtcDecoder"/>；</item>
///   <item>竖排的窄高框先逆时针转 90° 再识别。</item>
/// </list>
/// 两个 InferenceSession 加载一次后常驻（首次识别约多 0.3 秒加载）。
/// </summary>
public sealed class PaddleOnnxOcrEngine : IOCRTextEngine, IDisposable
{
    /// <summary>检测输入的长边上限：再大 CPU 耗时上升明显，截图里的字也足够大。</summary>
    public const int MaximumDetectionSide = 2560;

    /// <summary>小图放大到长边至少这么大再检测，小字更容易检出。</summary>
    public const int MinimumDetectionSide = 960;

    /// <summary>识别输入高度（PP-OCR 识别模型固定 48）。</summary>
    public const int RecognitionHeight = 48;

    private const int RecognitionBatchSize = 8;
    private const int EdgePadding = 10;

    private static readonly float[] DetectionMean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] DetectionStd = { 0.229f, 0.224f, 0.225f };

    private readonly PaddleOcrModelSet _models;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _loadLock = new();
    private InferenceSession? _detector;
    private InferenceSession? _recognizer;
    private string[]? _dictionary;

    public PaddleOnnxOcrEngine(PaddleOcrModelSet? models = null)
    {
        _models = models ?? PaddleOcrModelSet.Default();
    }

    /// <summary>显示名，例如“PP-OCRv5 本地识别”。</summary>
    public string DisplayName => $"{_models.Name} 本地识别";

    /// <inheritdoc />
    public bool IsAvailable => _models.FilesExist;

    /// <summary>后台预先加载模型，第一次截图识别时不用再等。</summary>
    public void Prewarm()
    {
        if (IsAvailable)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    EnsureLoaded();
                }
                catch (Exception)
                {
                    // 预热失败不影响之后正常识别时再报错。
                }
            });
        }
    }

    /// <inheritdoc />
    public async Task<OCRResult> RecognizeAsync(RgbaBitmap image, OCRRecognizeOptions options, CancellationToken cancellationToken)
    {
        var segments = await RecognizeSegmentsAsync(image, cancellationToken).ConfigureAwait(false);
        return BuildResult(segments, image.Width, image.Height, options);
    }

    /// <summary>只识别，不排版：每段文字及其像素位置。</summary>
    public async Task<IReadOnlyList<RecognizedSegment>> RecognizeSegmentsAsync(RgbaBitmap image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!IsAvailable)
        {
            throw new InvalidOperationException($"找不到识别模型（{Path.GetDirectoryName(_models.DetectionModelPath)}）。");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => RecognizeCore(image, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>把识别段排版成 <see cref="OCRResult"/>：正文是 1:1 排版文字，文档行带 Mac 约定的归一化坐标。</summary>
    public OCRResult BuildResult(IReadOnlyList<RecognizedSegment> segments, int width, int height, OCRRecognizeOptions options)
    {
        var layout = ScreenTextLayout.Build(segments
            .Select(s => new LayoutSegment(s.Text, s.Box.Left, s.Box.Top, s.Box.Width, s.Box.Height))
            .ToList());
        var text = layout.Text;
        if (options.MergeWrappedLines)
        {
            text = new OCRTextNormalizer().Normalize(text, mergeWrappedLines: true);
        }

        // 文档行按排版顺序（逐行、行内从左到右），坐标换成 Mac 约定（左下原点、Y 向上）。
        var lines = layout.Rows
            .SelectMany(row => row.Items)
            .Select(item => segments[item.Segment])
            .Select(s => new OCRTextLine(
                s.Text,
                s.Confidence,
                NormalizedRect.FromImagePixels(s.Box.Left, s.Box.Top, s.Box.Width, s.Box.Height, width, height)))
            .ToList();

        var document = lines.Count == 0
            ? OCRDocumentLayout.Empty
            : new OCRDocumentLayout(new[] { new OCRDocumentBlock(lines) }, Array.Empty<OCRTable>());
        var confidence = lines.Count == 0 ? 0 : lines.Average(line => line.Confidence);

        return new OCRResult(
            text: text,
            contentType: new ContentClassifier().Classify(text),
            confidence: confidence,
            languages: options.Languages,
            document: document,
            engine: OCREnginePreference.AppleVision)
        {
            EngineLabel = DisplayName,
            MarkdownText = layout.RenderMarkdown(Array.Empty<string?>()),
            TabbedText = layout.RenderTabbed(Array.Empty<string?>()),
        };
    }

    /// <summary>最近一次识别的耗时分解（诊断日志用）。</summary>
    public string LastTiming { get; private set; } = string.Empty;

    private List<RecognizedSegment> RecognizeCore(RgbaBitmap image, CancellationToken cancellationToken)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        EnsureLoaded();
        var loaded = clock.ElapsedMilliseconds;
        var boxes = Detect(image);
        var detected = clock.ElapsedMilliseconds;
        cancellationToken.ThrowIfCancellationRequested();
        var segments = Recognize(image, boxes, cancellationToken);
        LastTiming = $"{image.Width}x{image.Height} 加载 {loaded} ms · 检测 {detected - loaded} ms（{boxes.Count} 框）"
                     + $" · 识别 {clock.ElapsedMilliseconds - detected} ms";
        return segments;
    }

    private void EnsureLoaded()
    {
        if (_recognizer is not null)
        {
            return;
        }

        lock (_loadLock)
        {
            if (_recognizer is not null)
            {
                return;
            }

            var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                // 默认的内存池只借不还：每张图大小不同，池子越攒越大（几张图就 2 GB），snapkit 又常驻。
                EnableCpuMemArena = false,
                // 截图识别是短促的一次性任务：留几个核给前台程序，不把整台机器占满。
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            };

            // 字典按原样读：每行一个字符，第一行可能就是全角空格，不能 Trim。
            _dictionary = File.ReadAllText(_models.DictionaryPath)
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Split('\n')
                .ToArray();
            if (_dictionary.Length > 0 && _dictionary[^1].Length == 0)
            {
                _dictionary = _dictionary[..^1];
            }

            _detector = new InferenceSession(_models.DetectionModelPath, options);
            _recognizer = new InferenceSession(_models.RecognitionModelPath, options);
        }
    }

    // ── 检测 ─────────────────────────────────────────────────────────────

    private List<PixelBox> Detect(RgbaBitmap image)
    {
        // 四周补一圈与边缘同色的边：贴着选区边缘的字也能被检出。
        var (fillR, fillG, fillB) = BorderColor(image);
        var paddedWidth = image.Width + EdgePadding * 2;
        var paddedHeight = image.Height + EdgePadding * 2;

        var longSide = Math.Max(paddedWidth, paddedHeight);
        var scale = longSide < MinimumDetectionSide
            ? Math.Min(2.0, (double)MinimumDetectionSide / longSide)
            : Math.Min(1.0, (double)MaximumDetectionSide / longSide);
        var inputWidth = Math.Max(32, (int)Math.Round(paddedWidth * scale / 32) * 32);
        var inputHeight = Math.Max(32, (int)Math.Round(paddedHeight * scale / 32) * 32);
        var scaleX = (double)inputWidth / paddedWidth;
        var scaleY = (double)inputHeight / paddedHeight;

        var tensor = new DenseTensor<float>(new[] { 1, 3, inputHeight, inputWidth });
        var data = tensor.Buffer.Span;
        var plane = inputWidth * inputHeight;
        var pixels = image.Pixels;
        for (var y = 0; y < inputHeight; y++)
        {
            var sourceY = (y + 0.5) / scaleY - 0.5 - EdgePadding;
            for (var x = 0; x < inputWidth; x++)
            {
                var sourceX = (x + 0.5) / scaleX - 0.5 - EdgePadding;
                double r, g, b;
                if (sourceX < -0.5 || sourceY < -0.5 || sourceX > image.Width - 0.5 || sourceY > image.Height - 0.5)
                {
                    (r, g, b) = (fillR, fillG, fillB);
                }
                else
                {
                    (r, g, b) = Bilinear(pixels, image.Width, image.Height, sourceX, sourceY);
                }

                var o = y * inputWidth + x;
                // PaddleOCR 以 BGR 读图，再按 hwc 顺序套这组均值方差。
                data[o] = (float)((b / 255.0 - DetectionMean[0]) / DetectionStd[0]);
                data[plane + o] = (float)((g / 255.0 - DetectionMean[1]) / DetectionStd[1]);
                data[2 * plane + o] = (float)((r / 255.0 - DetectionMean[2]) / DetectionStd[2]);
            }
        }

        var inputName = _detector!.InputMetadata.Keys.First();
        using var outputs = _detector.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
        var map = outputs.First().AsTensor<float>();
        var mapHeight = map.Dimensions[^2];
        var mapWidth = map.Dimensions[^1];
        var probabilities = map is DenseTensor<float> dense ? dense.Buffer.Span : map.ToArray();

        var boxes = TextBoxPostProcess.Extract(
            probabilities, mapWidth, mapHeight, _models.BinaryThreshold, _models.BoxThreshold, _models.UnclipRatio);

        // 检测图坐标 → 原图坐标（去掉补边），夹在图内。
        var toOriginalX = (double)paddedWidth / mapWidth;
        var toOriginalY = (double)paddedHeight / mapHeight;
        return boxes
            .Select(box => new PixelBox(
                Math.Clamp(box.Left * toOriginalX - EdgePadding, 0, image.Width),
                Math.Clamp(box.Top * toOriginalY - EdgePadding, 0, image.Height),
                Math.Clamp(box.Right * toOriginalX - EdgePadding, 0, image.Width),
                Math.Clamp(box.Bottom * toOriginalY - EdgePadding, 0, image.Height)))
            .Where(box => box.Width >= 2 && box.Height >= 2)
            .ToList();
    }

    // ── 识别 ─────────────────────────────────────────────────────────────

    /// <summary>识别裁剪时上下各多留框高的这个比例：下划线、g/y 的下伸部分常落在检测框外沿，被裁掉就认错。</summary>
    public const double RecognitionVerticalMargin = 0.1;

    private List<RecognizedSegment> Recognize(RgbaBitmap image, List<PixelBox> boxes, CancellationToken cancellationToken)
    {
        var crops = boxes
            .Select(box =>
            {
                var margin = box.Height * RecognitionVerticalMargin;
                return box with { Top = Math.Max(0, box.Top - margin), Bottom = Math.Min(image.Height, box.Bottom + margin) };
            })
            .Select(box => (Box: box, Vertical: box.Height >= box.Width * 1.5 && box.Height > RecognitionHeight * 0.75))
            .Select(c => (c.Box, c.Vertical, Width: TargetWidth(c.Vertical ? c.Box.Height : c.Box.Width, c.Vertical ? c.Box.Width : c.Box.Height)))
            .ToList();

        var results = new RecognizedSegment?[crops.Count];
        var order = Enumerable.Range(0, crops.Count).OrderBy(i => crops[i].Width).ToList();
        var inputName = _recognizer!.InputMetadata.Keys.First();

        for (var start = 0; start < order.Count; start += RecognitionBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = order.Skip(start).Take(RecognitionBatchSize).ToList();
            var batchWidth = batch.Max(i => crops[i].Width);

            // 批内右侧补 0（归一化后的中灰），与 PaddleOCR 的 RecResizeImg 一致。
            var tensor = new DenseTensor<float>(new[] { batch.Count, 3, RecognitionHeight, batchWidth });
            var data = tensor.Buffer.Span;
            for (var n = 0; n < batch.Count; n++)
            {
                var crop = crops[batch[n]];
                FillRecognitionInput(image, crop.Box, crop.Vertical, crop.Width, batchWidth,
                    data.Slice(n * 3 * RecognitionHeight * batchWidth, 3 * RecognitionHeight * batchWidth));
            }

            using var outputs = _recognizer.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
            var output = outputs.First().AsTensor<float>();
            var steps = output.Dimensions[1];
            var classes = output.Dimensions[2];
            var values = output is DenseTensor<float> dense ? dense.Buffer.Span : output.ToArray();

            for (var n = 0; n < batch.Count; n++)
            {
                var (characters, confidence) = CtcDecoder.DecodeWithPositions(
                    values.Slice(n * steps * classes, steps * classes), steps, classes, _dictionary!);
                var text = CtcDecoder.FixHexPrefix(CtcDecoder.RestoreWideGaps(characters, RecognitionHeight));
                var trimmed = text.Trim();
                if (trimmed.Length > 0)
                {
                    results[batch[n]] = new RecognizedSegment(trimmed, confidence, crops[batch[n]].Box);
                }
            }
        }

        return results.Where(r => r is not null).Select(r => r!.Value).ToList();
    }

    private static int TargetWidth(double width, double height) =>
        Math.Clamp((int)Math.Ceiling(width * RecognitionHeight / Math.Max(1, height)), 16, 3200);

    /// <summary>裁出一个框，缩放到 48 高（竖排先逆时针转 90°），写进 [3, 48, batchWidth] 的输入。</summary>
    private static void FillRecognitionInput(
        RgbaBitmap image, PixelBox box, bool vertical, int width, int batchWidth, Span<float> target)
    {
        var plane = RecognitionHeight * batchWidth;
        target.Clear();
        var sourceWidth = box.Width;
        var sourceHeight = box.Height;

        for (var y = 0; y < RecognitionHeight; y++)
        {
            for (var x = 0; x < width; x++)
            {
                double sx, sy;
                if (!vertical)
                {
                    sx = box.Left + (x + 0.5) * sourceWidth / width - 0.5;
                    sy = box.Top + (y + 0.5) * sourceHeight / RecognitionHeight - 0.5;
                }
                else
                {
                    // 逆时针转 90°：输出的 x 沿原框自下而上，输出的 y 沿原框自左向右。
                    sx = box.Left + (y + 0.5) * sourceWidth / RecognitionHeight - 0.5;
                    sy = box.Bottom - (x + 0.5) * sourceHeight / width - 0.5;
                }

                var (r, g, b) = Bilinear(image.Pixels, image.Width, image.Height, sx, sy);
                var o = y * batchWidth + x;
                target[o] = (float)(b / 127.5 - 1);
                target[plane + o] = (float)(g / 127.5 - 1);
                target[2 * plane + o] = (float)(r / 127.5 - 1);
            }
        }
    }

    // ── 像素工具 ─────────────────────────────────────────────────────────

    private static (double R, double G, double B) Bilinear(byte[] pixels, int width, int height, double x, double y)
    {
        x = Math.Clamp(x, 0, width - 1);
        y = Math.Clamp(y, 0, height - 1);
        var x0 = (int)x;
        var y0 = (int)y;
        var x1 = Math.Min(x0 + 1, width - 1);
        var y1 = Math.Min(y0 + 1, height - 1);
        var fx = x - x0;
        var fy = y - y0;

        var i00 = (y0 * width + x0) * 4;
        var i10 = (y0 * width + x1) * 4;
        var i01 = (y1 * width + x0) * 4;
        var i11 = (y1 * width + x1) * 4;

        double Channel(int c) =>
            (pixels[i00 + c] * (1 - fx) + pixels[i10 + c] * fx) * (1 - fy)
            + (pixels[i01 + c] * (1 - fx) + pixels[i11 + c] * fx) * fy;

        return (Channel(0), Channel(1), Channel(2));
    }

    /// <summary>四条边像素的平均色，用来补边。</summary>
    private static (double R, double G, double B) BorderColor(RgbaBitmap image)
    {
        double r = 0, g = 0, b = 0;
        var count = 0;
        void Add(int x, int y)
        {
            var i = (y * image.Width + x) * 4;
            r += image.Pixels[i];
            g += image.Pixels[i + 1];
            b += image.Pixels[i + 2];
            count++;
        }

        for (var x = 0; x < image.Width; x++)
        {
            Add(x, 0);
            Add(x, image.Height - 1);
        }

        for (var y = 0; y < image.Height; y++)
        {
            Add(0, y);
            Add(image.Width - 1, y);
        }

        return count == 0 ? (255, 255, 255) : (r / count, g / count, b / count);
    }

    public void Dispose()
    {
        _detector?.Dispose();
        _recognizer?.Dispose();
        _gate.Dispose();
    }
}
