using System.Net;
using System.Net.Http;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Tests;

public sealed class AndroidUpdateCheckTests
{
    // 桌面版的标签、草稿、预发布、不带安装包的发布都不算数
    private const string ReleasesJson = """
    [
      {"tag_name":"v9.9.9","draft":false,"prerelease":false,"html_url":"https://github.com/o/r/releases/tag/v9.9.9",
       "assets":[{"name":"TuanRadio-win-Setup.exe"}]},
      {"tag_name":"android-v0.2.0","draft":false,"prerelease":false,"html_url":"https://github.com/o/r/releases/tag/android-v0.2.0",
       "assets":[{"name":"TuanRadio-Android-v0.2.0-arm64.apk"},{"name":"SHA256SUMS.txt"}]},
      {"tag_name":"android-v0.6.0","draft":true,"prerelease":false,"html_url":"https://github.com/o/r/releases/tag/android-v0.6.0",
       "assets":[{"name":"TuanRadio-Android-v0.6.0-arm64.apk"}]},
      {"tag_name":"android-v0.5.0-rc1","draft":false,"prerelease":true,"html_url":"https://github.com/o/r/releases/tag/android-v0.5.0-rc1",
       "assets":[{"name":"TuanRadio-Android-v0.5.0-rc1-arm64.apk"}]},
      {"tag_name":"android-v0.4.1","draft":false,"prerelease":false,"html_url":"https://github.com/o/r/releases/tag/android-v0.4.1",
       "assets":[{"name":"notes.txt"}]},
      {"tag_name":"android-v0.3.0","draft":false,"prerelease":false,"html_url":"https://github.com/o/r/releases/tag/android-v0.3.0",
       "assets":[{"name":"TuanRadio-Android-v0.3.0-arm64.apk"}]},
      {"tag_name":"android-v0.4.0","draft":false,"prerelease":false,"html_url":"https://github.com/o/r/releases/tag/android-v0.4.0",
       "assets":[{"name":"TuanRadio-Android-v0.4.0-arm64.apk"},{"name":"SHA256SUMS.txt"}]}
    ]
    """;

    [Fact]
    public void FindLatest_PicksTheNewestPublishedAndroidReleaseWithAnApk()
    {
        var info = AndroidUpdateCheck.FindLatest(ReleasesJson, "0.2.0");

        Assert.Equal("0.2.0", info.CurrentVersion);
        Assert.Equal("0.4.0", info.LatestVersion);
        Assert.Equal("https://github.com/o/r/releases/tag/android-v0.4.0", info.ReleasePageUrl);
        Assert.True(info.Checked);
    }

    [Theory]
    [InlineData("0.4.0")]
    [InlineData("0.4.1")]
    [InlineData("1.0")]
    public void FindLatest_NothingNewerMeansNoUpdate(string currentVersion)
    {
        var info = AndroidUpdateCheck.FindLatest(ReleasesJson, currentVersion);

        Assert.Null(info.LatestVersion);
        Assert.Null(info.ReleasePageUrl);
        Assert.True(info.Checked);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("v0.2.0")]
    [InlineData("")]
    [InlineData("  ")]
    public void FindLatest_UnreadableCurrentVersionMeansNoCheck(string currentVersion)
    {
        var info = AndroidUpdateCheck.FindLatest(ReleasesJson, currentVersion);

        Assert.Null(info.LatestVersion);
        Assert.False(info.Checked);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("[")]
    [InlineData("{\"tag_name\":\"android-v9.9.9\"}")]      // 是 JSON，但不是列表
    public void FindLatest_UnreadableFeedMeansNoCheck(string json)
    {
        var info = AndroidUpdateCheck.FindLatest(json, "0.1.0");

        Assert.Null(info.LatestVersion);
        Assert.False(info.Checked);
    }

    [Fact]
    public async Task CheckAsync_SendsUserAgentAndParsesTheFeed()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReleasesJson) });
        using var client = new HttpClient(handler);

        var info = await AndroidUpdateCheck.CheckAsync(client, "0.2.0", CancellationToken.None);

        Assert.Equal("0.4.0", info.LatestVersion);
        Assert.True(info.Checked);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(AndroidUpdateCheck.ReleasesApiUrl, request.RequestUri?.AbsoluteUri);
        Assert.Contains("TuanRadio-Android", request.Headers.UserAgent.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]          // 匿名访问被限流时 GitHub 回 403
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task CheckAsync_UnsuccessfulResponseMeansNoCheck(HttpStatusCode status)
    {
        using var client = new HttpClient(new StubHandler(() => new HttpResponseMessage(status)));

        var info = await AndroidUpdateCheck.CheckAsync(client, "0.2.0", CancellationToken.None);

        Assert.Null(info.LatestVersion);
        Assert.False(info.Checked);
    }

    [Fact]
    public async Task CheckAsync_NetworkFailureMeansNoCheck()
    {
        using var client = new HttpClient(new StubHandler(() => throw new HttpRequestException("offline")));

        var info = await AndroidUpdateCheck.CheckAsync(client, "0.2.0", CancellationToken.None);

        Assert.Equal("0.2.0", info.CurrentVersion);
        Assert.Null(info.LatestVersion);
        Assert.False(info.Checked);
    }

    [Fact]
    public async Task CheckAsync_CallerCancellationStillPropagates()
    {
        using var client = new HttpClient(new StubHandler(() => throw new OperationCanceledException()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => AndroidUpdateCheck.CheckAsync(client, "0.2.0", cts.Token));
    }

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond());
        }
    }
}
