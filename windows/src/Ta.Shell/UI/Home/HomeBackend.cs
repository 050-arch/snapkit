using System.Diagnostics;
using System.Text.Json;
using Ta.Core.Capture;
using Ta.Shell.Contracts;
using Ta.Shell.Models;
using Ta.Shell.Orchestration;
using Ta.Shell.Platform;

namespace Ta.Shell.UI.Home;

/// <summary>主界面要用到的东西。全是接口或委托，测试里换成假的。</summary>
public sealed record HomeServices
{
    public required ISettingsStore Settings { get; init; }

    public required IClipboardService Clipboard { get; init; }

    public required IPinController Pins { get; init; }

    public required CaptureActionRouter Router { get; init; }

    public required OcrIndex Text { get; init; }

    /// <summary>开始一次截图：interactive / fullscreen / long / record。</summary>
    public required Action<string> Capture { get; init; }

    /// <summary>设置变了，通知主程序（开机启动等）。</summary>
    public required Action SettingsChanged { get; init; }

    public required IHomeHotKeys HotKeys { get; init; }

    public required HomeModels Models { get; init; }

    public required HomeReader Reader { get; init; }

    /// <summary>打开原来的设置窗（剩下几项不常用的还在那里）。</summary>
    public required Action OpenAdvancedSettings { get; init; }

    /// <summary>让用户选一个文件夹；取消返回 null。</summary>
    public required Func<string?> PickFolder { get; init; }
}

/// <summary>
/// snapkit 主界面的后台：网页发来一条请求，这里做事并回一个结果。
/// 不碰窗口和 WebView2，可以单测。
/// </summary>
public sealed class HomeBackend
{
    private const int MaximumItems = 400;

    private readonly HomeServices _services;

    public HomeBackend(HomeServices services) => _services = services;

    /// <summary>处理一条请求。出错就抛，由窗口转成提示。</summary>
    public async Task<object?> HandleAsync(string type, JsonElement data)
    {
        switch (type)
        {
            case "state":
                return State();

            case "copy":
                Copy(Item(data));
                return null;

            case "copyText":
                _services.Clipboard.Write(new ClipboardPayload(Text(data, "text")));
                return null;

            case "text":
                return await _services.Text.ReadAsync(Item(data).Path).ConfigureAwait(false);

            case "translate":
                return await _services.Router.TranslateImageTextAsync(ImageFile.Load(Item(data).Path)).ConfigureAwait(false);

            case "pin":
                _services.Pins.Pin(ImageFile.Load(Item(data).Path), default);
                return null;

            case "annotate":
                await Run(CaptureQuickAction.Edit, Item(data)).ConfigureAwait(false);
                return null;

            case "vision":
                await Run(CaptureQuickAction.Multimodal, Item(data)).ConfigureAwait(false);
                return null;

            case "reveal":
                Process.Start("explorer.exe", $"/select,\"{Item(data).Path}\"")?.Dispose();
                return null;

            case "openFolder":
                OpenFolder(Text(data, "kind") == "recordings" ? CaptureFolders.Recordings : CaptureFolders.Screenshots);
                return null;

            case "capture":
                _services.Capture(Text(data, "mode"));
                return null;

            case "pickFolder":
                return _services.PickFolder();

            case "setFolder":
                return SetFolder(data);

            case "set":
                Set(Text(data, "key"), Text(data, "value"));
                return State();

            case "recordHotKey":
                _services.HotKeys.Pause(data.GetProperty("on").GetBoolean());
                return null;

            case "setHotKey":
                await HomeHotKeyRules.ChangeAsync(_services.HotKeys, data).ConfigureAwait(false);
                return State();

            case "saveModel":
                return await _services.Models.SaveAsync(data).ConfigureAwait(false);

            case "deleteModel":
                _services.Models.Delete(Text(data, "id"));
                return State();

            case "useModel":
                _services.Models.Use(Text(data, "id"));
                return State();

            case "saveReader":
                _services.Reader.Save(data);
                _services.Text.Clear();
                return State();

            case "keyPage":
                _services.Models.OpenKeyPage(Text(data, "preset"));
                return null;

            case "advanced":
                _services.OpenAdvancedSettings();
                return null;

            default:
                throw new InvalidOperationException($"不认识的请求：{type}");
        }
    }

