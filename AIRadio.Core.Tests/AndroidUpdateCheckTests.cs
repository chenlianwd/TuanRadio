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

    [Fact]
    public void FindLatest_CarriesTheReleaseNotesFromTheBody()
    {
        var json = """
        [{"tag_name":"android-v0.5.0","draft":false,"prerelease":false,
          "html_url":"https://github.com/o/r/releases/tag/android-v0.5.0",
          "body":"## 本版更新\n- 新增电台流派\n- 修复锁屏歌词\n- 支持深浅色\n- 第四条不显示",
          "assets":[{"name":"TuanRadio-Android-v0.5.0-arm64.apk"}]}]
        """;

        var info = AndroidUpdateCheck.FindLatest(json, "0.2.0");

        Assert.Equal("0.5.0", info.LatestVersion);
        Assert.Equal(new[] { "新增电台流派", "修复锁屏歌词", "支持深浅色" }, info.ReleaseNotes);
    }

    [Fact]
    public void FindLatest_NotesBelongToTheNewestRelease_NotAnOlderOne()
    {
        var json = """
        [
          {"tag_name":"android-v0.3.0","draft":false,"prerelease":false,"html_url":"u3","body":"## 本版更新\n- 旧版本的说明","assets":[{"name":"a.apk"}]},
          {"tag_name":"android-v0.4.0","draft":false,"prerelease":false,"html_url":"u4","body":null,"assets":[{"name":"b.apk"}]}
        ]
        """;

        var info = AndroidUpdateCheck.FindLatest(json, "0.2.0");

        Assert.Equal("0.4.0", info.LatestVersion);
        Assert.Empty(info.ReleaseNotes);
    }

    [Fact]
    public void FindLatest_ReleasesWithoutABody_LeaveNotesEmpty()
    {
        var info = AndroidUpdateCheck.FindLatest(ReleasesJson, "0.2.0");

        Assert.Equal("0.4.0", info.LatestVersion);
        Assert.Empty(info.ReleaseNotes);
    }

    [Fact]
    public void FindLatest_CarriesTheApkDownloadAddressAndSize()
    {
        var json = """
        [{"tag_name":"android-v0.5.0","draft":false,"prerelease":false,
          "html_url":"https://github.com/o/r/releases/tag/android-v0.5.0",
          "assets":[
            {"name":"SHA256SUMS.txt","size":120,"browser_download_url":"https://github.com/o/r/releases/download/android-v0.5.0/SHA256SUMS.txt"},
            {"name":"TuanRadio-Android-v0.5.0-arm64.apk","size":23567890,
             "browser_download_url":"https://github.com/o/r/releases/download/android-v0.5.0/TuanRadio-Android-v0.5.0-arm64.apk"}]}]
        """;

        var info = AndroidUpdateCheck.FindLatest(json, "0.2.0");

        Assert.Equal("0.5.0", info.LatestVersion);
        Assert.Equal("https://github.com/o/r/releases/download/android-v0.5.0/TuanRadio-Android-v0.5.0-arm64.apk", info.ApkUrl);
        Assert.Equal(23567890, info.ApkSize);
        Assert.True(info.CanInstallInApp);
        Assert.Equal("https://github.com/o/r/releases/download/android-v0.5.0/SHA256SUMS.txt", info.ChecksumsUrl);
    }

    [Theory]
    [InlineData("sha256:bad")]
    [InlineData("sha256:zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("sha1:abc")]
    public void InvalidDigest_WithoutManifest_OnlyOffersReleasePage(string digest)
    {
        var info = AndroidUpdateCheck.FindLatest($$"""
            [{"tag_name":"android-v1.0.1","html_url":"page","assets":[
                {"name":"app.apk","browser_download_url":"apk","digest":"{{digest}}"}]}]
            """, "1.0.0");
        Assert.Equal("page", info.ReleasePageUrl);
        Assert.False(info.CanInstallInApp);
    }

    [Fact]
    public void FindLatest_AnApkWithoutADownloadAddress_StillCounts_LeavesTheAddressEmpty()
    {
        // 刚上传、接口还没回填地址的附件：照样算带安装包的发布，只是应用内下不了
        var info = AndroidUpdateCheck.FindLatest(ReleasesJson, "0.2.0");

        Assert.Equal("0.4.0", info.LatestVersion);
        Assert.Null(info.ApkUrl);
        Assert.Null(info.ApkSize);
    }

    [Fact]
    public void FindLatest_FeedWithANonObjectAsset_SkipsItAndDoesNotThrow()
    {
        // 附件列表里混进了不是对象的东西（接口变过、或被截坏的那一条）：跳过它，别让整个检查炸掉
        var json = """
        [{"tag_name":"android-v0.5.0","draft":false,"prerelease":false,
          "html_url":"u5",
          "assets":["TuanRadio-Android-v0.5.0-arm64.apk",{"name":"TuanRadio-Android-v0.5.0-arm64.apk","size":10,"browser_download_url":"u5apk"}]}]
        """;

        var info = AndroidUpdateCheck.FindLatest(json, "0.2.0");

        Assert.Equal("0.5.0", info.LatestVersion);
        Assert.Equal("u5apk", info.ApkUrl);
        Assert.False(info.CanInstallInApp);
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
