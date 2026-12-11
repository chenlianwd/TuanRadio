using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using AIRadio.NativeProviders.Common;

namespace AIRadio.NativeProviders.Kugou;

public sealed record KugouAesDerivedResult(string CipherHex, string TempKey);

public sealed record KugouPlaylistAesResult(string Key, string CipherBase64);

/// <summary>
/// Pure C# port of KuGouMusicApi 1.6.2 (bcf4b8a) <c>util/crypto.js</c>, <c>util/helper.js</c>,
/// and <c>calculateMid</c>. Uses only .NET BCL primitives (no third-party crypto packages).
/// </summary>
public static class KugouCrypto
{
    public const int StandardAppId = 1005;
    public const int StandardClientVer = 20489;
    public const int LiteAppId = 3116;
    public const int LiteClientVer = 11440;
    public const int SrcAppId = 2919;

    private const string AndroidSaltStandard = "OIlwieks28dk2k092lksi2UIkp";
    private const string AndroidSaltLite = "LnT6xpN3khm36zse0QzvmgTZ3waWdRSA";
    private const string WebSalt = "NVPh5oo715z5DIWAeQlhMDsWXXQV4hwt";
    private const string SignKeySaltStandard = "57ae12eb6890223e355ccfcb74edf70d";
    private const string SignKeySaltLite = "185672dd44712f60bb1736df5a377e82";
    private const string RandomStringAlphabet = "1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    private const string StandardRsaPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDIAG7QOELSYoIJvTFJhMpe1s/gbjDJX51HBNnEl5HXqTW6lQ7LC8jr9fWZTwusknp+sVGzwd40MwP6U5yDE27M/X1+UR4tvOGOqp94TJtQ1EPnWGWXngpeIW5GxoQGao1rmYWAu6oi1z9XkChrsUdC6DJE5E221wf/4WLFxwAtRQIDAQAB
        -----END PUBLIC KEY-----
        """;

    private const string LiteRsaPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDECi0Np2UR87scwrvTr72L6oO01rBbbBPriSDFPxr3Z5syug0O24QyQO8bg27+0+4kBzTBTBOZ/WWU0WryL1JSXRTXLgFVxtzIY41Pe7lPOgsfTCn5kZcvKhYKJesKnnJDNr5/abvTGf+rHG3YRwsCHcQ08/q6ifSioBszvb3QiwIDAQAB
        -----END PUBLIC KEY-----
        """;

    private static readonly RsaPublicKeyMaterial StandardRsa = RsaPublicKeyMaterial.FromPem(StandardRsaPublicKeyPem);
    private static readonly RsaPublicKeyMaterial LiteRsa = RsaPublicKeyMaterial.FromPem(LiteRsaPublicKeyPem);

    public static int GetDefaultAppId(KugouPlatformMode mode)
        => mode == KugouPlatformMode.Lite ? LiteAppId : StandardAppId;

    public static int GetDefaultClientVer(KugouPlatformMode mode)
        => mode == KugouPlatformMode.Lite ? LiteClientVer : StandardClientVer;

