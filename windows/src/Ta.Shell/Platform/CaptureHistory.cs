namespace Ta.Shell.Platform;

/// <summary>最近一条截图或录屏（托盘面板“最近”区显示）。</summary>
public sealed record RecentCapture(string Path, RecentCaptureKind Kind, DateTime Time, long Bytes);

public enum RecentCaptureKind
{
    Screenshot,
    Recording,
}

/// <summary>
/// snapkit：截图和录屏的保存位置，以及“最近截图”的存取。
///
/// 截图原本只进剪贴板，过后就找不到了。开启“在本机保存截图历史”（默认开）后，
/// 复制和钉图的截图各存一份到 <see cref="HistoryDirectory"/>，只保留最近
/// <see cref="DefaultKeep"/> 张；托盘面板把它们和 Ctrl+S 保存的截图、录屏按时间合在一起显示。
/// </summary>
public sealed class CaptureHistory
{
    /// <summary>“最近截图”文件夹最多保留的张数，更早的自动删除（只删这个文件夹里的）。</summary>
    public const int DefaultKeep = 200;

    private const string FilePrefix = "snapkit 截图 ";

    private readonly string _directory;
    private readonly int _keep;
    private readonly object _gate = new();

    public CaptureHistory(string directory, int keep = DefaultKeep)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);
        _directory = directory;
        _keep = keep;
    }

    /// <summary>截图（Ctrl+S、另存为默认位置）：图片\snapkit。</summary>
    public static string ScreenshotDirectory => Composition.FileScreenshotExporter.DefaultDirectory;

    /// <summary>自动保存的最近截图：图片\snapkit\最近截图。</summary>
    public static string HistoryDirectory => System.IO.Path.Combine(ScreenshotDirectory, "最近截图");

    /// <summary>录屏：视频\snapkit。</summary>
    public static string RecordingDirectory =>
        System.IO.Path.GetDirectoryName(Ta.Recording.ScreenRecorder.DefaultOutputPath(DateTime.Now))!;

    /// <summary>存一张截图，返回文件路径。同一秒内多张时追加序号，不覆盖。</summary>
    public string Save(byte[] png, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(png);

        lock (_gate)
        {
            Directory.CreateDirectory(_directory);

            var stem = $"{FilePrefix}{now:yyyyMMdd-HHmmss}";
            var target = System.IO.Path.Combine(_directory, stem + ".png");
            for (var suffix = 2; File.Exists(target); suffix++)
            {
                target = System.IO.Path.Combine(_directory, $"{stem}-{suffix}.png");
            }

            File.WriteAllBytes(target, png);
            Prune();
            return target;
        }
    }

    /// <summary>只删自己存的文件（按前缀），用户放进这个文件夹的其他文件不动。</summary>
    private void Prune()
    {
        var old = new DirectoryInfo(_directory)
            .EnumerateFiles(FilePrefix + "*.png")
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .Skip(_keep);

        foreach (var file in old)
        {
            try
            {
                file.Delete();
            }
            catch (IOException)
            {
                // 正被别的程序打开：下次再删。
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// 最近的截图和录屏，按修改时间从新到旧。截图取 <paramref name="screenshotDirectories"/>
    /// 各自顶层的图片，录屏取 <paramref name="recordingDirectory"/> 顶层的 MP4；文件夹不存在就跳过。
    /// </summary>
    public static IReadOnlyList<RecentCapture> Latest(
        int count,
        IEnumerable<string> screenshotDirectories,
        string recordingDirectory)
    {
        if (count <= 0)
        {
            return Array.Empty<RecentCapture>();
        }

        var found = new List<RecentCapture>();
        foreach (var directory in screenshotDirectories)
        {
            Collect(found, directory, RecentCaptureKind.Screenshot, ".png", ".jpg", ".jpeg");
        }

        Collect(found, recordingDirectory, RecentCaptureKind.Recording, ".mp4");

        return found
            .OrderByDescending(item => item.Time)
            .ThenByDescending(item => item.Path, StringComparer.Ordinal)
            .Take(count)
            .ToList();
    }

    /// <summary>默认位置下最近的截图和录屏。</summary>
    public static IReadOnlyList<RecentCapture> Latest(int count) =>
        Latest(count, new[] { ScreenshotDirectory, HistoryDirectory }, RecordingDirectory);

    private static void Collect(
        List<RecentCapture> found, string directory, RecentCaptureKind kind, params string[] extensions)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
                {
                    found.Add(new RecentCapture(file.FullName, kind, file.LastWriteTime, file.Length));
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
