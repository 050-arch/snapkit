using System.Text.Json;
using Ta.Core.Imaging;
using Ta.HotKeys;
using AiProviderProfileStore = Ta.Settings.Core.AiProviderProfileStore;
using Ta.Shell.Contracts;
using SettingsFakes = Ta.Settings.Services.Fakes;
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
    private readonly FakeHotKeys _hotKeys = new();
    private readonly AiProviderProfileStore _models =
        new(new Ta.Settings.Core.InMemorySettingsStore(), new SettingsFakes.InMemorySecretStore());

    private readonly SettingsFakes.InMemorySecretStore _secrets = new();
    private string? _connectionFailure;
    private int _recognized;

    private sealed class FakeHotKeys : IHomeHotKeys
    {
        public Dictionary<GlobalHotKeyAction, HotKeyShortcut> Keys { get; } =
            GlobalHotKeyActions.All.ToDictionary(a => a, a => a.DefaultShortcut());

        public string? Failure { get; set; }

        public IReadOnlyDictionary<GlobalHotKeyAction, HotKeyShortcut> Shortcuts => Keys;

        public bool Blocked => false;

        public void Pause(bool on)
        {
        }

        public Task<string?> ChangeAsync(GlobalHotKeyAction action, HotKeyShortcut shortcut)
        {
            if (Failure is null)
            {
                Keys[action] = shortcut;
            }

            return Task.FromResult(Failure);
        }
    }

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
            HotKeys = _hotKeys,
            Models = Models(),
            Reader = new HomeReader(_settings, _secrets),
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

    private HomeModels Models() => new(
        _models,
        new SettingsFakes.FakeTranslationService { FailureMessage = _connectionFailure },
        new SettingsFakes.FakeRecognitionService());

    private Task<JsonElement> Press(string action, int vk, bool control = false, bool alt = false, bool shift = false) =>
        Call("setHotKey", new { action, vk, control, alt, shift, win = false });

    private Task<JsonElement> SaveModel(string preset, string key = "", string id = "", string url = "") =>
        Call("saveModel", new { id, preset, key, url, vision = "look-1", text = "talk-1" });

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
        Add(CaptureFolders.Recordings, "snapkit 动图 1.gif");
        Assert.Contains((await Call("state")).GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "gif");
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

    [Fact]
    public async Task 改快捷键_再改回默认()
    {
        var state = await Press("interactiveCapture", 0x51, control: true, alt: true);
        var keys = state.GetProperty("hotKeys").GetProperty("items")[0];
        Assert.Equal(new[] { "Ctrl", "Alt", "Q" }, keys.GetProperty("keys").EnumerateArray().Select(k => k.GetString()));
        Assert.False(keys.GetProperty("isDefault").GetBoolean());

        await Press("interactiveCapture", 0);
        Assert.Equal("Alt+A", _hotKeys.Keys[GlobalHotKeyAction.InteractiveCapture].DisplayText);
    }

    [Theory]
    [InlineData(0x51, false, false, true)] // Shift+Q：打字要用
    [InlineData(0x51, false, false, false)]
    [InlineData(0x43, true, false, false)] // Ctrl+C
    [InlineData(0x73, false, true, false)] // Alt+F4
    public async Task 会影响别的软件的键不让设(int vk, bool control, bool alt, bool shift)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Press("pinCapture", vk, control, alt, shift));
        Assert.True(_hotKeys.Keys[GlobalHotKeyAction.PinCapture].IsUnassigned);
    }

    [Fact]
    public async Task 快捷键重复或被占用_说清楚()
    {
        var repeated = await Assert.ThrowsAsync<InvalidOperationException>(() => Press("pinCapture", 0x41, alt: true));
        Assert.Contains("截图", repeated.Message);

        _hotKeys.Failure = "1409";
        var taken = await Assert.ThrowsAsync<InvalidOperationException>(() => Press("pinCapture", 0x51, alt: true));
        Assert.Contains("别的软件", taken.Message);
    }

    [Fact]
    public async Task 接上AI模型_Key只存本机_绝不发回网页()
    {
        var saved = await SaveModel("zhipuAPI", "test-key-123");
        Assert.True(saved.GetProperty("ok").GetBoolean());

        var state = await Call("state");
        var model = state.GetProperty("models").GetProperty("items")[0];
        Assert.True(model.GetProperty("hasKey").GetBoolean());
        Assert.True(model.GetProperty("verified").GetBoolean());
        Assert.True(model.GetProperty("forVision").GetBoolean());
        Assert.True(model.GetProperty("forTranslation").GetBoolean());
        Assert.DoesNotContain("test-key-123", state.GetRawText());
        Assert.DoesNotContain("test-key-123", saved.GetRawText());
    }

    [Fact]
    public async Task 没填Key不存_没连通也存但说原因()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveModel("zhipuAPI"));
        Assert.Empty(_models.LoadState().Profiles);

        _connectionFailure = "Key 不对";
        var data = JsonSerializer.SerializeToElement(new { preset = "zhipuAPI", key = "k", vision = "v", text = "t" });
        var result = JsonSerializer.SerializeToElement(await Models().SaveAsync(data));
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.Contains("Key 不对", result.GetProperty("message").GetString());
        Assert.Single(_models.LoadState().Profiles);
    }

    [Fact]
    public async Task 换了服务商_旧Key不会发到新地址()
    {
        var id = (await SaveModel("zhipuAPI", "old")).GetProperty("id").GetString()!;

        await SaveModel("zhipuAPI", id: id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveModel("openAI", id: id));
        Assert.Contains("bigmodel", _models.LoadState().Find(id)!.BaseUrl);

        await SaveModel("openAI", "new", id);
        Assert.Equal("new", _models.ApiKey(id));
        Assert.Single(_models.LoadState().Profiles);
    }

    [Fact]
    public async Task 换一个模型用_删掉正在用的()
    {
        var first = (await SaveModel("zhipuAPI", "a")).GetProperty("id").GetString()!;
        var second = (await SaveModel("openAI", "b")).GetProperty("id").GetString()!;

        await Call("useModel", new { id = second });
        Assert.Equal(second, _models.LoadState().ActiveProfileId);
        Assert.Equal(second, _models.LoadState().TranslationProfileId);

        await Call("deleteModel", new { id = second });
        Assert.Equal(first, _models.LoadState().ActiveProfileId);
        Assert.False(_models.HasApiKey(second));
    }

    [Fact]
    public async Task 翻译设置_改了就存下来()
    {
        await Call("set", new { key = SettingKeys.TranslationTargetLanguage, value = "日文" });
        await Call("set", new { key = SettingKeys.TranslationDefaultMode, value = "bilingualImage" });
        var settings = (await Call("set", new { key = SettingKeys.RecognitionRoute, value = "smart" })).GetProperty("settings");

        Assert.Equal("日文", settings.GetProperty("translationTargetLanguage").GetString());
        Assert.Equal("bilingualImage", settings.GetProperty("translationDefaultMode").GetString());
        Assert.Equal("smart", settings.GetProperty("recognitionRoute").GetString());
        var loaded = CaptureSettings.Load(_settings);
        Assert.Equal("Bilingual", loaded.TranslationDefaultMode.ToString());
    }

    [Fact]
    public async Task 换成联网认字_后台不再动图片_换回来重新认()
    {
        var path = Add(CaptureFolders.History, "a.png");
        await Call("text", new { id = path });

        var state = await Call("saveReader", new { engine = "oxr", url = "https://example.com/api", key = "oxr-secret" });
        Assert.Equal("oxr", state.GetProperty("reader").GetProperty("engine").GetString());
        Assert.DoesNotContain("oxr-secret", state.GetRawText());
        Assert.Empty(_home.WithoutText());
        await _home.HandleTextAsync(path);
        Assert.Equal(1, _recognized);

        await Call("saveReader", new { engine = "local" });
        Assert.Equal(new[] { path }, _home.WithoutText());
    }

    [Fact]
    public async Task 联网认字_地址不对不换_换地址旧Key就删掉()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call("saveReader", new { engine = "oxr", url = "" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Call("saveReader", new { engine = "deepSeekOCR2", url = "http://example.com" }));
        Assert.Equal("local", (await Call("state")).GetProperty("reader").GetProperty("engine").GetString());

        await Call("saveReader", new { engine = "oxr", url = "https://one.example/api", key = "k" });
        await Call("saveReader", new { engine = "oxr", url = "https://one.example/api" });
        Assert.Equal("k", _secrets.Read("snapkit.oxr"));
        await Call("saveReader", new { engine = "oxr", url = "https://two.example/api" });
        Assert.False(_secrets.Contains("snapkit.oxr"));
    }

    [Fact]
    public async Task 断行设置变了_以前认的字作废()
    {
        var path = Add(CaptureFolders.History, "a.png");
        await Call("text", new { id = path });
        await Call("set", new { key = SettingKeys.MergeWrappedLines, value = "true" });

        await Call("text", new { id = path });

        Assert.Equal(2, _recognized);
    }
}
