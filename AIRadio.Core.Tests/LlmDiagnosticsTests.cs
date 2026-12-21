using System.Net;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Serilog;

namespace AIRadio.Desktop.Tests;

[CollectionDefinition(nameof(LlmDiagnosticsTests), DisableParallelization = true)]
public sealed class LlmDiagnosticsCollection { }

[Collection(nameof(LlmDiagnosticsTests))]
public sealed class LlmDiagnosticsTests
{
    private const string PrivateResponseText = "private-response-fixture-38f6d2";

    [Theory]
    [InlineData("openai", HttpStatusCode.BadRequest)]
    [InlineData("openai", HttpStatusCode.OK)]
    [InlineData("anthropic", HttpStatusCode.TooManyRequests)]
    [InlineData("anthropic", HttpStatusCode.OK)]
    public async Task ChatFailure_KeepsResponseTextOutOfPersistedAndSharedLogs(string provider, HttpStatusCode statusCode)
    {
        var directory = Path.Combine(Path.GetTempPath(), "tuanradio-llm-log-" + Guid.NewGuid().ToString("N"));
        var previousLogger = Log.Logger;
        try
        {
            using var sink = new RetainedFileLogSink(directory, "diagnostics-");
            using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            Log.Logger = logger;
            using var client = new HttpClient(new ResponseHandler(statusCode));
            var service = new LLMService(client);
            service.Configure(new LLMConfig
            {
                Provider = provider,
                BaseUrl = "https://provider.example",
                Model = "test-model",
                ApiKey = "test-api-key"
            });

            var failure = await Assert.ThrowsAsync<LlmApiException>(() => service.ChatRawAsync("Hello", CancellationToken.None));
            Log.Error(failure, "Chat caller recorded a failure");

            var shared = sink.ReadRecentText(64 * 1024);
            Assert.Contains(statusCode == HttpStatusCode.OK ? "response format" : $"API error {(int)statusCode}", shared);
            Assert.Contains("Chat caller recorded a failure", shared);
            Assert.DoesNotContain(PrivateResponseText, shared);
            if (statusCode != HttpStatusCode.OK)
                Assert.Contains(PrivateResponseText, failure.Failure.ServerMessage);
        }
        finally
        {
            Log.Logger = previousLogger;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    // 形状不在脱敏规则里的密钥：服务端若在报错里原样回显，只能靠「这把密钥刚才发过去」来认
    private const string KeyInUse = "AIzaFixture38f6d2c1b3a54d6e8f0a1122";

    [Theory]
    [InlineData("openai", HttpStatusCode.Unauthorized)]
    [InlineData("openai", HttpStatusCode.TooManyRequests)]
    [InlineData("anthropic", HttpStatusCode.Unauthorized)]
    [InlineData("anthropic", HttpStatusCode.TooManyRequests)]
    public async Task ChatFailure_ServerEchoOfTheKeyInUse_StaysOutOfFailureTextAndLogs(string provider, HttpStatusCode statusCode)
    {
        var directory = Path.Combine(Path.GetTempPath(), "tuanradio-llm-log-" + Guid.NewGuid().ToString("N"));
        var previousLogger = Log.Logger;
        try
        {
            using var sink = new RetainedFileLogSink(directory, "diagnostics-");
            using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            Log.Logger = logger;
            using var client = new HttpClient(new EchoHandler(statusCode, KeyInUse));
            var service = new LLMService(client);
            service.Configure(new LLMConfig
            {
                Provider = provider,
                BaseUrl = "https://provider.example",
                Model = "test-model",
                ApiKey = KeyInUse
            });

            var failure = await Assert.ThrowsAsync<LlmApiException>(() => service.ChatRawAsync("Hello", CancellationToken.None));
            Log.Error(failure, "Chat caller recorded a failure");

            Assert.Contains($"API error {(int)statusCode}", sink.ReadRecentText(64 * 1024));
            Assert.Contains("server echoed", failure.Failure.ServerMessage ?? failure.Failure.Detail);
            Assert.DoesNotContain(KeyInUse, failure.Failure.ServerMessage ?? string.Empty);
            Assert.DoesNotContain(KeyInUse, failure.Failure.Detail);
            Assert.DoesNotContain(KeyInUse, ApiFailureLocalization.FormatWithPrefix("未能连接", "Couldn't connect", failure.Failure));
            Assert.DoesNotContain(KeyInUse, sink.ReadRecentText(64 * 1024));
        }
        finally
        {
            Log.Logger = previousLogger;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ResponseHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent($$$"""{"error":{"message":"{{{PrivateResponseText}}}"}}""")
            });
    }

    // 服务端在报错原话里回显这次用的密钥
    private sealed class EchoHandler(HttpStatusCode statusCode, string key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent($$$"""{"error":{"message":"server echoed {{{key}}} for this request"}}""")
            });
    }
}

[Collection(nameof(LlmDiagnosticsTests))]
public sealed class ExternalTtsDiagnosticsTests
{
    private const string KeyInUse = "gsk_ttsFixture38f6d2c1b3a54d6e8f0a";

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.OK)]
    public async Task ServerEchoOfTheApiKey_StaysOutOfPersistedAndSharedLogs(HttpStatusCode statusCode)
    {
        var directory = Path.Combine(Path.GetTempPath(), "tuanradio-tts-log-" + Guid.NewGuid().ToString("N"));
        var previousLogger = Log.Logger;
        try
        {
            using var sink = new RetainedFileLogSink(directory, "diagnostics-");
            using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            Log.Logger = logger;
            // 401：错误状态码；200 但正文不是音频（JSON 报错）：另一条拼正文的分支
            var echo = statusCode == HttpStatusCode.OK ? KeyInUse.Replace("_", @"\u005f") : KeyInUse;
            using var http = new HttpClient(new EchoHandler(statusCode, echo));
            using var router = new TtsRouterService(http, null, new StubTtsService());
            await router.SynthesizeAsync(new TtsSynthesisRequest
            {
                Text = "你好",
                AllowFallbackToEdge = true,
                UseApiKeyOverride = true,
                ApiKeyOverride = KeyInUse,
                CustomTts = new CharacterTtsConfig
                {
                    Engine = TtsEngineKinds.OpenAiCompatible,
                    BaseUrl = "https://tts.example.com/v1"
                }
            });

            var shared = sink.ReadRecentText(64 * 1024);
            Assert.Contains("falling back to Edge TTS", shared);
            Assert.Contains("server echoed", shared);
            Assert.Contains("[redacted]", shared);
            Assert.DoesNotContain(KeyInUse, shared);
        }
        finally
        {
            Log.Logger = previousLogger;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class EchoHandler(HttpStatusCode statusCode, string key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent($$$"""{"error":{"message":"server echoed {{{key}}} for this request"}}""")
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            return Task.FromResult(response);
        }
    }

    private sealed class StubTtsService : ITtsService
    {
        public Task<byte[]> SynthesizeAsync(string text, string voiceId, string emotion = "neutral")
            => Task.FromResult(Array.Empty<byte>());

        public Task<byte[]> SynthesizeAsync(string text, string voiceId, string emotion, CancellationToken cancellationToken)
            => Task.FromResult(Array.Empty<byte>());

        public Task<IReadOnlyList<VoiceOption>> GetVoicesAsync()
            => Task.FromResult<IReadOnlyList<VoiceOption>>(Array.Empty<VoiceOption>());
    }
}
