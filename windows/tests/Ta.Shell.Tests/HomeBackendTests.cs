using System.Text.Json;
using Ta.Core.Imaging;
using Ta.Shell.Contracts;
using Ta.Shell.Fakes;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;
using Ta.Shell.UI.Home;

namespace Ta.Shell.Tests;

/// <summary>snapkit 主界面的后台，以及“文件存在哪”。保存位置是全局的，测试用临时文件夹，完了还原。</summary>
public sealed class HomeBackendTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"snapkit-home-{Guid.NewGuid():N}");
    private readonly FakeSettingsStore _settings = new();
    private readonly FakeClipboardService _clipboard = new();
    private readonly List<string> _captures = new();
    private readonly HomeBackend _home;
    private int _recognized;

    public HomeBackendTests()
    {
        CaptureFolders.Root = Path.Combine(_root, "a");
        _home = new HomeBackend(new HomeServices
        {
            Settings = _settings,
            Clipboard = _clipboard,
            Pins = new FakePinController(),
            Router = new CaptureActionRouter(
                new FakeOcrService("hello"), new FakeMultimodalService(), new FakeTranslationService(),
                new FakeAnnotationEditor(), new FakePinController(), new FakeImageEncoder(), _clipboard,
                new FakeScreenshotExporter(), settings: _settings),
            Text = new OcrIndex(Path.Combine(_root, "ocr.json"), _ =>
            {
                _recognized++;
                return Task.FromResult("头灯");
            }),
            Capture = _captures.Add,
            SettingsChanged = () => { },
            OpenAdvancedSettings = () => { },
            PickFolder = () => null,
        });
    }

    public void Dispose()
    {
        CaptureFolders.Root = null;
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<JsonElement> Call(string type, object? data = null) =>
        JsonSerializer.SerializeToElement(await _home.HandleAsync(type, JsonSerializer.SerializeToElement(data ?? new { })));

    private static string Add(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        if (name.EndsWith(".png", StringComparison.Ordinal))
        {
            using var bitmap = new System.Drawing.Bitmap(30, 20);
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
        else
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        }

        return path;
    }

    [Fact]
    public async Task 列出截图和录屏_网址能对上文件()
    {
        Add(CaptureFolders.History, "snapkit 截图 1.png");
        Add(CaptureFolders.Recordings, "snapkit 录屏 1.mp4");

        var items = (await Call("state")).GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(2, items.Count);
        var image = items.Single(i => i.GetProperty("kind").GetString() == "image").GetProperty("url").GetString()!;
        Assert.StartsWith(
            "https://shots.snapkit/" + Uri.EscapeDataString("最近截图") + "/" + Uri.EscapeDataString("snapkit 截图 1.png"),
            image);
        Assert.Contains(items, i => i.GetProperty("url").GetString()!.StartsWith("https://videos.snapkit/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 复制_截图按图片_录屏按文件()
    {
        var image = Add(CaptureFolders.History, "a.png");
        var video = Add(CaptureFolders.Recordings, "b.mp4");

        await Call("copy", new { id = image });
        await Call("copy", new { id = video });

        Assert.Equal(File.ReadAllBytes(image), _clipboard.Writes[0].ImagePng);
        Assert.Equal(ClipboardContentKind.File, _clipboard.Writes[1].Kind);
        Assert.Equal(video, _clipboard.Writes[1].Text);
    }

    [Fact]
    public async Task 不是自己列出来的文件不碰()
    {
        var outside = Add(Path.Combine(_root, "别处"), "secret.png");

        await Assert.ThrowsAsync<FileNotFoundException>(() => Call("copy", new { id = outside }));
        Assert.Empty(_clipboard.Writes);
    }

    [Fact]
    public async Task 换保存位置_一起搬过去()
    {
        Add(CaptureFolders.History, "h.png");
        Add(CaptureFolders.Screenshots, "s.png");
        Add(CaptureFolders.Recordings, "v.mp4");
        var other = Path.Combine(_root, "b");

        var result = await Call("setFolder", new { path = other, move = true });

        Assert.Equal(3, result.GetProperty("moved").GetInt32());
        Assert.True(File.Exists(Path.Combine(other, "截图", "最近截图", "h.png")));
        Assert.True(File.Exists(Path.Combine(other, "截图", "s.png")));
        Assert.True(File.Exists(Path.Combine(other, "录屏", "v.mp4")));
        Assert.Equal(other, _settings.Read(SettingKeys.SaveFolder));
        Assert.Equal(3, (await Call("state")).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task 换保存位置_不搬就留在原处_搬回来重名不覆盖()
    {
        Add(CaptureFolders.Screenshots, "s.png");
        await Call("setFolder", new { path = Path.Combine(_root, "b"), move = false });
        Assert.Empty((await Call("state")).GetProperty("items").EnumerateArray());

        Add(CaptureFolders.Screenshots, "s.png");
        await Call("setFolder", new { path = Path.Combine(_root, "a"), move = true });
        Assert.Equal(2, (await Call("state")).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task 换到写不进去的地方_报错并保持原样()
    {
        var before = CaptureFolders.Root;
        var file = Add(_root, "占着名字.png");

        await Assert.ThrowsAnyAsync<IOException>(() => Call("setFolder", new { path = file, move = true }));

        Assert.Equal(before, CaptureFolders.Root);
    }

    [Fact]
    public void 选的盘不在了_先存回默认位置()
    {
        var missing = Enumerable.Range('D', 23).Select(c => $"{(char)c}:\\").First(d => !Directory.Exists(d));
        CaptureFolders.Root = missing + "snapkit";

        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), CaptureFolders.Screenshots);
    }

    [Fact]
    public async Task 图里的字只认一次_搜索拿得到()
    {
        var path = Add(CaptureFolders.History, "a.png");
        Assert.Equal(new[] { path }, _home.WithoutText());

        Assert.Equal("头灯", (await Call("text", new { id = path })).GetString());
        Assert.Equal("头灯", (await Call("text", new { id = path })).GetString());

        Assert.Equal(1, _recognized);
        Assert.Empty(_home.WithoutText());
        Assert.Equal("头灯", (await Call("state")).GetProperty("items")[0].GetProperty("text").GetString());

        _home.SaveText();
        var again = new OcrIndex(Path.Combine(_root, "ocr.json"), _ => throw new InvalidOperationException());
        Assert.Equal("头灯", again.Known(path));
    }

    [Theory]
    [InlineData("oxr")]
    [InlineData("deepSeekOCR2")]
    public void 识别引擎是联网的_绝不在后台自动传图(string engine)
    {
        Add(CaptureFolders.History, "a.png");
        _settings.Write(SettingKeys.OcrEngine, engine);

        Assert.Empty(_home.WithoutText());
    }

    [Fact]
    public async Task 设置只能改允许的几项()
    {
        var state = await Call("set", new { key = SettingKeys.SaveHistory, value = "false" });

        Assert.False(state.GetProperty("settings").GetProperty("saveHistory").GetBoolean());
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Call("set", new { key = "agentAccessEnabled", value = "true" }));
    }

    [Fact]
    public async Task 四种截法交给主程序()
    {
        foreach (var mode in new[] { "interactive", "fullscreen", "long", "record" })
        {
            await Call("capture", new { mode });
        }

        Assert.Equal(new[] { "interactive", "fullscreen", "long", "record" }, _captures);
    }

    [Fact]
    public void 时间和大小的写法()
    {
        var now = new DateTime(2026, 12, 10, 20, 0, 0);

        Assert.Equal("刚刚", HomeBackend.FormatWhen(now.AddSeconds(-20), now));
        Assert.Equal("19:37", HomeBackend.FormatWhen(new DateTime(2026, 12, 10, 19, 37, 0), now));
        Assert.Equal("昨天 08:05", HomeBackend.FormatWhen(new DateTime(2026, 12, 9, 8, 5, 0), now));
        Assert.Equal("11月3日", HomeBackend.FormatWhen(new DateTime(2026, 11, 3, 10, 2, 0), now));
        Assert.Equal("860 KB", HomeBackend.FormatSize(860 * 1024));
        Assert.Equal("23.8 MB", HomeBackend.FormatSize(24_956_108));
    }

    [Fact]
    public void 读回图片颜色不变()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "c.png");
        using (var bitmap = new System.Drawing.Bitmap(2, 1))
        {
            bitmap.SetPixel(0, 0, System.Drawing.Color.FromArgb(10, 20, 30));
            bitmap.SetPixel(1, 0, System.Drawing.Color.FromArgb(200, 100, 50));
            bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }

        RgbaBitmap image = ImageFile.Load(path);

        Assert.Equal(new byte[] { 10, 20, 30, 255, 200, 100, 50, 255 }, image.Pixels);
    }
}
