using System;
using System.Globalization;
using System.Text.RegularExpressions;
using AIRadio.NativeProviders.Common;

namespace AIRadio.NativeProviders.Kugou;

public enum KugouPlatformMode
{
    Standard = 0,
    Lite = 1,
}

public sealed record KugouApiOptions(
    KugouPlatformMode PlatformMode = KugouPlatformMode.Standard,
    bool PreferHttpsForLegacyHttpEndpoints = false);

/// <summary>
/// Stable KuGou device identity matching server-kugou's KUGOU_API_* cookie injection
/// and desktop's <c>KugouDeviceIdentity</c>.
/// </summary>
public sealed partial record KugouDeviceProfile(
    string Guid,
    string Mid,
    string Dev,
    string Mac = "02:00:00:00:00:00",
    string WebGl = "0")
{
    public static KugouDeviceProfile FromRawGuid(
        string rawGuid,
        string dev,
        string? mac = null,
        string? webGl = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawGuid);
        ArgumentException.ThrowIfNullOrWhiteSpace(dev);

        var effectiveGuid = UuidV4Regex().IsMatch(rawGuid)
            ? KugouCrypto.Md5Hex(rawGuid)
            : rawGuid;
        var mid = KugouCrypto.CalculateMid(effectiveGuid);
        return new KugouDeviceProfile(
            effectiveGuid,
            mid,
            dev.ToUpperInvariant(),
            (mac ?? "02:00:00:00:00:00").ToUpperInvariant(),
            webGl ?? "0");
    }

    public static KugouDeviceProfile Create(INativeRuntime? runtime = null)
    {
        var effectiveRuntime = runtime ?? SystemNativeRuntime.Shared;
        Span<byte> guidBytes = stackalloc byte[16];
        effectiveRuntime.FillRandomBytes(guidBytes);
        var guidHex = Convert.ToHexString(guidBytes).ToLowerInvariant();

        Span<byte> webglBytes = stackalloc byte[8];
        effectiveRuntime.FillRandomBytes(webglBytes);
        var webgl = BitConverter.ToUInt64(webglBytes).ToString(CultureInfo.InvariantCulture);

        const string alphabet = "1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var devChars = new char[10];
        for (var i = 0; i < devChars.Length; i++)
            devChars[i] = alphabet[effectiveRuntime.NextInt(alphabet.Length)];

        return FromRawGuid(guidHex, new string(devChars), "02:00:00:00:00:00", webgl);
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)]
    private static partial Regex UuidV4Regex();
}
