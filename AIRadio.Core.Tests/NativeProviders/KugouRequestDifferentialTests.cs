using System.Net;
using System.Text.Json;
using AIRadio.NativeProviders.Kugou;

namespace AIRadio.NativeProviders.Tests;

public sealed class KugouRequestDifferentialTests
{
    private static (KugouRequestBuilder Builder, string AuthCookie, JsonDocument Fixture) CreateDeterministicBuilder(
        KugouApiOptions? options = null)
    {
        var fixture = FixtureLoader.Load("kugou-golden.json");
        var ctx = fixture.RootElement.GetProperty("deterministicContext");

        var device = new KugouDeviceProfile(
            Guid: ctx.GetProperty("guid").GetString()!,
            Mid: ctx.GetProperty("mid").GetString()!,
            Dev: ctx.GetProperty("dev").GetString()!,
            Mac: ctx.GetProperty("mac").GetString()!,
            WebGl: ctx.GetProperty("webgl").GetString()!);

        var cookie = string.Join(';',
            $"dfid={ctx.GetProperty("dfid").GetString()}",
            $"token={ctx.GetProperty("token").GetString()}",
            $"userid={ctx.GetProperty("userid").GetString()}",
            $"auth={ctx.GetProperty("auth").GetString()}");

        var runtime = new FixedNativeRuntime(ctx.GetProperty("fixedNowMs").GetInt64());
        return (new KugouRequestBuilder(device, options, runtime), cookie, fixture);
    }

    private static void AssertPreparedMatchesExpected(KugouPreparedRequest actual, JsonElement expected)
    {
        Assert.Equal(expected.GetProperty("method").GetString(), actual.Spec.Method.Method);
        Assert.Equal(expected.GetProperty("baseURL").GetString()!.TrimEnd('/'), actual.BaseUrl);
        Assert.Equal(expected.GetProperty("url").GetString(), actual.Path);
        Assert.Equal(expected.GetProperty("data").GetString(), actual.Spec.Body ?? string.Empty);

        var expectedParams = expected.GetProperty("params");
        foreach (var param in expectedParams.EnumerateObject())
        {
            var expectedVal = param.Value.ValueKind == JsonValueKind.String
                ? param.Value.GetString()!
                : param.Value.GetRawText();
            Assert.True(actual.QueryParams.TryGetValue(param.Name, out var actualVal),
                $"Missing query parameter '{param.Name}'");
            Assert.Equal(expectedVal, actualVal);
        }
        Assert.Equal(expectedParams.EnumerateObject().Count(), actual.QueryParams.Count);

        var expectedHeaders = expected.GetProperty("headers");
        foreach (var header in expectedHeaders.EnumerateObject())
        {
            Assert.True(actual.Spec.Headers.TryGetValue(header.Name, out var actualVal),
                $"Missing header '{header.Name}'");
            Assert.Equal(header.Value.GetString(), actualVal);
        }
        Assert.Equal(expectedHeaders.EnumerateObject().Count(), actual.Spec.Headers.Count);
    }

    [Fact]
    public void SearchRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("search");
            var input = vec.GetProperty("input");

            var actual = builder.BuildSearchRequest(
                keywords: input.GetProperty("keywords").GetString()!,
                page: input.GetProperty("page").GetInt32(),
                pageSize: input.GetProperty("pagesize").GetInt32(),
                cookie: cookie);

            AssertPreparedMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void SongUrlRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("songUrl");
            var input = vec.GetProperty("input");

            var actual = builder.BuildSongUrlRequest(
                hash: "kugou:" + input.GetProperty("hash").GetString()!,
                quality: input.GetProperty("quality").GetString()!,
                albumId: input.GetProperty("album_id").GetInt64(),
                albumAudioId: input.GetProperty("album_audio_id").GetInt64(),
                cookie: cookie);

            AssertPreparedMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void SongAuthAndSongUrlAuthRequests_MatchNodeProxyRequests_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var authVec = fixture.RootElement.GetProperty("requests").GetProperty("songAuth");
            var authInput = authVec.GetProperty("input");
            var actualAuth = builder.BuildSongAuthRequest(
                hash: authInput.GetProperty("hash").GetString()!,
                albumAudioId: authInput.GetProperty("album_audio_id").GetInt64(),
                auth: authInput.GetProperty("auth").GetString(),
                cookie: cookie);
            AssertPreparedMatchesExpected(actualAuth, authVec.GetProperty("expected"));

