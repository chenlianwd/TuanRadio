using System.Net;
using System.Text.Json;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Netease;

namespace AIRadio.NativeProviders.Tests;

public sealed class NeteaseRequestDifferentialTests
{
    private static (NeteaseRequestBuilder Builder, JsonDocument Fixture) CreateDeterministicBuilder()
    {
        var fixture = FixtureLoader.Load("netease-golden.json");
        var ctx = fixture.RootElement.GetProperty("deterministicContext");
        var session = new NeteaseSessionContext(
            DeviceId: ctx.GetProperty("deviceId").GetString()!,
            Wnmcid: ctx.GetProperty("wnmcid").GetString()!,
            AnonymousToken: ctx.GetProperty("anonymousToken").GetString()!,
            OverrideNtesNuid: ctx.GetProperty("ntesNuid").GetString()!,
            OverrideNmtid: ctx.GetProperty("nmtid").GetString()!,
            OverrideRequestId: ctx.GetProperty("requestId").GetString()!,
            OverrideWeapiSecretKey: ctx.GetProperty("weapiSecretKey").GetString()!);
        var runtime = new FixedNativeRuntime(ctx.GetProperty("fixedNowMs").GetInt64());
        return (new NeteaseRequestBuilder(session, runtime), fixture);
    }

    private static void AssertRequestMatchesExpected(NativeHttpRequestSpec actual, JsonElement expected)
    {
        Assert.Equal(expected.GetProperty("method").GetString(), actual.Method.Method);
        Assert.Equal(expected.GetProperty("url").GetString(), actual.Url);
        Assert.Equal(expected.GetProperty("data").GetString(), actual.Body);

        var expectedHeaders = expected.GetProperty("headers");
        foreach (var header in expectedHeaders.EnumerateObject())
        {
            Assert.True(actual.Headers.TryGetValue(header.Name, out var actualValue),
                $"Missing header '{header.Name}'");
            Assert.Equal(header.Value.GetString(), actualValue);
        }
        Assert.Equal(expectedHeaders.EnumerateObject().Count(), actual.Headers.Count);
    }

    [Fact]
    public void SearchRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("search");
            var input = vec.GetProperty("input");

            var actual = builder.BuildSearchRequest(
                keywords: input.GetProperty("keywords").GetString()!,
                limit: input.GetProperty("limit").GetInt32(),
                offset: input.GetProperty("offset").GetInt32(),
                type: input.GetProperty("type").GetInt32(),
                cookie: input.GetProperty("cookie").GetString());

            AssertRequestMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void SongUrlV1Request_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("songUrlV1");
            var input = vec.GetProperty("input");

            var actual = builder.BuildSongUrlV1Request(
                trackId: "netease:" + input.GetProperty("id").GetString()!,
                level: input.GetProperty("level").GetString()!,
                cookie: input.GetProperty("cookie").GetString());

            AssertRequestMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void LoginQrKeyRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("loginQrKey");
            var input = vec.GetProperty("input");

            var actual = builder.BuildCreateQrKeyRequest(input.GetProperty("cookie").GetString());

            AssertRequestMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void LoginQrCheckRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("loginQrCheck");
            var input = vec.GetProperty("input");

            var actual = builder.BuildCheckQrRequest(
                unikey: input.GetProperty("key").GetString()!,
                cookie: input.GetProperty("cookie").GetString());

            AssertRequestMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void LoginStatusRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("loginStatus");
            var input = vec.GetProperty("input");

            var actual = builder.BuildLoginStatusRequest(input.GetProperty("cookie").GetString());

            AssertRequestMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void RegisterAnonymousRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("registerAnonymous");
            var input = vec.GetProperty("input");

            var actual = builder.BuildRegisterAnonymousRequest(input.GetProperty("deviceId").GetString()!);

            AssertRequestMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public async Task NativeClient_EndToEndResponseShaping_MatchesDesktopServiceExpectations()
    {
        var handler = new RecordingHttpMessageHandler((req, idx) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            return path switch
            {
                "/weapi/register/anonimous" => RecordingHttpMessageHandler.JsonResponse(
                    """{"code":200,"userId":999}""",
                    HttpStatusCode.OK,
                    ("Set-Cookie", "MUSIC_A=SYNTH_ANON_TOKEN; Max-Age=2147483647; Domain=.music.163.com; Path=/")),
                "/eapi/login/qrcode/unikey" => RecordingHttpMessageHandler.JsonResponse(
                    """{"code":200,"unikey":"synthetic-unikey-42"}"""),
                "/eapi/login/qrcode/client/login" => RecordingHttpMessageHandler.JsonResponse(
                    """{"code":803,"message":"授权登录成功"}""",
                    HttpStatusCode.OK,
                    ("Set-Cookie", "MUSIC_U=SYNTH_USER_COOKIE; Domain=.music.163.com; Path=/"),
                    ("Set-Cookie", "__csrf=SYNTH_CSRF; Domain=.music.163.com; Path=/")),
                "/weapi/w/nuser/account/get" => RecordingHttpMessageHandler.JsonResponse(
                    """{"code":200,"account":{"vipType":11},"profile":{"nickname":"SyntheticDJ","vipType":11}}"""),
                _ => throw new InvalidOperationException($"Unexpected path: {path}"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new NativeNeteaseApiClient(http);

        // 1. Register anonymous caches MUSIC_A into session
        var anonRes = await client.RegisterAnonymousAsync();
        Assert.Equal("SYNTH_ANON_TOKEN", client.CurrentSession.AnonymousToken);
        using (var doc = JsonDocument.Parse(anonRes.BodyJson))
        {
            Assert.Contains("MUSIC_A=SYNTH_ANON_TOKEN", doc.RootElement.GetProperty("cookie").GetString());
            Assert.DoesNotContain("Domain=", doc.RootElement.GetProperty("cookie").GetString());
        }

        // 2. QR key wraps { data: { unikey }, code: 200 }
        var qrKeyRes = await client.CreateQrKeyAsync();
        using (var doc = JsonDocument.Parse(qrKeyRes.BodyJson))
        {
            Assert.Equal(200, doc.RootElement.GetProperty("code").GetInt32());
            Assert.Equal("synthetic-unikey-42", doc.RootElement.GetProperty("data").GetProperty("unikey").GetString());
        }
        Assert.Equal("https://music.163.com/login?codekey=synthetic-unikey-42", client.BuildQrLoginUrl("synthetic-unikey-42"));

        // 3. QR check attaches cleaned Set-Cookie as cookie property
        var qrCheckRes = await client.CheckQrStatusAsync("synthetic-unikey-42");
        using (var doc = JsonDocument.Parse(qrCheckRes.BodyJson))
        {
            Assert.Equal(803, doc.RootElement.GetProperty("code").GetInt32());
            var cookie = doc.RootElement.GetProperty("cookie").GetString()!;
            Assert.Contains("MUSIC_U=SYNTH_USER_COOKIE", cookie);
            Assert.Contains("__csrf=SYNTH_CSRF", cookie);
            Assert.DoesNotContain("Domain=", cookie);
        }

        // 4. Login status wraps { data: { account, profile } }
        var statusRes = await client.GetLoginStatusAsync("MUSIC_U=SYNTH_USER_COOKIE; __csrf=SYNTH_CSRF");
        using (var doc = JsonDocument.Parse(statusRes.BodyJson))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal("SyntheticDJ", data.GetProperty("profile").GetProperty("nickname").GetString());
            Assert.Equal(11, data.GetProperty("profile").GetProperty("vipType").GetInt32());
        }
    }

    [Fact]
    public async Task NativeClient_PreservesRawBody_WhenUpstreamReturnsNonJsonError()
    {
        var handler = new RecordingHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>502 Bad Gateway</html>"),
        });
        using var http = new HttpClient(handler);
        var client = new NativeNeteaseApiClient(http);

        var qrRes = await client.CreateQrKeyAsync();
        Assert.Equal("<html>502 Bad Gateway</html>", qrRes.BodyJson);

        var statusRes = await client.GetLoginStatusAsync("MUSIC_U=SYNTH");
        Assert.Equal(HttpStatusCode.BadGateway, statusRes.StatusCode);
        Assert.Equal("<html>502 Bad Gateway</html>", statusRes.BodyJson);
    }

    [Fact]
    public async Task NativeClient_CreateQrKey_AutoRegistersAnonymousTokenBeforeRequest()
    {
        var paths = new List<string>();
        string? qrCookieHeader = null;
        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            paths.Add(path);
            if (path == "/weapi/register/anonimous")
            {
                return RecordingHttpMessageHandler.JsonResponse(
                    """{"code":200,"userId":12345}""",
                    HttpStatusCode.OK,
                    ("Set-Cookie", "MUSIC_A=AUTO_ANON_TOKEN; Path=/; Domain=.music.163.com"));
            }
            if (path == "/eapi/login/qrcode/unikey")
            {
                qrCookieHeader = req.Headers.TryGetValues("Cookie", out var vals) ? string.Join("; ", vals) : null;
                return RecordingHttpMessageHandler.JsonResponse("""{"code":200,"unikey":"auto-key-99"}""");
            }
            throw new InvalidOperationException($"Unexpected path: {path}");
        });

        using var http = new HttpClient(handler);
        var client = new NativeNeteaseApiClient(http);

        var res = await client.CreateQrKeyAsync();
        Assert.Equal(["/weapi/register/anonimous", "/eapi/login/qrcode/unikey"], paths);
        Assert.Equal("AUTO_ANON_TOKEN", client.CurrentSession.AnonymousToken);
        Assert.Contains("MUSIC_A=AUTO_ANON_TOKEN", qrCookieHeader ?? string.Empty);
        using var doc = JsonDocument.Parse(res.BodyJson);
        Assert.Equal("auto-key-99", doc.RootElement.GetProperty("data").GetProperty("unikey").GetString());
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", "MUSIC_U=0123456789abcdef0123456789abcdef")]
    [InlineData("\"0123456789abcdef0123456789abcdef\"", "MUSIC_U=0123456789abcdef0123456789abcdef")]
    [InlineData("Cookie: MUSIC_U=abc123; __csrf=xyz", "MUSIC_U=abc123; __csrf=xyz")]
    [InlineData("music_u=abc123; NMTID=456", "MUSIC_U=abc123; NMTID=456")]
    [InlineData("   ", null)]
    [InlineData("short", null)]
    [InlineData("__csrf=only_csrf", null)]
    [InlineData("MUSIC_U=abc\r\nX-Injected: 1", null)]
    public void NeteaseAccountService_NormalizeCookieInput_ValidatesAndNormalizes(string input, string? expected)
    {
        Assert.Equal(expected, AIRadio.Desktop.Services.NeteaseAccountService.NormalizeCookieInput(input));
    }
}
