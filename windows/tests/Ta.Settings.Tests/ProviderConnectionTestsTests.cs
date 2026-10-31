using System.Net;
using System.Net.Http;
using Ta.Settings.Core;
using Ta.Settings.Services;

namespace Ta.Settings.Tests;

/// <summary>snapkit：测试连接真的发请求，并按 Provider 种类走对应协议。</summary>
public sealed class ProviderConnectionTestsTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public StubHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
        }
    }

    private static (ProviderConnectionTests Tests, AiProviderProfile Profile, StubHandler Handler) Create(
        ProviderKind kind, string baseUrl, HttpStatusCode status, string body, string? apiKey = "sk-test")
    {
        var settings = new InMemorySettingsStore();
        var providers = new AiProviderProfileStore(settings, new Services.Fakes.InMemorySecretStore());
        var profile = new AiProviderProfile
        {
            Name = "test",
            BaseUrl = baseUrl,
            VisionModel = "vision-model",
            TextModel = "text-model",
        };
        profile.ProviderKind = kind;
        providers.SaveProfile(profile, apiKey);
        var handler = new StubHandler(status, body);
        return (new ProviderConnectionTests(providers, new HttpClient(handler)), profile, handler);
    }

    [Fact]
    public async Task AnthropicVisionTestUsesMessagesApiAndReturnsReply()
    {
        var (tests, profile, handler) = Create(
            ProviderKind.Anthropic,
            "https://api.anthropic.com",
            HttpStatusCode.OK,
            """{"content":[{"type":"text","text":"SNAPKIT 2026"}]}""");

        var result = await tests.TestConnectionAsync(profile);

        Assert.True(result.Ok, result.Message);
        Assert.Equal("SNAPKIT 2026", result.Message);
        var request = Assert.Single(handler.Requests);
        Assert.EndsWith("/v1/messages", request.RequestUri!.AbsolutePath);
        Assert.True(request.Headers.Contains("x-api-key"));
    }

    [Fact]
    public async Task WrongKeyReportsServerErrorInsteadOfSuccess()
    {
        var (tests, profile, _) = Create(
            ProviderKind.OpenAICompatible,
            "https://api.example.com/v1",
            HttpStatusCode.Unauthorized,
            """{"error":{"message":"Invalid API key"}}""");

        var text = await tests.TestTextModelAsync(profile);

        Assert.False(text.Ok);
        Assert.Contains("Invalid API key", text.Message);
    }

    [Fact]
    public async Task MissingKeyFailsWithoutNetwork()
    {
        var (tests, profile, handler) = Create(
            ProviderKind.GoogleGemini,
            "https://generativelanguage.googleapis.com",
            HttpStatusCode.OK,
            "{}",
            apiKey: null);

        var result = await tests.TestVisionModelAsync(profile);

        Assert.False(result.Ok);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void TestImageIsAJpeg()
    {
        var bytes = ProviderConnectionTests.RenderTestImageJpeg();
        Assert.True(bytes.Length > 1000);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xD8, bytes[1]);
    }
}