            var urlVec = fixture.RootElement.GetProperty("requests").GetProperty("songUrlAuth");
            var urlInput = urlVec.GetProperty("input");
            var actualUrl = builder.BuildSongUrlAuthRequest(
                hash: urlInput.GetProperty("hash").GetString()!,
                trackAuth: urlInput.GetProperty("trackAuth").GetString()!,
                openTime: urlInput.GetProperty("openTime").GetInt64(),
                quality: urlInput.GetProperty("quality").GetString()!,
                albumId: urlInput.GetProperty("album_id").GetInt64(),
                albumAudioId: urlInput.GetProperty("album_audio_id").GetInt64(),
                cookie: cookie);
            AssertPreparedMatchesExpected(actualUrl, urlVec.GetProperty("expected"));
        }
    }

    [Fact]
    public void PlaylistTracksRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("playlistTracks");
            var input = vec.GetProperty("input");

            var actual = builder.BuildPlaylistTracksRequest(
                listId: input.GetProperty("listid").GetString()!,
                page: input.GetProperty("page").GetInt32(),
                pageSize: input.GetProperty("pagesize").GetInt32(),
                cookie: cookie);

            AssertPreparedMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void UserPlaylistRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("userPlaylist");
            var input = vec.GetProperty("input");

            var actual = builder.BuildUserPlaylistsRequest(
                page: input.GetProperty("page").GetInt32(),
                pageSize: input.GetProperty("pagesize").GetInt32(),
                cookie: cookie);

            AssertPreparedMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void LoginQrKeyAndCheckRequests_MatchNodeProxyRequests_ByteForByte()
    {
        var (builder, _, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var keyVec = fixture.RootElement.GetProperty("requests").GetProperty("loginQrKey");
            AssertPreparedMatchesExpected(builder.BuildCreateQrKeyRequest(), keyVec.GetProperty("expected"));

            var checkVec = fixture.RootElement.GetProperty("requests").GetProperty("loginQrCheck");
            var qrKey = checkVec.GetProperty("input").GetProperty("key").GetString()!;
            AssertPreparedMatchesExpected(builder.BuildCheckQrStatusRequest(qrKey), checkVec.GetProperty("expected"));
        }
    }

    [Fact]
    public void LoginTokenRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("loginToken");
            var tempKey = vec.GetProperty("input").GetProperty("tempKey").GetString()!;

            var actual = builder.BuildRefreshLoginTokenRequest(cookie, overrideTempKey: tempKey);

            AssertPreparedMatchesExpected(actual, vec.GetProperty("expected"));
        }
    }

    [Fact]
    public void RegisterDevRequest_MatchesNodeProxyRequest_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var vec = fixture.RootElement.GetProperty("requests").GetProperty("registerDev");
            var expected = vec.GetProperty("expected");
            var playlistKey = vec.GetProperty("input").GetProperty("playlistAesKey").GetString()!;
            var expectedP = expected.GetProperty("params").GetProperty("p").GetString()!;

            // First verify exact byte-for-byte parity when PKCS#1 p is pinned to the golden value.
            var pinnedActual = builder.BuildRegisterDeviceRequest(
                cookie,
                overridePlaylistAesKey: playlistKey,
                overrideRsaP: expectedP);
            AssertPreparedMatchesExpected(pinnedActual, expected);

            // Second verify live RSAES-PKCS1-v1_5 generation produces a valid 256-hex p and self-consistent signature.
            var liveActual = builder.BuildRegisterDeviceRequest(cookie, overridePlaylistAesKey: playlistKey);
            Assert.Equal(expected.GetProperty("data").GetString(), liveActual.Spec.Body);
            var liveP = liveActual.QueryParams["p"];
            Assert.Equal(256, liveP.Length);
            Assert.NotEqual(expectedP, liveP);

            var paramsWithoutSig = liveActual.QueryParams
                .Where(kvp => kvp.Key != "signature")
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
            Assert.Equal(
                KugouCrypto.SignatureAndroidParams(paramsWithoutSig, liveActual.Spec.Body),
                liveActual.QueryParams["signature"]);
        }
    }

    [Fact]
    public void UserDetailVipAndVerifyRequests_MatchNodeProxyRequests_ByteForByte()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder();
        using (fixture)
        {
            var detailVec = fixture.RootElement.GetProperty("requests").GetProperty("userDetail");
            AssertPreparedMatchesExpected(builder.BuildUserDetailRequest(cookie), detailVec.GetProperty("expected"));

            var vipVec = fixture.RootElement.GetProperty("requests").GetProperty("userVipDetail");
            AssertPreparedMatchesExpected(builder.BuildUserVipDetailRequest(cookie), vipVec.GetProperty("expected"));

            var verifyVec = fixture.RootElement.GetProperty("requests").GetProperty("userVerify");
            AssertPreparedMatchesExpected(builder.BuildUserVerifyRequest(cookie), verifyVec.GetProperty("expected"));
        }
    }

    [Fact]
    public void PreferHttpsOption_UpgradesLegacyHttpEndpoints()
    {
        var (builder, cookie, fixture) = CreateDeterministicBuilder(
            new KugouApiOptions(PreferHttpsForLegacyHttpEndpoints: true));
        using (fixture)
        {
            var loginReq = builder.BuildRefreshLoginTokenRequest(cookie);
            Assert.StartsWith("https://gateway.kugou.com/v5/login_by_token", loginReq.Spec.Url);
            Assert.Equal("login.user.kugou.com", loginReq.Spec.Headers["x-router"]);

            Assert.StartsWith("https://trackercdngz.kugou.com/v1/authorization", builder.BuildSongAuthRequest("AABB", 0, "auth", cookie).Spec.Url);
            Assert.StartsWith("https://trackercdngz.kugou.com/v1/user_verify", builder.BuildUserVerifyRequest(cookie).Spec.Url);
        }
    }

    [Fact]
    public async Task NativeClient_DecryptsSecuParams_RegisterDev_AuthMerge_AndPropagatesSsaCode()
    {
        using var fixture = FixtureLoader.Load("kugou-golden.json");
        var ctx = fixture.RootElement.GetProperty("deterministicContext");
        var loginTokenVec = fixture.RootElement.GetProperty("requests").GetProperty("loginToken");
        var registerDevVec = fixture.RootElement.GetProperty("requests").GetProperty("registerDev");

        var device = new KugouDeviceProfile(
            ctx.GetProperty("guid").GetString()!,
            ctx.GetProperty("mid").GetString()!,
            ctx.GetProperty("dev").GetString()!,
            ctx.GetProperty("mac").GetString()!,
            ctx.GetProperty("webgl").GetString()!);

        var cookie = $"dfid={ctx.GetProperty("dfid").GetString()};token={ctx.GetProperty("token").GetString()};userid={ctx.GetProperty("userid").GetString()};auth={ctx.GetProperty("auth").GetString()}";

        // Verify login_token secu_params merge against golden encrypted payload
        var rawLoginResponse =
            "{\"status\":1,\"data\":{\"userid\":1000001,\"vip_type\":6,\"vip_token\":\"SYNTHETIC_VIP_TOKEN\",\"secu_params\":\"" +
            loginTokenVec.GetProperty("sampleEncryptedSecuParams").GetString() +
            "\"}}";
        var mergedLoginJson = NativeKugouApiClient.MergeDecryptedSecuParams(
            rawLoginResponse,
            loginTokenVec.GetProperty("input").GetProperty("tempKey").GetString()!);
        using (var mergedDoc = JsonDocument.Parse(mergedLoginJson))
        {
            var data = mergedDoc.RootElement.GetProperty("data");
            Assert.Equal("SYNTHETIC_REFRESHED_TOKEN", data.GetProperty("token").GetString());
            Assert.Equal("SYNTHETIC_T1_VAL", data.GetProperty("t1").GetString());
            Assert.Equal(6, data.GetProperty("vip_type").GetInt32());
        }

        // Verify end-to-end HttpClient workflows: auth merge, register_dev decrypt, ssa-code attachment
        var handler = new RecordingHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            return path switch
            {
                "/v1/authorization" => RecordingHttpMessageHandler.JsonResponse(
                    """{"status":1,"data":{"auth":"TRACK_AUTH_OK","open_time":1765400001}}"""),
                "/tracker/v5/url" => RecordingHttpMessageHandler.JsonResponse(
                    """{"status":1,"url":["https://fs.open.kugou.com/synthetic.mp3"]}"""),
                "/v5/url" => RecordingHttpMessageHandler.JsonResponse(
                    """{"status":0,"errcode":20028,"error":"need verify"}""",
                    HttpStatusCode.OK,
                    ("ssa-code", "SSA_EVENT_SYNTH_001")),
                "/risk/v2/r_register_dev" => CreateEncryptedRegisterDevResponse(req),
                _ => throw new InvalidOperationException($"Unexpected path: {path}"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new NativeKugouApiClient(http, device);

        // 1. Auth merge performs song_auth followed by tracker/v5/url
        var mergeRes = await client.GetSongUrlAuthMergeAsync("AABBCC", "128", 123, 456, cookie);
        Assert.Equal(2, handler.Recorded.Count);
        Assert.Contains("/v1/authorization", handler.Recorded[0].Url);
        Assert.Contains("/tracker/v5/url", handler.Recorded[1].Url);
        Assert.Contains("TRACK_AUTH_OK", handler.Recorded[1].Url);
        Assert.Contains("https://fs.open.kugou.com/synthetic.mp3", mergeRes.BodyJson);

        // 2. ssa-code header is exposed on response and injected into body JSON as ssaCode
        var challengeRes = await client.GetSongUrlAsync("AABBCC", "128", 0, 0, cookie);
        Assert.Equal("SSA_EVENT_SYNTH_001", challengeRes.SsaCode);
        using (var doc = JsonDocument.Parse(challengeRes.BodyJson))
        {
            Assert.Equal("SSA_EVENT_SYNTH_001", doc.RootElement.GetProperty("ssaCode").GetString());
            Assert.Equal(20028, doc.RootElement.GetProperty("errcode").GetInt32());
        }

        // 3. register_dev end-to-end binary AES response decryption with deterministic runtime
        var fixedRuntime = new FixedNativeRuntime(ctx.GetProperty("fixedNowMs").GetInt64(), 0, 1, 2, 3, 4, 5);
        var expectedPlaylistKey = KugouCrypto.GenerateRandomString(6, new FixedNativeRuntime(ctx.GetProperty("fixedNowMs").GetInt64(), 0, 1, 2, 3, 4, 5)).ToLowerInvariant();
        var regEncrypted = KugouCrypto.PlaylistAesEncryptWithKey("""{"status":1,"data":{"dfid":"SYNTH_DFID_LIVE_E2E"}}""", expectedPlaylistKey);
        var regHandler = new RecordingHttpMessageHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Convert.FromBase64String(regEncrypted.CipherBase64)),
        });
        using var regHttp = new HttpClient(regHandler);
        var regClient = new NativeKugouApiClient(regHttp, device, runtime: fixedRuntime);
        var regRes = await regClient.RegisterDeviceAsync(cookie);
        using (var regDoc = JsonDocument.Parse(regRes.BodyJson))
        {
            Assert.Equal(1, regDoc.RootElement.GetProperty("status").GetInt32());
            Assert.Equal("SYNTH_DFID_LIVE_E2E", regDoc.RootElement.GetProperty("data").GetProperty("dfid").GetString());
        }

        // 4. Verify golden fixture encrypted register_dev response decryption
        var expectedRegPlain = registerDevVec.GetProperty("expectedDecryptedResponse").GetRawText();
        var actualRegPlain = KugouCrypto.PlaylistAesDecrypt(
            registerDevVec.GetProperty("sampleEncryptedResponseBase64").GetString()!,
            registerDevVec.GetProperty("input").GetProperty("playlistAesKey").GetString()!);
        using (var expectedDoc = JsonDocument.Parse(expectedRegPlain))
        using (var actualDoc = JsonDocument.Parse(actualRegPlain))
        {
            Assert.Equal(
                expectedDoc.RootElement.GetProperty("data").GetProperty("dfid").GetString(),
                actualDoc.RootElement.GetProperty("data").GetProperty("dfid").GetString());
        }

        // 5. Auth merge stops cleanly and preserves upstream error details when song_auth fails
        var failAuthHandler = new RecordingHttpMessageHandler((_, _) =>
            RecordingHttpMessageHandler.JsonResponse("""{"data":"authorization expired","status":0,"error_code":35007}"""));
        using var failAuthHttp = new HttpClient(failAuthHandler);
        var failAuthClient = new NativeKugouApiClient(failAuthHttp, device);
        var failMergeRes = await failAuthClient.GetSongUrlAuthMergeAsync("AABBCC", "128", 0, 0, cookie);
        Assert.Single(failAuthHandler.Recorded);
        using (var failDoc = JsonDocument.Parse(failMergeRes.BodyJson))
        {
            Assert.Equal(0, failDoc.RootElement.GetProperty("status").GetInt32());
            Assert.Equal(35007, failDoc.RootElement.GetProperty("error_code").GetInt32());
            Assert.Equal("authorization expired", failDoc.RootElement.GetProperty("data").GetString());
        }

        // 6. register_dev falls back to raw text when upstream returns non-200 or unencrypted error
        var regErrHandler = new RecordingHttpMessageHandler((_, _) =>
            RecordingHttpMessageHandler.JsonResponse("""{"status":0,"error":"rate limited"}""", HttpStatusCode.BadGateway));
        using var regErrHttp = new HttpClient(regErrHandler);
        var regErrClient = new NativeKugouApiClient(regErrHttp, device);
        var regErrRes = await regErrClient.RegisterDeviceAsync(cookie);
        Assert.Equal(HttpStatusCode.BadGateway, regErrRes.StatusCode);
        Assert.Contains("rate limited", regErrRes.BodyJson);
    }

    private static HttpResponseMessage CreateEncryptedRegisterDevResponse(HttpRequestMessage req)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Array.Empty<byte>()),
        };
    }
}
