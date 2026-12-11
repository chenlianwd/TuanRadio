using AIRadio.NativeProviders.Netease;

namespace AIRadio.NativeProviders.Tests;

public sealed class NeteaseCryptoDifferentialTests
{
    [Fact]
    public void Weapi_MatchesNodeGoldenVector_ByteForByte()
    {
        using var fixture = FixtureLoader.Load("netease-golden.json");
        var weapi = fixture.RootElement.GetProperty("crypto").GetProperty("weapi");

        var secretKey = weapi.GetProperty("secretKey").GetString()!;
        var payloadJson = weapi.GetProperty("payloadJson").GetString()!;
        var expectedParams = weapi.GetProperty("params").GetString()!;
        var expectedEncSecKey = weapi.GetProperty("encSecKey").GetString()!;

        var actual = NeteaseCrypto.EncryptWeapiWithSecretKey(payloadJson, secretKey);

        Assert.Equal(expectedParams, actual.Params);
        Assert.Equal(expectedEncSecKey, actual.EncSecKey);
    }

    [Fact]
    public void Eapi_MatchesNodeGoldenVector_ByteForByte()
    {
        using var fixture = FixtureLoader.Load("netease-golden.json");
        var eapi = fixture.RootElement.GetProperty("crypto").GetProperty("eapi");

        var url = eapi.GetProperty("url").GetString()!;
        var payloadJson = eapi.GetProperty("payloadJson").GetString()!;
        var expectedParams = eapi.GetProperty("params").GetString()!;

        var actual = NeteaseCrypto.EncryptEapi(url, payloadJson);

        Assert.Equal(expectedParams, actual);

        var decrypted = NeteaseCrypto.DecryptEapiRequest(actual);
        Assert.NotNull(decrypted);
        Assert.Equal(url, decrypted.Uri);
        Assert.Equal(payloadJson, decrypted.PayloadJson);
    }

    [Fact]
    public void EapiResponseDecrypt_PlainAndGzip_MatchNodeGoldenVectors()
    {
        using var fixture = FixtureLoader.Load("netease-golden.json");
        var res = fixture.RootElement.GetProperty("crypto").GetProperty("eapiResponseDecrypt");

        var expectedJson = res.GetProperty("plainJson").GetString()!;
        var plainHex = res.GetProperty("plainHex").GetString()!;
        var gzipHex = res.GetProperty("gzipHex").GetString()!;

        Assert.Equal(expectedJson, NeteaseCrypto.DecryptEapiResponse(plainHex, isGzipped: false));
        Assert.Equal(expectedJson, NeteaseCrypto.DecryptEapiResponse(gzipHex, isGzipped: true));
    }

    [Fact]
    public void AnonymousIdEncoding_MatchesNodeGoldenVector()
    {
        using var fixture = FixtureLoader.Load("netease-golden.json");
        var anon = fixture.RootElement.GetProperty("crypto").GetProperty("anonymousId");

        var deviceId = anon.GetProperty("deviceId").GetString()!;
        var expectedHash = anon.GetProperty("encodedHash").GetString()!;
        var expectedUsername = anon.GetProperty("username").GetString()!;

        Assert.Equal(expectedHash, NeteaseCrypto.EncodeAnonymousIdHash(deviceId));
        Assert.Equal(expectedUsername, NeteaseCrypto.EncodeAnonymousUsername(deviceId));
    }
}
