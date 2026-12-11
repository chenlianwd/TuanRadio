using System.Text.Json;
using AIRadio.NativeProviders.Kugou;

namespace AIRadio.NativeProviders.Tests;

public sealed class KugouCryptoDifferentialTests
{
    [Theory]
    [InlineData("standard", KugouPlatformMode.Standard)]
    [InlineData("lite", KugouPlatformMode.Lite)]
    public void CryptoAndSignatures_MatchNodeGoldenVectors_ByteForByte(
        string modeKey,
        KugouPlatformMode mode)
    {
        using var fixture = FixtureLoader.Load("kugou-golden.json");
        var ctx = fixture.RootElement.GetProperty("deterministicContext");
        var vec = fixture.RootElement.GetProperty("cryptoByMode").GetProperty(modeKey);

        var guid = ctx.GetProperty("guid").GetString()!;
        var mid = vec.GetProperty("mid").GetString()!;
        Assert.Equal(mid, KugouCrypto.CalculateMid(guid));

        var sigParams = ToStringDictionary(vec.GetProperty("sigParams"));
        var sigBody = vec.GetProperty("sigBody").GetString()!;
        Assert.Equal(
            vec.GetProperty("signatureAndroidNoBody").GetString(),
            KugouCrypto.SignatureAndroidParams(sigParams, bodyData: null, mode));
        Assert.Equal(
            vec.GetProperty("signatureAndroidWithBody").GetString(),
            KugouCrypto.SignatureAndroidParams(sigParams, bodyData: sigBody, mode));

        var webParams = ToStringDictionary(vec.GetProperty("webParams"));
        Assert.Equal(
            vec.GetProperty("signatureWeb").GetString(),
            KugouCrypto.SignatureWebParams(webParams));

        var registerParams = ToStringDictionary(vec.GetProperty("registerSigParams"));
        Assert.Equal(
            vec.GetProperty("signatureRegister").GetString(),
            KugouCrypto.SignatureRegisterParams(registerParams));

        var hash = ctx.GetProperty("hash").GetString()!.ToLowerInvariant();
        var userId = ctx.GetProperty("userid").GetString()!;
        var appId = vec.GetProperty("appid").GetInt32();
        Assert.Equal(
            vec.GetProperty("signKey").GetString(),
            KugouCrypto.SignKey(hash, mid, userId, appId, mode));

        var fixedSec = ctx.GetProperty("fixedNowSec").GetInt64().ToString();
        Assert.Equal(
            vec.GetProperty("signParamsKey").GetString(),
            KugouCrypto.SignParamsKey(fixedSec, mode: mode));

        var aesFixed = vec.GetProperty("aesFixed");
        var actualAesFixed = KugouCrypto.AesEncryptFixed(
            aesFixed.GetProperty("plainJson").GetString()!,
            aesFixed.GetProperty("key").GetString()!,
            aesFixed.GetProperty("iv").GetString()!);
        Assert.Equal(aesFixed.GetProperty("cipherHex").GetString(), actualAesFixed);
        Assert.Equal(
            aesFixed.GetProperty("plainJson").GetString(),
            KugouCrypto.AesDecryptFixed(
                actualAesFixed,
                aesFixed.GetProperty("key").GetString()!,
                aesFixed.GetProperty("iv").GetString()!));

        var aesDerived = vec.GetProperty("aesDerived");
        var actualAesDerived = KugouCrypto.AesEncryptDerived(
            aesDerived.GetProperty("plainJson").GetString()!,
            aesDerived.GetProperty("tempKey").GetString()!);
        Assert.Equal(aesDerived.GetProperty("cipherHex").GetString(), actualAesDerived);
        Assert.Equal(
            aesDerived.GetProperty("plainJson").GetString(),
            KugouCrypto.AesDecryptDerived(actualAesDerived, aesDerived.GetProperty("tempKey").GetString()!));

        var rsaRaw = vec.GetProperty("rsaRaw");
        Assert.Equal(
            rsaRaw.GetProperty("cipherHex").GetString(),
            KugouCrypto.RsaRawZeroRightPaddedEncrypt(rsaRaw.GetProperty("plainJson").GetString()!, mode));

        var playlistAes = vec.GetProperty("playlistAes");
        var actualPlaylistEnc = KugouCrypto.PlaylistAesEncryptWithKey(
            playlistAes.GetProperty("plainJson").GetString()!,
            playlistAes.GetProperty("key").GetString()!);
        Assert.Equal(playlistAes.GetProperty("cipherBase64").GetString(), actualPlaylistEnc.CipherBase64);
        Assert.Equal(
            playlistAes.GetProperty("plainJson").GetString(),
            KugouCrypto.PlaylistAesDecrypt(actualPlaylistEnc.CipherBase64, actualPlaylistEnc.Key));
    }

    [Theory]
    [InlineData(KugouPlatformMode.Standard)]
    [InlineData(KugouPlatformMode.Lite)]
    public void RsaPkcs1Encrypt_ProducesValid1024BitHexCiphertext(KugouPlatformMode mode)
    {
        var first = KugouCrypto.RsaPkcs1Encrypt("""{"aes":"abc123","uid":"1000001","token":"t"}""", mode);
        var second = KugouCrypto.RsaPkcs1Encrypt("""{"aes":"abc123","uid":"1000001","token":"t"}""", mode);

        Assert.Equal(256, first.Length);
        Assert.Equal(256, second.Length);
        Assert.All(first, c => Assert.True(c is (>= '0' and <= '9') or (>= 'a' and <= 'f')));
        // PKCS#1 v1.5 uses random padding, so two encryptions of the same plaintext must differ.
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void KugouDeviceProfile_UuidV4IsHashedToMd5BeforeMidDerivation()
    {
        var uuidV4 = "550e8400-e29b-41d4-a716-446655440000";
        var profile = KugouDeviceProfile.FromRawGuid(uuidV4, "abcdef1234");
        var expectedGuid = KugouCrypto.Md5Hex(uuidV4);

        Assert.Equal(expectedGuid, profile.Guid);
        Assert.Equal(KugouCrypto.CalculateMid(expectedGuid), profile.Mid);
        Assert.Equal("ABCDEF1234", profile.Dev);
    }

    private static Dictionary<string, string> ToStringDictionary(JsonElement obj)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            map[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                ? prop.Value.GetString()!
                : prop.Value.GetRawText();
        }
        return map;
    }
}
