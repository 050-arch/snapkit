namespace Ta.Shell.Platform;

/// <summary>最近一条截图或录屏（主界面显示）。</summary>
public sealed record RecentCapture(string Path, RecentCaptureKind Kind, DateTime Time, long Bytes);

public enum RecentCaptureKind
{
    Screenshot,
    Recording,
}

/// <summary>
/// snapkit：“最近截图”的存取。保存位置见 <see cref="CaptureFolders"/>。
///
/// 截图原本只进剪贴板，过后就找不到了。开启“留住每一张截图”（默认开）后，
/// 复制和钉图的截图各存一份；主界面把它们和 Ctrl+S 保存的截图、录屏按时间合在一起显示。
/// </summary>
public sealed class CaptureHistory
{
    /// <summary>“最近截图”文件夹最多保留的张数，更早的自动删除（只删这个文件夹里的）。</summary>
    public const int DefaultKeep = 200;

    private const string FilePrefix = "snapkit 截图 ";

    private readonly Func<string> _directory;
    private readonly Func<int> _keep;
    private readonly object _gate = new();

    public CaptureHistory(string directory, int keep = DefaultKeep)
        : this(() => directory, () => keep)
    {
    }

    /// <summary>文件夹和张数用户随时会改，每次存的时候再问。张数为 0 表示不限。</summary>
    public CaptureHistory(Func<string> directory, Func<int> keep)
    {
        _directory = directory;
        _keep = keep;
    }

    /// <summary>存一张截图，返回文件路径。同一秒内多张时追加序号，不覆盖。</summary>
    public string Save(byte[] png, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(png);

        lock (_gate)
        {
            var directory = _directory();
            Directory.CreateDirectory(directory);

            var stem = $"{FilePrefix}{now:yyyyMMdd-HHmmss}";
            var target = System.IO.Path.Combine(directory, stem + ".png");
            for (var suffix = 2; File.Exists(target); suffix++)
            {
                target = System.IO.Path.Combine(directory, $"{stem}-{suffix}.png");
            }

            File.WriteAllBytes(target, png);
            Prune(directory, _keep());
            return target;
        }
    }

    /// <summary>只删自己存的文件（按前缀），用户放进这个文件夹的其他文件不动。</summary>
    private static void Prune(string directory, int keep)
    {
        if (keep <= 0)
        {
            return;
        }

        var old = new DirectoryInfo(directory)
            .EnumerateFiles(FilePrefix + "*.png")
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .Skip(keep);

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

    /// <summary>按扩展名判断是截图还是录屏；都不是返回 null。</summary>
    public static RecentCaptureKind? KindOf(string fileName) =>
        System.IO.Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" => RecentCaptureKind.Screenshot,
            ".mp4" or ".gif" => RecentCaptureKind.Recording,
            _ => null,
        };

    /// <summary>这些文件夹（只看顶层）里最近的截图和录屏，从新到旧；文件夹不存在就跳过。</summary>
    public static IReadOnlyList<RecentCapture> Latest(int count, params string[] directories)
    {
        var found = new List<RecentCapture>();
        foreach (var directory in directories.Where(Directory.Exists))
        {
            try
            {
                found.AddRange(
                    from file in new DirectoryInfo(directory).EnumerateFiles()
                    let kind = KindOf(file.Name)
                    where kind is not null
                    select new RecentCapture(file.FullName, kind.Value, file.LastWriteTime, file.Length));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return found
            .OrderByDescending(item => item.Time)
            .ThenByDescending(item => item.Path, StringComparer.Ordinal)
            .Take(Math.Max(0, count))
            .ToList();
    }

    /// <summary>当前保存位置下最近的截图和录屏。</summary>
    public static IReadOnlyList<RecentCapture> Latest(int count) =>
        Latest(count, CaptureFolders.Screenshots, CaptureFolders.History, CaptureFolders.Recordings);
}
