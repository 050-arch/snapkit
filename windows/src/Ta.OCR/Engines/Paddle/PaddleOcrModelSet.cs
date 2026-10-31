namespace Ta.OCR.Engines.Paddle;

/// <summary>
/// 一套 PaddleOCR ONNX 模型（snapkit O1）：检测模型 + 识别模型 + 字典，以及该代模型官方配置里的后处理阈值。
///
/// 模型来自 RapidOCR 的模型托管仓库（ModelScope <c>RapidAI/RapidOCR</c>，Apache-2.0），
/// 是 PaddleOCR 官方权重的 ONNX 转换版。阈值逐字取自各模型 <c>inference.yml</c> 的 <c>PostProcess</c>。
/// </summary>
public sealed record PaddleOcrModelSet
{
    /// <summary>随程序发布的模型目录：exe 旁边的 <c>ocr-models</c>。</summary>
    public const string DefaultFolderName = "ocr-models";

    public required string Name { get; init; }

    public required string DetectionModelPath { get; init; }

    public required string RecognitionModelPath { get; init; }

    public required string DictionaryPath { get; init; }

    /// <summary>概率图二值化阈值（<c>thresh</c>）。</summary>
    public double BinaryThreshold { get; init; } = 0.3;

    /// <summary>文字框平均概率下限（<c>box_thresh</c>）。</summary>
    public double BoxThreshold { get; init; } = 0.6;

    /// <summary>文字框外扩比例（<c>unclip_ratio</c>）。</summary>
    public double UnclipRatio { get; init; } = 1.5;

    public bool FilesExist =>
        File.Exists(DetectionModelPath) && File.Exists(RecognitionModelPath) && File.Exists(DictionaryPath);

    /// <summary>
    /// 目录里的模型：<c>det.onnx</c> / <c>rec.onnx</c> / <c>dict.txt</c>，阈值在可选的 <c>model.txt</c> 里
    /// （<c>key=value</c> 每行一项：name、thresh、box_thresh、unclip_ratio）。
    /// </summary>
    public static PaddleOcrModelSet FromDirectory(string directory)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var info = Path.Combine(directory, "model.txt");
        if (File.Exists(info))
        {
            foreach (var line in File.ReadAllLines(info))
            {
                var separator = line.IndexOf('=');
                if (separator > 0)
                {
                    settings[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                }
            }
        }

        double Number(string key, double fallback) =>
            settings.TryGetValue(key, out var raw)
            && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
                ? value
                : fallback;

        return new PaddleOcrModelSet
        {
            Name = settings.TryGetValue("name", out var name) ? name : "PaddleOCR",
            DetectionModelPath = Path.Combine(directory, "det.onnx"),
            RecognitionModelPath = Path.Combine(directory, "rec.onnx"),
            DictionaryPath = Path.Combine(directory, "dict.txt"),
            BinaryThreshold = Number("thresh", 0.3),
            BoxThreshold = Number("box_thresh", 0.6),
            UnclipRatio = Number("unclip_ratio", 1.5),
        };
    }

    /// <summary>
    /// 默认模型：环境变量 <c>SNAPKIT_OCR_MODELS</c> 指定的目录（调试、对比模型用），否则 exe 旁的 <c>ocr-models</c>。
    /// </summary>
    public static PaddleOcrModelSet Default()
    {
        var overrideDirectory = Environment.GetEnvironmentVariable("SNAPKIT_OCR_MODELS");
        return FromDirectory(string.IsNullOrWhiteSpace(overrideDirectory)
            ? Path.Combine(AppContext.BaseDirectory, DefaultFolderName)
            : overrideDirectory);
    }
}
