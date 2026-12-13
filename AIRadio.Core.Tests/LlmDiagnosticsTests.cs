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

    private sealed class ResponseHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent($$$"""{"error":{"message":"{{{PrivateResponseText}}}"}}""")
            });
    }
}
