using System.Net;
using System.Text.Json;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class CloudSttServiceTests
{
    [Theory]
    [InlineData("https://api.openai.com/v1/", "https://api.openai.com/v1/audio/transcriptions")]
    [InlineData("https://open.bigmodel.cn/api/paas/v4/audio/transcriptions/", "https://open.bigmodel.cn/api/paas/v4/audio/transcriptions")]
    public void ComposeTranscriptionEndpoint(string address, string expected)
    {
        Assert.True(CloudSttService.TryGetEndpoint(address, out var endpoint));
        Assert.Equal(expected, endpoint!.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://asr.example/v1")]
    [InlineData("https://user:password@asr.example/v1")]
    [InlineData("https://asr.example/v1?key=secret")]
    [InlineData("https://asr.example/v1#route")]
    public void RejectUnsafeOrAmbiguousAddress(string address)
        => Assert.False(CloudSttService.TryGetEndpoint(address, out _));

    [Theory]
    [InlineData("https://open.bigmodel.cn/api/paas/v4", "glm-asr-2512", true)]
    [InlineData("https://api.openai.com/v1", "whisper-1", false)]
    public async Task SendsWavAndModelAndParsesText(string address, string model, bool zhipu)
    {
        Assert.True(CloudSttService.TryGetEndpoint(address, out var endpoint));
        var audio = new byte[] { 82, 73, 70, 70, 0, 1 };
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, audio);
            using var client = new HttpClient(new Handler(async (request, token) =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal(endpoint, request.RequestUri);
                Assert.Equal("Bearer test-key", request.Headers.Authorization?.ToString());

                var fields = Assert.IsType<MultipartFormDataContent>(request.Content)
                    .ToDictionary(field => field.Headers.ContentDisposition!.Name!.Trim('"'));
                Assert.Equal(model, await fields["model"].ReadAsStringAsync(token));
                Assert.Equal("audio/wav", fields["file"].Headers.ContentType?.MediaType);
                Assert.Equal("recording.wav", fields["file"].Headers.ContentDisposition?.FileName?.Trim('"'));
                Assert.Equal(audio, await fields["file"].ReadAsByteArrayAsync(token));
                Assert.Equal(zhipu, fields.ContainsKey("stream"));
                if (zhipu)
                    Assert.Equal("false", await fields["stream"].ReadAsStringAsync(token));

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"text\":\" 放一首歌 \"}") };
            }));
            var result = await new CloudSttService(client).TranscribeAsync(endpoint!, model, "test-key", path, CancellationToken.None);
            Assert.Equal("放一首歌", result);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AuthFailureOmitsRemoteBody()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("private response") })));
            var service = new CloudSttService(client);
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() => service.TranscribeAsync(
                new Uri("https://asr.example/audio/transcriptions"), "model", "test-key", path, CancellationToken.None));
            Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
            Assert.DoesNotContain("private response", failure.Message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FormatFailure_FollowsInterfaceLanguage()
    {
        Exception[] failures =
        {
            new HttpRequestException(null, null, HttpStatusCode.Unauthorized),
            new HttpRequestException(null, null, HttpStatusCode.Forbidden),
            new HttpRequestException(null, null, HttpStatusCode.PaymentRequired),
            new HttpRequestException(null, null, HttpStatusCode.TooManyRequests),
            new HttpRequestException(null, null, HttpStatusCode.NotFound),
            new HttpRequestException(null, null, HttpStatusCode.BadRequest),
            new OperationCanceledException(),
            new InvalidDataException(),
            new JsonException(),
            new HttpRequestException("boom"),
        };

        var original = AppLanguage.Current;
        try
        {
            AppLanguage.Apply("zh");
            Assert.All(failures, failure => Assert.Contains(CloudSttService.FormatFailure(failure), IsChinese));

            AppLanguage.Apply("en");
            Assert.All(failures, failure => Assert.DoesNotContain(CloudSttService.FormatFailure(failure), IsChinese));
        }
        finally
        {
            AppLanguage.Apply(original);
        }
    }

    private static bool IsChinese(char character) => character is >= '\u4e00' and <= '\u9fff';

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }
}
