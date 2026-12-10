namespace Ta.Shell.Platform;

/// <summary>
/// snapkit：截图和录屏存在哪里。默认在“图片\snapkit”和“视频\snapkit”；
/// 用户在主界面的设置里选了文件夹后，都存到那个文件夹下的“截图”和“录屏”。
/// </summary>
public static class CaptureFolders
{
    private static volatile string? _root;

    /// <summary>用户选的文件夹；null 表示用默认位置。</summary>
    public static string? Root
    {
        get => _root;
        set => _root = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>Ctrl+S 保存的截图。</summary>
    public static string Screenshots => ActiveRoot is { } root
        ? Path.Combine(root, "截图")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "snapkit");

    /// <summary>自动留存的截图。</summary>
    public static string History => Path.Combine(Screenshots, "最近截图");

    public static string Recordings => ActiveRoot is { } root
        ? Path.Combine(root, "录屏")
        : Path.GetDirectoryName(Ta.Recording.ScreenRecorder.DefaultOutputPath(DateTime.Now))!;

    /// <summary>选的盘不在了（比如拔掉的移动硬盘）就先存回默认位置，不能让截图丢掉。</summary>
    private static string? ActiveRoot =>
        _root is { } root && Directory.Exists(Path.GetPathRoot(root)) ? root : null;

    /// <summary>
    /// 换位置。能写进去才换；<paramref name="moveExisting"/> 时把原来的截图和录屏一起搬过去。
    /// 返回搬了几个文件，搬不动的（正被打开）留在原处。
    /// </summary>
    public static int ChangeRoot(string? root, bool moveExisting)
    {
        if (!string.IsNullOrWhiteSpace(root))
        {
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, $".snapkit-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, Array.Empty<byte>());
            File.Delete(probe);
        }

        var (oldScreenshots, oldHistory, oldRecordings) = (Screenshots, History, Recordings);
        Root = root;
        return moveExisting
            ? MoveFiles(oldHistory, History) + MoveFiles(oldScreenshots, Screenshots) + MoveFiles(oldRecordings, Recordings)
            : 0;
    }

    private static int MoveFiles(string from, string to)
    {
        if (!Directory.Exists(from) || string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        Directory.CreateDirectory(to);
        var moved = 0;
        foreach (var file in new DirectoryInfo(from).GetFiles().Where(file => CaptureHistory.KindOf(file.Name) is not null))
        {
            var target = Path.Combine(to, file.Name);
            for (var suffix = 2; File.Exists(target); suffix++)
            {
                target = Path.Combine(to, $"{Path.GetFileNameWithoutExtension(file.Name)}-{suffix}{file.Extension}");
            }

            try
            {
                file.MoveTo(target);
                moved++;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return moved;
    }
}
