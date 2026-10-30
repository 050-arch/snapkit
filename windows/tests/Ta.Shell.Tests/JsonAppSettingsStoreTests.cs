using Ta.Shell.Composition;

namespace Ta.Shell.Tests;

/// <summary>
/// 主程序设置存储（snapkit M5）。
/// 回归：读到半截/损坏的 settings.json 时，上游把内存设置整个替换成空 —— 之后任何一次写入都会把空设置落盘，
/// 用户的全部设置丢失。
/// </summary>
public sealed class JsonAppSettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "snapkit-settings-tests-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "settings.json");

    public JsonAppSettingsStoreTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void 读到损坏的文件时保持现有设置()
    {
        File.WriteAllText(SettingsPath, """{ "hotKey.capture": "Alt+A", "ocr.engine": "windows" }""");
        using var store = new JsonAppSettingsStore(SettingsPath);
        Assert.Equal("Alt+A", store.Read("hotKey.capture"));

        // 另一个进程正写到一半
        File.WriteAllText(SettingsPath, """{ "hotKey.capture": "Al""");

        Assert.False(store.TryReload());
        Assert.Equal("Alt+A", store.Read("hotKey.capture"));
        Assert.Equal("windows", store.Read("ocr.engine"));
    }

    [Fact]
    public void 损坏之后本进程写入不会把空设置落盘()
    {
        File.WriteAllText(SettingsPath, """{ "a": "1", "b": "2" }""");
        using var store = new JsonAppSettingsStore(SettingsPath);
        File.WriteAllText(SettingsPath, "{ broken");
        store.TryReload();

        store.Write("c", "3");

        var onDisk = File.ReadAllText(SettingsPath);
        Assert.Contains("\"a\"", onDisk);
        Assert.Contains("\"b\"", onDisk);
        Assert.Contains("\"c\"", onDisk);
    }

    [Fact]
    public void 读到新内容时替换并报告有变化()
    {
        File.WriteAllText(SettingsPath, """{ "hotKey.capture": "Alt+A" }""");
        using var store = new JsonAppSettingsStore(SettingsPath);

        File.WriteAllText(SettingsPath, """{ "hotKey.capture": "Ctrl+Shift+A" }""");

        Assert.True(store.TryReload());
        Assert.Equal("Ctrl+Shift+A", store.Read("hotKey.capture"));
    }

    [Fact]
    public void 内容未变时不报告变化()
    {
        File.WriteAllText(SettingsPath, """{ "x": "1" }""");
        using var store = new JsonAppSettingsStore(SettingsPath);

        File.WriteAllText(SettingsPath, """{"x":"1"}""");

        Assert.False(store.TryReload());
    }

    [Fact]
    public void 文件不存在视为空设置()
    {
        using var store = new JsonAppSettingsStore(SettingsPath);

        Assert.Null(store.Read("anything"));
        store.Write("k", "v");
        Assert.True(File.Exists(SettingsPath));
    }

    [Fact]
    public async Task 另一个进程改文件后触发Changed事件()
    {
        File.WriteAllText(SettingsPath, """{ "hotKey.capture": "Alt+A" }""");
        using var store = new JsonAppSettingsStore(SettingsPath);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += () => changed.TrySetResult();

        // 模拟设置窗的原子写（临时文件 + 改名替换）。
        var temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, """{ "hotKey.capture": "Ctrl+Shift+A" }""");
        File.Move(temporary, SettingsPath, overwrite: true);

        var finished = await Task.WhenAny(changed.Task, Task.Delay(3000));
        Assert.Same(changed.Task, finished);
        Assert.Equal("Ctrl+Shift+A", store.Read("hotKey.capture"));
    }
}