    /// <summary>
    /// 还没认过字的截图，从新到旧（后台慢慢认，供搜索）。识别引擎选的是联网服务时一张都不给：
    /// 用户没点过的图绝不能自动传出去。
    /// </summary>
    public IReadOnlyList<string> WithoutText() =>
        !_services.Reader.IsLocal
        ? Array.Empty<string>()
        : CaptureHistory.Latest(MaximumItems)
        .Where(item => item.Kind == RecentCaptureKind.Screenshot && _services.Text.Known(item.Path) is null)
        .Select(item => item.Path)
        .ToList();

    /// <summary>后台认一张。每张都重新确认是本机认字：用户可能刚刚换成了联网服务。</summary>
    public Task HandleTextAsync(string path) =>
        _services.Reader.IsLocal ? _services.Text.ReadAsync(path) : Task.CompletedTask;

    public void SaveText() => _services.Text.Save();

    private object State()
    {
        var now = DateTime.Now;
        return new
        {
            items = CaptureHistory.Latest(MaximumItems).Select(item => new
            {
                id = item.Path,
                kind = item.Kind != RecentCaptureKind.Recording ? "image"
                    : Path.GetExtension(item.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase) ? "gif" : "video",
                url = UrlOf(item),
                when = FormatWhen(item.Time, now),
                size = FormatSize(item.Bytes),
                text = item.Kind == RecentCaptureKind.Screenshot ? _services.Text.Known(item.Path) : null,
            }),
            settings = new
            {
                folder = CaptureFolders.Root,
                screenshots = CaptureFolders.Screenshots,
                recordings = CaptureFolders.Recordings,
                launchAtLogin = _services.Settings.ReadBool(SettingKeys.LaunchAtLogin, true),
                saveHistory = _services.Settings.ReadBool(SettingKeys.SaveHistory, true),
                historyKeep = _services.Settings.ReadInt(SettingKeys.HistoryKeep, CaptureHistory.DefaultKeep),
                recordSystemAudio = _services.Settings.ReadBool(SettingKeys.RecordSystemAudio, true),
                recordMicrophone = _services.Settings.ReadBool(SettingKeys.RecordMicrophone, false),
                translationTargetLanguage = _services.Settings.ReadString(SettingKeys.TranslationTargetLanguage, "简体中文"),
                translationSourceLanguage = _services.Settings.ReadString(SettingKeys.TranslationSourceLanguage, "自动检测"),
                translationDefaultMode = CaptureSettings.Load(_services.Settings).TranslationDefaultMode switch
                {
                    TranslationMode.FullImage => "fullImage",
                    TranslationMode.Bilingual => "bilingualImage",
                    _ => "textOnly",
                },
                translationUsesVisionFallback = _services.Settings.ReadBool(SettingKeys.TranslationUsesVisionFallback, true),
                mergeWrappedLines = _services.Settings.ReadBool(SettingKeys.MergeWrappedLines, false),
                recognitionRoute = CaptureSettings.Load(_services.Settings).RecognitionRoute.RawValue(),
            },
            reader = _services.Reader.Describe(),
            hotKeys = HomeHotKeyRules.Describe(_services.HotKeys),
            models = _services.Models.Describe(),
        };
    }

    /// <summary>图片放进剪贴板，能贴到任何地方；录屏按文件复制，贴出来就是视频。</summary>
    private void Copy(RecentCapture item) => _services.Clipboard.Write(
        item.Kind == RecentCaptureKind.Recording
            ? ClipboardPayload.ForFile(item.Path)
            : new ClipboardPayload(File.ReadAllBytes(item.Path)));

