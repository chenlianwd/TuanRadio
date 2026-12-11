using System;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using AIRadio.NativeProviders.Common;

namespace AIRadio.NativeProviders.Netease;

public sealed record NeteaseWeapiPayload(string Params, string EncSecKey);

public sealed record NeteaseEapiDecryptedRequest(string Uri, string PayloadJson, string Md5Hex);

/// <summary>
/// Pure C# port of NeteaseCloudMusicApi 4.32.0 <c>util/crypto.js</c> and <c>register_anonimous.js</c>.
/// Uses only .NET BCL primitives (no third-party crypto packages).
/// </summary>
public static class NeteaseCrypto
{
    private const string Iv = "0102030405060708";
    private const string PresetKey = "0CoJUm6Qyw8W8jud";
    private const string EapiKey = "e82ckenh8dichen8";
    private const string Base62Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    private const string AnonymousXorKey = "3go8&$8*3*3h0k(2)2";
    private const string EapiDelimiter = "-36cd479b6b5-";

    private const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDgtQn2JZ34ZC28NWYpAUd98iZ37BUrX/aKzmFbt7clFSs6sXqHauqKWqdtLkF2KexO40H1YTX8z2lSgBBOAxLsvaklV8k4cBFK9snQXE9/DDaFt6Rr7iVZMldczhC0JNgTz+SHXT6CBHuX3e9SdB1Ua44oncaTWz7OBGLbCiK45wIDAQAB
        -----END PUBLIC KEY-----
        """;

    private static readonly RSAParameters RsaPublicParameters = LoadPublicKeyParameters(PublicKeyPem);
    private static readonly BigInteger RsaModulus = new(RsaPublicParameters.Modulus!, isUnsigned: true, isBigEndian: true);
    private static readonly BigInteger RsaExponent = new(RsaPublicParameters.Exponent!, isUnsigned: true, isBigEndian: true);
    private static readonly int RsaKeyByteLength = RsaPublicParameters.Modulus!.Length;

    public static NeteaseWeapiPayload EncryptWeapi(string payloadJson, INativeRuntime? runtime = null)
    {
        var effectiveRuntime = runtime ?? SystemNativeRuntime.Shared;
        var secretKey = GenerateBase62SecretKey(16, effectiveRuntime);
        return EncryptWeapiWithSecretKey(payloadJson, secretKey);
    }

    public static NeteaseWeapiPayload EncryptWeapiWithSecretKey(string payloadJson, string secretKey)
    {
        ArgumentNullException.ThrowIfNull(payloadJson);
        if (secretKey is null || secretKey.Length != 16)
            throw new ArgumentException("NetEase weapi secretKey must be 16 ASCII characters.", nameof(secretKey));

        var firstPass = AesCbcEncryptToBase64(payloadJson, PresetKey, Iv);
        var secondPass = AesCbcEncryptToBase64(firstPass, secretKey, Iv);

        var reversed = secretKey.ToCharArray();
        Array.Reverse(reversed);
        var encSecKey = RsaRawNoPaddingEncrypt(Encoding.ASCII.GetBytes(reversed));

        return new NeteaseWeapiPayload(secondPass, encSecKey);
    }

    public static string EncryptEapi(string uri, string payloadJson)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(payloadJson);

        var message = $"nobody{uri}use{payloadJson}md5forencrypt";
        var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(message))).ToLowerInvariant();
        var plain = $"{uri}{EapiDelimiter}{payloadJson}{EapiDelimiter}{digest}";
        return AesEcbEncryptToHexUpper(plain, EapiKey);
    }

    public static NeteaseEapiDecryptedRequest? DecryptEapiRequest(string encryptedHex)
    {
        if (string.IsNullOrWhiteSpace(encryptedHex))
            return null;

        var plainBytes = AesEcbDecrypt(Convert.FromHexString(encryptedHex), EapiKey);
        var plainText = Encoding.UTF8.GetString(plainBytes);

        var first = plainText.IndexOf(EapiDelimiter, StringComparison.Ordinal);
        if (first < 0)
            return null;
        var second = plainText.IndexOf(EapiDelimiter, first + EapiDelimiter.Length, StringComparison.Ordinal);
        if (second < 0)
            return null;

        var uri = plainText[..first];
        var payload = plainText[(first + EapiDelimiter.Length)..second];
        var md5 = plainText[(second + EapiDelimiter.Length)..];
        return new NeteaseEapiDecryptedRequest(uri, payload, md5);
    }

    public static string DecryptEapiResponse(string encryptedHex, bool isGzipped = false)
        => DecryptEapiResponse(Convert.FromHexString(encryptedHex), isGzipped);

    public static string DecryptEapiResponse(byte[] encryptedBytes, bool isGzipped = false)
    {
        var decrypted = AesEcbDecrypt(encryptedBytes, EapiKey);
        if (!isGzipped)
            return Encoding.UTF8.GetString(decrypted);

        using var input = new MemoryStream(decrypted);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    public static string EncodeAnonymousIdHash(string deviceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);

        var chars = new char[deviceId.Length];
        for (var i = 0; i < deviceId.Length; i++)
        {
            chars[i] = (char)(deviceId[i] ^ AnonymousXorKey[i % AnonymousXorKey.Length]);
        }

        var xoredUtf8 = Encoding.UTF8.GetBytes(chars);
        var digest = MD5.HashData(xoredUtf8);
        return Convert.ToBase64String(digest);
    }

    public static string EncodeAnonymousUsername(string deviceId)
    {
        var hash = EncodeAnonymousIdHash(deviceId);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($"{deviceId} {hash}"));
    }

    public static string GenerateDeviceId(INativeRuntime? runtime = null)
    {
        const string hex = "0123456789ABCDEF";
        var effectiveRuntime = runtime ?? SystemNativeRuntime.Shared;
        var chars = new char[52];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = hex[effectiveRuntime.NextInt(hex.Length)];
        return new string(chars);
    }

    private static string GenerateBase62SecretKey(int length, INativeRuntime runtime)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = Base62Alphabet[runtime.NextInt(Base62Alphabet.Length)];
        return new string(chars);
    }

    private static string AesCbcEncryptToBase64(string plainText, string key, string iv)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key);
        aes.IV = Encoding.UTF8.GetBytes(iv);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var cipherBytes = aes.EncryptCbc(plainBytes, aes.IV, PaddingMode.PKCS7);
        return Convert.ToBase64String(cipherBytes);
    }

    private static string AesEcbEncryptToHexUpper(string plainText, string key)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key);
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var cipherBytes = aes.EncryptEcb(plainBytes, PaddingMode.PKCS7);
        return Convert.ToHexString(cipherBytes);
    }

    private static byte[] AesEcbDecrypt(byte[] cipherBytes, string key)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key);
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        return aes.DecryptEcb(cipherBytes, PaddingMode.PKCS7);
    }

    private static string RsaRawNoPaddingEncrypt(byte[] inputBytes)
    {
        if (inputBytes.Length > RsaKeyByteLength)
            throw new ArgumentException("Input exceeds RSA modulus size.", nameof(inputBytes));

        // Matches node-forge `encrypt(str, 'NONE')`: left-zero-padded big-endian modular exponentiation.
        var m = new BigInteger(inputBytes, isUnsigned: true, isBigEndian: true);
        var c = BigInteger.ModPow(m, RsaExponent, RsaModulus);
        var raw = c.ToByteArray(isUnsigned: true, isBigEndian: true);

        var padded = new byte[RsaKeyByteLength];
        Buffer.BlockCopy(raw, 0, padded, RsaKeyByteLength - raw.Length, raw.Length);
        return Convert.ToHexString(padded).ToLowerInvariant();
    }

    private static RSAParameters LoadPublicKeyParameters(string pem)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        return rsa.ExportParameters(includePrivateParameters: false);
    }
}
