using System.IO;
using System.Text.Json;
using Ta.Shell.Contracts;

namespace Ta.Shell.Composition;

/// <summary>
/// 应用层设置存储 —— 落盘 JSON 文件，默认 <c>%LOCALAPPDATA%\Ta\settings.json</c>。
///
/// ⚠️ 与设置窗（Ta.Settings 的 <c>JsonFileSettingsStore</c>）共用**同一个文件**：
/// 设置窗写「AI 模型 / OCR 引擎 / 快捷键 / Agent 隐私」，截图主程序读，
/// 两边从此不再有两份互不相通的存储（对应 Mac 上同一个 UserDefaults 域）。
///
/// 文件格式为「键 → 字符串值」的扁平字典（与 Ta.Settings 侧实现一致），
/// 富类型读法（bool/double/int）在本层解析。
///
/// 修改通知：<see cref="Changed"/> 事件在**本进程外**的修改（设置窗写文件）
/// 被文件监视器发现时也会触发 —— 主程序借此即时重载快捷键
/// （对应 Mac 版 distributed notification「Ta.HotKeysDidChange」的等价物）。
/// </summary>
public sealed class JsonAppSettingsStore : ISettingsStore, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly FileSystemWatcher? _watcher;
    private Dictionary<string, string> _values;

    public JsonAppSettingsStore(string? path = null)
    {
        _path = path ?? DefaultPath;

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _values = TryLoadFromDisk(out var initial) ? initial : new Dictionary<string, string>(StringComparer.Ordinal);

        // 只监视「非本进程」的写入：本进程写完会先更新内存，不会重读。
        // watcher 里读文件 + 触发事件都在锁外做，避免死锁。
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            // snapkit M5：同时监视改名/创建 —— 原子写（写临时文件再改名替换）只产生 Renamed/Created，
            // 只听 Changed 会漏掉。
            _watcher = new FileSystemWatcher(directory, Path.GetFileName(_path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += OnFileChanged;
            _watcher.Created += OnFileChanged;
            _watcher.Renamed += OnFileChanged;
        }
        catch (Exception)
        {
            // 监视失败只损失「设置窗改完即时生效」，不影响功能。
            _watcher = null;
        }
    }

    /// <summary>默认路径。与 Ta.Settings.Core.JsonFileSettingsStore.DefaultPath 一致。</summary>
    public static string DefaultPath
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(root, "snapkit", "settings.json");
        }
    }

    /// <summary>实际文件路径。</summary>
    public string FilePath => _path;

    /// <summary>
    /// 设置内容变化（含设置窗进程的修改）。在后台线程触发，订阅方自行调度。
    /// </summary>
    public event Action? Changed;

    // ── 字符串级 ─────────────────────────────────────────────────────

    public string? Read(string key)
    {
        lock (_gate)
        {
            return _values.TryGetValue(key, out var value) ? value : null;
        }
    }

    public void Write(string key, string value)
    {
        lock (_gate)
        {
            _values[key] = value;
            Persist();
        }
    }

    public void Delete(string key)
    {
        lock (_gate)
        {
            if (_values.Remove(key))
            {
                Persist();
            }
        }
    }

    // ── 富类型 ───────────────────────────────────────────────────────

    public bool ReadBool(string key, bool fallback) =>
        bool.TryParse(Read(key), out var parsed) ? parsed : fallback;

    public double ReadDouble(string key, double fallback) =>
        double.TryParse(Read(key), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    public int ReadInt(string key, int fallback) =>
        int.TryParse(Read(key), out var parsed) ? parsed : fallback;

    public string ReadString(string key, string fallback) => Read(key) ?? fallback;

    // ── 磁盘 ─────────────────────────────────────────────────────────

    /// <summary>
    /// 读盘。读不到（文件被占用、另一个进程只写了一半、JSON 损坏）时返回 false。
    ///
    /// snapkit M5：上游读失败时返回空字典，文件监视器拿它直接替换内存设置 ——
    /// 设置窗写文件的瞬间被读到半截 JSON，主程序内存里的设置就全没了，
    /// 下次主程序写任何一个键都会把空设置落盘，用户的全部设置丢失。
    /// 现在读失败一律视为“这次没读到”，保持现状。文件不存在视为合法的空设置。
    /// </summary>
    private bool TryLoadFromDisk(out Dictionary<string, string> values)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(_path))
            {
                return true;
            }

            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, SerializerOptions);
            if (data is not null)
            {
                values = new Dictionary<string, string>(data, StringComparer.Ordinal);
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 从磁盘重新加载。读取成功且内容有变化时替换内存设置并返回 true；
    /// 读取失败或内容未变时保持现状、返回 false。供文件监视器调用，也便于单测。
    /// </summary>
    public bool TryReload()
    {
        lock (_gate)
        {
            if (!TryLoadFromDisk(out var fresh) || DictionaryEquals(_values, fresh))
            {
                return false;
            }

            _values = fresh;
            return true;
        }
    }

    private void Persist()
    {
        // 调用方已持锁。
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // 原子写：先写临时文件再替换，避免设置窗读到半截 JSON。
            var temporary = _path + ".tmp";
            using (var stream = File.Create(temporary))
            {
                JsonSerializer.Serialize(stream, _values, SerializerOptions);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception)
        {
            // 落盘失败不中断主流程；内存态仍然可用，下次写入再试。
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        // 改名事件只关心“改成了 settings.json”的那一次。
        if (e is RenamedEventArgs renamed
            && !string.Equals(renamed.FullPath, _path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // watcher 回调线程；文件可能还在写入，稍等并重试。读不到就保持现状，
        // 内容没变（只是时间戳变了）不触发 Changed。
        var reloaded = false;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Thread.Sleep(60);
            if (!TryLoadFromDisk(out var fresh))
            {
                continue;
            }

            lock (_gate)
            {
                if (!DictionaryEquals(_values, fresh))
                {
                    _values = fresh;
                    reloaded = true;
                }
            }

            break;
        }

        if (reloaded)
        {
            try
            {
                Changed?.Invoke();
            }
            catch (Exception)
            {
                // 订阅方异常不影响存储本身。
            }
        }
    }

    private static bool DictionaryEquals(Dictionary<string, string> left, Dictionary<string, string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) ||
                !string.Equals(value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
    }
}