    private Task<CaptureOutcome> Run(CaptureQuickAction action, RecentCapture item)
    {
        var ticket = new ClipboardCommitPolicy.ClipboardCommitTicket(_services.Clipboard.ChangeCount);
        var image = ImageFile.Load(item.Path);
        return Task.Run(() => _services.Router.ExecuteAsync(new CaptureActionRouter.ActionRequest(
            action, image, default, ticket, jobIsLatest: true)));
    }

    private object SetFolder(JsonElement data)
    {
        var folder = data.TryGetProperty("path", out var value) ? value.GetString() : null;
        var moved = CaptureFolders.ChangeRoot(folder, data.GetProperty("move").GetBoolean());
        if (folder is null)
        {
            _services.Settings.Delete(SettingKeys.SaveFolder);
        }
        else
        {
            _services.Settings.Write(SettingKeys.SaveFolder, folder);
        }

        return new { moved };
    }

    private void Set(string key, string value)
    {
        if (key is not (SettingKeys.LaunchAtLogin or SettingKeys.SaveHistory or SettingKeys.HistoryKeep
            or SettingKeys.RecordSystemAudio or SettingKeys.RecordMicrophone
            or SettingKeys.TranslationTargetLanguage or SettingKeys.TranslationSourceLanguage
            or SettingKeys.TranslationDefaultMode or SettingKeys.TranslationUsesVisionFallback
            or SettingKeys.MergeWrappedLines or SettingKeys.RecognitionRoute))
        {
            throw new InvalidOperationException($"不能改这个设置：{key}");
        }

        _services.Settings.Write(key, value);
        if (key == SettingKeys.MergeWrappedLines)
        {
            _services.Text.Clear();
        }

        _services.SettingsChanged();
    }

    /// <summary>只认我们自己列出来的文件，网页传来别的路径一律不碰。</summary>
    private static RecentCapture Item(JsonElement data)
    {
        var id = Text(data, "id");
        return CaptureHistory.Latest(MaximumItems).FirstOrDefault(item => item.Path == id)
            ?? throw new FileNotFoundException("这个文件已经不在了");
    }

    private static string Text(JsonElement data, string name) =>
        data.GetProperty(name).GetString() ?? throw new InvalidOperationException($"缺少 {name}");

    private static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start("explorer.exe", $"\"{folder}\"")?.Dispose();
    }

    public const string ScreenshotHost = "shots.snapkit";
    public const string RecordingHost = "videos.snapkit";

    private static string UrlOf(RecentCapture item)
    {
        var (host, root) = item.Kind == RecentCaptureKind.Recording
            ? (RecordingHost, CaptureFolders.Recordings)
            : (ScreenshotHost, CaptureFolders.Screenshots);
        var relative = Path.GetRelativePath(root, item.Path).Replace('\\', '/');
        return $"https://{host}/{string.Join('/', relative.Split('/').Select(Uri.EscapeDataString))}?v={item.Time.Ticks}";
    }

    /// <summary>刚刚、今天几点、昨天几点、几月几日。</summary>
    public static string FormatWhen(DateTime time, DateTime now)
    {
        if (now - time < TimeSpan.FromMinutes(1) && time <= now)
        {
            return "刚刚";
        }

        if (time.Date == now.Date)
        {
            return $"{time:HH:mm}";
        }

        if (time.Date == now.Date.AddDays(-1))
        {
            return $"昨天 {time:HH:mm}";
        }

        return time.Year == now.Year ? $"{time.Month}月{time.Day}日" : $"{time.Year}年{time.Month}月{time.Day}日";
    }

    public static string FormatSize(long bytes) => bytes < 1024 * 1024
        ? $"{Math.Max(1, (bytes + 512) / 1024)} KB"
        : (bytes / 1024d / 1024d).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
}
