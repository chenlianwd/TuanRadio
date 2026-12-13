using System.Net;
using AIRadio.Desktop.Services;

namespace AIRadio.Core.Tests.Android;

public sealed class ExperimentalSourceResponseTests
{
    // 2026-12-13 现有两个搜索入口的最终响应。HTTP 200 也不能视为搜索成功。
    [Theory]
    [InlineData("kuwo", """{"success":false,"message":"The request is illegal!"}""")]
    [InlineData("migu", "<!doctype html><html lang=zh-CN></html>")]
    public async Task RejectedSearchIsNotAnEmptyCatalog(string source, string body)
    {
        using var http = new HttpClient(new ResponseHandler(body));
        IMusicSearchService service = source == "kuwo" ? new KuwoMusicService(http) : new MiguMusicService(http);
        var error = await Assert.ThrowsAsync<MusicSourceBusinessException>(() => service.SearchAsync("晴天", 3));
        Assert.Equal(MusicSourceFailureKind.ApiBroken, error.Kind);
    }

    private sealed class ResponseHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
