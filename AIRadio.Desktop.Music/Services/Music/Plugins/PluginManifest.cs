using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services.Music;

// No executable paths, trust decisions or publisher identity in the plugin's declaration.
internal sealed record PluginManifest(int Protocol, string ProviderId, string DisplayName,
    string Package, long Version, Capability Requested, string MediaHost, string? LoginHost = null)
{
    internal const Capability Supported = Capability.Search | Capability.Resolve |
        Capability.Account | Capability.Playlists | Capability.Lyrics | Capability.Artwork;

    internal static PluginManifest Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > 8192) throw new InvalidDataException("Invalid manifest size");
        var manifest = JsonSerializer.Deserialize(data, PluginJson.Strict.PluginManifest);
        if (manifest?.IsValid() != true) throw new InvalidDataException("Invalid plugin manifest");
        return manifest;
    }

    private static bool Identifier(string? value) => value is { Length: > 0 and <= 128 } &&
        value.Split('.').All(part => part.Length > 0 && char.IsAsciiLetterOrDigit(part[0]) &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    private static bool Host(string? value) => value is { Length: > 0 and <= 253 } &&
        value.Contains('.') && !value.EndsWith('.') && value.All(char.IsAscii) &&
        Uri.CheckHostName(value) == UriHostNameType.Dns;

    internal bool IsValid() => Protocol == MusicProtocol.Version && Version > 0 &&
        Identifier(ProviderId) && ProviderId.StartsWith("plugin.", StringComparison.Ordinal) &&
        ProviderId == ProviderId.ToLowerInvariant() && Identifier(Package) &&
        DisplayName is { Length: > 0 and <= 80 } && DisplayName == DisplayName.Trim() &&
        !DisplayName.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) &&
        Requested != Capability.None && (Requested & ~Supported) == 0 && Host(MediaHost) &&
        (LoginHost == null ? !Requested.HasFlag(Capability.Account) : Host(LoginHost));
}

// Only platform code may supply the verified package, signer fingerprint and installed version.
// Platform adapters must repeat verification when opening a channel to this exact installation.
internal sealed record VerifiedPlugin(PluginManifest Manifest, string Package, string SignerSha256,
    long Version, Capability PlatformAllowed, string Revision = "")
{
    internal bool Matches(PluginBinding policy) => Manifest is not null && Manifest.IsValid() &&
        SignerSha256 is { Length: 64 } && SignerSha256.All(char.IsAsciiHexDigitUpper) &&
        SignerSha256 == policy.Publisher && Package == policy.Package && Package == Manifest.Package &&
        Version == Manifest.Version && Manifest.ProviderId == policy.ProviderId &&
        Manifest.MediaHost == policy.MediaHost && Manifest.LoginHost == policy.LoginHost &&
        Manifest.DisplayName == policy.DisplayName;

    internal Capability Available(PluginBinding policy) =>
        policy.Allowed & PlatformAllowed & Manifest.Requested & PluginManifest.Supported;
}

internal sealed record PluginApproval(PluginManifest Manifest, string SignerSha256, Capability Selected, bool Enabled,
    string Revision = "", [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowDj = false);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(PluginApproval[]))]
internal sealed partial class PluginJson : JsonSerializerContext
{
    internal static PluginJson Strict { get; } = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        MaxDepth = 8
    });
}
