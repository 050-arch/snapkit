using System.Text.Json;
using Ta.Settings.Core;
using Ta.Settings.Services;
using ISettingsStore = Ta.Shell.Contracts.ISettingsStore;
using SettingKeys = Ta.Shell.Orchestration.SettingKeys;

namespace Ta.Shell.UI.Home;

/// <summary>主界面里的“用什么认字”：本机，或用户自己填的联网服务。Key 只进不出。</summary>
public sealed class HomeReader
{
    public const string Local = "local";
    private const string DeepSeek = "deepSeekOCR2";
    private const string Oxr = "oxr";
    private const string OxrFreeUrl = "https://free-oxr.somark.ai/api/v1";
    private const string OxrAccount = Composition.OxrCloudOcrRecognizer.SecretAccount;

    private readonly ISettingsStore _settings;
    private readonly ISecretStore _secrets;

    public HomeReader(ISettingsStore settings, ISecretStore secrets)
    {
        _settings = settings;
        _secrets = secrets;
    }

    /// <summary>字是不是只在本机认。增强包在 Windows 上没有，选了也是本机认。</summary>
    public bool IsLocal => Engine == Local;

    private string Engine => _settings.Read(SettingKeys.OcrEngine) is DeepSeek or Oxr
        ? _settings.Read(SettingKeys.OcrEngine)!
        : Local;

    public object Describe() => new
    {
        engine = Engine,
        deepSeekUrl = _settings.Read(SettingsKeys.DeepSeekOcrBaseUrl) ?? string.Empty,
        deepSeekModel = _settings.ReadString(SettingsKeys.DeepSeekOcrModel, Ta.AI.DeepSeekOCR2Client.LatestOfficialModel),
        markdown = _settings.Read(SettingsKeys.DeepSeekOcrPromptMode) == "documentMarkdown",
        oxrUrl = _settings.Read(SettingsKeys.OxrBaseUrl) ?? string.Empty,
        oxrHasKey = _secrets.Contains(OxrAccount),
        oxrFreeUrl = OxrFreeUrl,
    };

    public void Save(JsonElement data)
    {
        string Read(string name) => data.TryGetProperty(name, out var value) ? (value.GetString() ?? string.Empty).Trim() : string.Empty;

        var engine = Read("engine");
        if (engine == Local)
        {
            _settings.Write(SettingKeys.OcrEngine, "appleVision");
            return;
        }

        if (engine is not (DeepSeek or Oxr))
        {
            throw new InvalidOperationException($"不认识的认字方式：{engine}");
        }

        var url = Read("url");
        if (url.Length == 0)
        {
            throw new InvalidOperationException("请填写服务地址");
        }

        if (EndpointValidator.ValidationMessage(url) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        if (engine == DeepSeek)
        {
            var model = Read("model");
            _settings.Write(SettingsKeys.DeepSeekOcrBaseUrl, url);
            _settings.Write(SettingsKeys.DeepSeekOcrModel, model.Length > 0 ? model : Ta.AI.DeepSeekOCR2Client.LatestOfficialModel);
            _settings.Write(SettingsKeys.DeepSeekOcrPromptMode, Read("mode") == "documentMarkdown" ? "documentMarkdown" : "plainText");
        }
        else
        {
            var key = Read("key");
            var free = string.Equals(url.TrimEnd('/'), OxrFreeUrl, StringComparison.OrdinalIgnoreCase);
            var before = _settings.Read(SettingsKeys.OxrBaseUrl) ?? string.Empty;
            if (key.Length > 0 || free)
            {
                _secrets.Save(key.Length > 0 ? key : "dummy", OxrAccount); // 免费接口要求随便带个 Key
            }
            else if (!string.Equals(before.TrimEnd('/'), url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                _secrets.Delete(OxrAccount); // 换了地址，旧 Key 不能发过去
            }

            _settings.Write(SettingsKeys.OxrBaseUrl, url);
        }

        _settings.Write(SettingKeys.OcrEngine, engine);
    }
}
