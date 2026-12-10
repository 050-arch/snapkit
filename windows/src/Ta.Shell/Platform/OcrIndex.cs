using System.Text.Json;
using Ta.Core.Imaging;

namespace Ta.Shell.Platform;

/// <summary>
/// snapkit：每张截图里的文字（主界面“搜截图里的字”）。在本机识别一次就记下来，
/// 存在 %LOCALAPPDATA%\snapkit\ocr-index.json；图片改了或没了，记录跟着作废。
/// </summary>
public sealed class OcrIndex
{
    private sealed record Entry(long Ticks, string Text);

    private readonly string _file;
    private readonly Func<RgbaBitmap, Task<string>> _recognize;
    private readonly SemaphoreSlim _one = new(1);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public OcrIndex(string file, Func<RgbaBitmap, Task<string>> recognize)
    {
        _file = file;
        _recognize = recognize;
        try
        {
            if (File.Exists(file)
                && JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(file)) is { } saved)
            {
                foreach (var (path, entry) in saved.Where(pair => File.Exists(pair.Key)))
                {
                    _entries[path] = entry;
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            // 记录坏了就重新识别。
        }
    }

    /// <summary>已经识别过的文字；还没识别返回 null。</summary>
    public string? Known(string path)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(path, out var entry) && entry.Ticks == TicksOf(path) ? entry.Text : null;
        }
    }

    /// <summary>取这张图的文字，没识别过就现在识别。一次只识别一张，不抢 CPU。</summary>
    public async Task<string> ReadAsync(string path)
    {
        if (Known(path) is { } known)
        {
            return known;
        }

        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Known(path) is { } meanwhile)
            {
                return meanwhile;
            }

            var ticks = TicksOf(path);
            var text = await _recognize(ImageFile.Load(path)).ConfigureAwait(false);
            lock (_gate)
            {
                _entries[path] = new Entry(ticks, text);
            }

            return text;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>认字的设置变了，以前认的都不算数。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }

        Save();
    }

    public void Save()
    {
        try
        {
            string json;
            lock (_gate)
            {
                json = JsonSerializer.Serialize(_entries);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".tmp", json);
            File.Move(_file + ".tmp", _file, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Program.Log($"保存截图文字记录失败: {error.Message}");
        }
    }

    private static long TicksOf(string path) => File.GetLastWriteTimeUtc(path).Ticks;
}