    public static string Md5Hex(string text)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static string Sha1Hex(string text)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// Computes KuGou MID: MD5(guid) interpreted as an unsigned big-endian integer in decimal.
    /// Matches <c>calculateMid</c> in <c>util/util.js</c>.
    /// </summary>
    public static string CalculateMid(string guid)
    {
        ArgumentNullException.ThrowIfNull(guid);
        var digest = MD5.HashData(Encoding.UTF8.GetBytes(guid));
        var value = new BigInteger(digest, isUnsigned: true, isBigEndian: true);
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Matches <c>signatureAndroidParams(params, data)</c>: sorts by key (Ordinal), concatenates
    /// <c>key=value</c>, wraps with platform salt and optional body text, and returns MD5 hex.
    /// </summary>
    public static string SignatureAndroidParams(
        IReadOnlyDictionary<string, string> parameters,
        string? bodyData = null,
        KugouPlatformMode mode = KugouPlatformMode.Standard)
    {
        var salt = mode == KugouPlatformMode.Lite ? AndroidSaltLite : AndroidSaltStandard;
        var sortedKeys = parameters.Keys.OrderBy(static k => k, StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.Append(salt);
        foreach (var key in sortedKeys)
        {
            sb.Append(key);
            sb.Append('=');
            sb.Append(parameters[key]);
        }
        if (!string.IsNullOrEmpty(bodyData))
            sb.Append(bodyData);
        sb.Append(salt);
        return Md5Hex(sb.ToString());
    }

    /// <summary>
    /// Matches <c>signatureWebParams(params)</c>: formats <c>key=value</c> first, then sorts the
    /// formatted pairs lexicographically (Ordinal), wraps with WebSalt, and returns MD5 hex.
    /// </summary>
    public static string SignatureWebParams(IReadOnlyDictionary<string, string> parameters)
    {
        var pairs = parameters
            .Select(static kvp => $"{kvp.Key}={kvp.Value}")
            .OrderBy(static pair => pair, StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.Append(WebSalt);
        foreach (var pair in pairs)
            sb.Append(pair);
        sb.Append(WebSalt);
        return Md5Hex(sb.ToString());
    }

    /// <summary>
    /// Matches <c>signatureRegisterParams(params)</c>: sorts values (Ordinal), wraps with "1014".
    /// </summary>
    public static string SignatureRegisterParams(IReadOnlyDictionary<string, string> parameters)
    {
        var values = parameters.Values.OrderBy(static v => v, StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.Append("1014");
        foreach (var value in values)
            sb.Append(value);
        sb.Append("1014");
        return Md5Hex(sb.ToString());
    }

    /// <summary>
    /// Matches <c>signKey(hash, mid, userid, appid)</c>.
    /// </summary>
    public static string SignKey(
        string hash,
        string mid,
        string? userId = null,
        int? appId = null,
        KugouPlatformMode mode = KugouPlatformMode.Standard)
    {
        var salt = mode == KugouPlatformMode.Lite ? SignKeySaltLite : SignKeySaltStandard;
        var effectiveAppId = appId ?? StandardAppId;
        var effectiveUserId = string.IsNullOrEmpty(userId) ? "0" : userId;
        return Md5Hex($"{hash}{salt}{effectiveAppId}{mid}{effectiveUserId}");
    }

    /// <summary>
    /// Matches <c>signParamsKey(data, appid, clientver)</c>.
    /// </summary>
    public static string SignParamsKey(
        string data,
        int? appId = null,
        int? clientVer = null,
        KugouPlatformMode mode = KugouPlatformMode.Standard)
    {
        var salt = mode == KugouPlatformMode.Lite ? AndroidSaltLite : AndroidSaltStandard;
        var effectiveAppId = appId ?? GetDefaultAppId(mode);
        var effectiveClientVer = clientVer ?? GetDefaultClientVer(mode);
        return Md5Hex($"{effectiveAppId}{salt}{effectiveClientVer}{data}");
    }

    public static string AesEncryptFixed(string plainText, string key, string iv)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key);
        aes.IV = Encoding.UTF8.GetBytes(iv);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        var cipher = aes.EncryptCbc(Encoding.UTF8.GetBytes(plainText), aes.IV, PaddingMode.PKCS7);
        return Convert.ToHexString(cipher).ToLowerInvariant();
    }

    public static string AesEncryptDerived(string plainText, string tempKey)
    {
        var derivedKey = Md5Hex(tempKey);
        var derivedIv = derivedKey[^16..];
        return AesEncryptFixed(plainText, derivedKey, derivedIv);
    }

    public static KugouAesDerivedResult AesEncryptWithRandomTempKey(string plainText, INativeRuntime? runtime = null)
    {
        var tempKey = GenerateRandomString(16, runtime).ToLowerInvariant();
        return new KugouAesDerivedResult(AesEncryptDerived(plainText, tempKey), tempKey);
    }

    public static string AesDecryptDerived(string cipherHex, string tempKey)
    {
        var derivedKey = Md5Hex(tempKey);
        var derivedIv = derivedKey[^16..];
        return AesDecryptFixed(cipherHex, derivedKey, derivedIv);
    }

    public static string AesDecryptFixed(string cipherHex, string key, string iv)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key);
        aes.IV = Encoding.UTF8.GetBytes(iv);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        var plain = aes.DecryptCbc(Convert.FromHexString(cipherHex), aes.IV, PaddingMode.PKCS7);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>
    /// Matches <c>cryptoRSAEncrypt</c> in <c>util/crypto.js</c>: right-zero-pads UTF-8 input to key size,
    /// then performs raw modular exponentiation <c>m^e mod n</c> returning lowercase hex.
    /// </summary>
    public static string RsaRawZeroRightPaddedEncrypt(
        string plainText,
        KugouPlatformMode mode = KugouPlatformMode.Standard)
    {
        var material = mode == KugouPlatformMode.Lite ? LiteRsa : StandardRsa;
        var input = Encoding.UTF8.GetBytes(plainText);
        if (input.Length > material.KeyByteLength)
            throw new ArgumentException("Data length exceeds RSA key size.", nameof(plainText));

        var padded = new byte[material.KeyByteLength];
        Buffer.BlockCopy(input, 0, padded, 0, input.Length);

        var m = new BigInteger(padded, isUnsigned: true, isBigEndian: true);
        var c = BigInteger.ModPow(m, material.Exponent, material.Modulus);
        var raw = c.ToByteArray(isUnsigned: true, isBigEndian: true);

        var result = new byte[material.KeyByteLength];
        Buffer.BlockCopy(raw, 0, result, material.KeyByteLength - raw.Length, raw.Length);
        return Convert.ToHexString(result).ToLowerInvariant();
    }

    /// <summary>
    /// Matches <c>rsaEncrypt2</c> in <c>util/crypto.js</c>: RSAES-PKCS1-v1_5 returning lowercase hex.
    /// </summary>
    public static string RsaPkcs1Encrypt(
        string plainText,
        KugouPlatformMode mode = KugouPlatformMode.Standard)
    {
        var pem = mode == KugouPlatformMode.Lite ? LiteRsaPublicKeyPem : StandardRsaPublicKeyPem;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        var encrypted = rsa.Encrypt(Encoding.UTF8.GetBytes(plainText), RSAEncryptionPadding.Pkcs1);
        return Convert.ToHexString(encrypted).ToLowerInvariant();
    }

    /// <summary>
    /// Matches <c>playlistAesEncrypt</c> in <c>util/crypto.js</c> with a caller-supplied 6-char key.
    /// </summary>
    public static KugouPlaylistAesResult PlaylistAesEncryptWithKey(string plainText, string key)
    {
        var md5 = Md5Hex(key);
        var aesKey = Encoding.UTF8.GetBytes(md5[..16]);
        var aesIv = Encoding.UTF8.GetBytes(md5[16..32]);

        using var aes = Aes.Create();
        aes.Key = aesKey;
        aes.IV = aesIv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        var cipher = aes.EncryptCbc(Encoding.UTF8.GetBytes(plainText), aesIv, PaddingMode.PKCS7);
        return new KugouPlaylistAesResult(key, Convert.ToBase64String(cipher));
    }

    public static KugouPlaylistAesResult PlaylistAesEncrypt(string plainText, INativeRuntime? runtime = null)
    {
        var key = GenerateRandomString(6, runtime).ToLowerInvariant();
        return PlaylistAesEncryptWithKey(plainText, key);
    }

    public static string PlaylistAesDecrypt(string cipherBase64, string key)
    {
        var md5 = Md5Hex(key);
        var aesKey = Encoding.UTF8.GetBytes(md5[..16]);
        var aesIv = Encoding.UTF8.GetBytes(md5[16..32]);

        using var aes = Aes.Create();
        aes.Key = aesKey;
        aes.IV = aesIv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        var plain = aes.DecryptCbc(Convert.FromBase64String(cipherBase64), aesIv, PaddingMode.PKCS7);
        return Encoding.UTF8.GetString(plain);
    }

    public static string GenerateRandomString(int length, INativeRuntime? runtime = null)
    {
        var effectiveRuntime = runtime ?? SystemNativeRuntime.Shared;
        var chars = new char[length];
        for (var i = 0; i < length; i++)
            chars[i] = RandomStringAlphabet[effectiveRuntime.NextInt(RandomStringAlphabet.Length)];
        return new string(chars);
    }

    private sealed class RsaPublicKeyMaterial
    {
        public BigInteger Modulus { get; }
        public BigInteger Exponent { get; }
        public int KeyByteLength { get; }

        private RsaPublicKeyMaterial(BigInteger modulus, BigInteger exponent, int keyByteLength)
        {
            Modulus = modulus;
            Exponent = exponent;
            KeyByteLength = keyByteLength;
        }

        public static RsaPublicKeyMaterial FromPem(string pem)
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            var p = rsa.ExportParameters(includePrivateParameters: false);
            return new RsaPublicKeyMaterial(
                new BigInteger(p.Modulus!, isUnsigned: true, isBigEndian: true),
                new BigInteger(p.Exponent!, isUnsigned: true, isBigEndian: true),
                p.Modulus!.Length);
        }
    }
}
