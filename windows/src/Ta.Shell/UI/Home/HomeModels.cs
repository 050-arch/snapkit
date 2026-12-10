using System.Diagnostics;
using System.Text.Json;
using Ta.Settings.Core;
using Ta.Settings.Services;

namespace Ta.Shell.UI.Home;

/// <summary>主界面里的 AI 模型设置。API Key 只进不出：存进本机加密文件，绝不发回网页，也不写日志。</summary>
public sealed class HomeModels
{
    private readonly IProviderStore _store;
    private readonly ITranslationService _text;
    private readonly IRecognitionService _vision;

    public HomeModels(IProviderStore store, ProviderConnectionTests tests)
        : this(store, tests, tests)
    {
    }

    public HomeModels(IProviderStore store, ITranslationService text, IRecognitionService vision)
    {
        _store = store;
        _text = text;
        _vision = vision;
    }

    // 智谱 Coding Plan 不能看图，识图和翻译都用不上，不给新选。
    private static IEnumerable<ProviderPreset> Presets =>
        ProviderPresets.GuidedCases.Where(ProviderPresets.SupportsVisionDirectly);

    private static string? KeyPage(ProviderPreset preset) => preset switch
    {
        ProviderPreset.ZhipuApi => "https://open.bigmodel.cn/usercenter/apikeys",
        ProviderPreset.DeepSeek => "https://platform.deepseek.com/api_keys",
        ProviderPreset.OpenAi => "https://platform.openai.com/api-keys",
        ProviderPreset.Gemini => "https://aistudio.google.com/apikey",
        ProviderPreset.Anthropic => "https://console.anthropic.com/settings/keys",
        ProviderPreset.OpenRouter => "https://openrouter.ai/keys",
        _ => null,
    };

    public object Describe()
    {
        AiProviderProfileState state;
        try
        {
            state = _store.LoadState();
        }
        catch (InvalidOperationException)
        {
            state = new AiProviderProfileState();
        }

        var translation = state.TranslationProfileId ?? state.ActiveProfileId;
        return new
        {
            items = state.Profiles.Select(profile => new
            {
                id = profile.Id,
                name = profile.TrimmedName,
                preset = ProviderPresets.Raw(ProviderPresets.Matching(profile.ProviderKindRaw, profile.BaseUrl)),
                vision = profile.VisionModel,
                text = profile.TextModel,
                url = profile.BaseUrl,
                hasKey = _store.HasApiKey(profile.Id),
                verified = profile.HasVerifiedConnection,
                forVision = profile.Id == state.ActiveProfileId,
                forTranslation = profile.Id == translation,
            }),
            presets = Presets.Select(preset => new
            {
                id = ProviderPresets.Raw(preset),
                title = ProviderPresets.Title(preset),
                url = ProviderPresets.BaseUrl(preset),
                vision = ProviderPresets.SuggestedVisionModel(preset) ?? string.Empty,
                text = ProviderPresets.SuggestedTextModel(preset) ?? string.Empty,
                needsUrl = ProviderPresets.RequiresCustomEndpoint(preset),
                keyPage = KeyPage(preset) is not null,
            }),
        };
    }

    /// <summary>先存再试。填得不全就抛；存了但没连通时 ok 为 false，message 说明原因。</summary>
    public async Task<object> SaveAsync(JsonElement data)
    {
        string Read(string name) => data.TryGetProperty(name, out var value) ? (value.GetString() ?? string.Empty).Trim() : string.Empty;

        var preset = ProviderPresets.GuidedCases.First(p => ProviderPresets.Raw(p) == Read("preset"));
        var existing = _store.LoadState().Find(Read("id"));
        var profile = existing?.Clone() ?? new AiProviderProfile(ProviderPresets.SuggestedConfigurationName(preset));
        var url = ProviderPresets.RequiresCustomEndpoint(preset) ? Read("url") : ProviderPresets.BaseUrl(preset);

        // 换了服务商：旧 Key 不能发到新地址去。
        var sameService = existing is not null
            && string.Equals(existing.BaseUrl.TrimEnd('/'), url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        if (existing is not null && !sameService)
        {
            profile.Name = ProviderPresets.SuggestedConfigurationName(preset);
        }

        profile.ProviderKind = ProviderPresets.ProviderKind(preset);
        profile.BaseUrl = url;
        profile.VisionModel = Read("vision");
        profile.TextModel = Read("text");
        profile.VisionVerifiedAt = null;

        var key = Read("key");
        var failure = ModelSaveGate.PersistFailure(profile, preset, key, sameService && _store.HasApiKey(profile.Id));
        if (failure is not null)
        {
            throw new InvalidOperationException(failure);
        }

        _store.SaveProfile(profile, key.Length == 0 ? null : key);

        var text = _text.TestTextModelAsync(profile);
        var vision = ProviderPresets.SupportsVisionDirectly(preset)
            ? _vision.TestConnectionAsync(profile)
            : Task.FromResult(new ConnectionTestResult(true, string.Empty));
        await Task.WhenAll(text, vision).ConfigureAwait(false);

        var problem = !text.Result.Ok ? $"文字模型：{text.Result.Message}"
            : !vision.Result.Ok ? $"看图模型：{vision.Result.Message}"
            : null;
        if (problem is null)
        {
            profile.VisionVerifiedAt = DateTimeOffset.UtcNow;
            _store.SaveProfile(profile);
        }

        return new { id = profile.Id, ok = problem is null, message = problem };
    }

    public void Delete(string id) => _store.DeleteProfile(id);

    /// <summary>识图和翻译都用这一个。</summary>
    public void Use(string id)
    {
        if (_store.LoadState().Find(id) is null)
        {
            throw new InvalidOperationException("这个模型已经不在了");
        }

        _store.SetActiveProfile(id);
        _store.SetTranslationProfile(id);
    }

    /// <summary>用浏览器打开服务商拿 Key 的页面。只开写死的几个地址。</summary>
    public void OpenKeyPage(string presetId)
    {
        if (KeyPage(ProviderPresets.GuidedCases.First(p => ProviderPresets.Raw(p) == presetId)) is { } url)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
    }
}
