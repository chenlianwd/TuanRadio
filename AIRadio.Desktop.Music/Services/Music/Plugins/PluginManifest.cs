using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services.Music;

internal sealed class PluginCompatibilityException : IOException;

internal static class PluginCompatibility
{
    // Older APKs have neither key. The service still authenticates every caller independently.
    internal static bool MatchesHost(string? package, string? signer, string host, string hostSigner, string pluginSigner)
    {
        if (package == null && signer == null) return true;
        if (package != host || string.IsNullOrWhiteSpace(signer)) return false;
        var expected = signer == "same" ? pluginSigner : signer.Replace(":", "").Replace(" ", "");
        return expected.Length == 64 && expected.All(char.IsAsciiHexDigit) &&
            expected.Equals(hostSigner, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class PluginMediaHostPolicy
{
    internal const int MaxEntries = 8;
    internal const int MaxLength = 512;
    internal const string OfflineHost = "offline.invalid";

    private static readonly string[] BlockedLocalSuffixes =
    [
        ".localhost", ".local", ".internal", ".lan", ".home.arpa", ".localdomain"
    ];

    private static readonly HashSet<string> SecondLevelPublicPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "net", "org", "gov", "edu", "ac", "co", "mil", "int", "ne", "or", "go", "gr", "lg"
    };

    internal static bool IsOffline(string? value) =>
        string.Equals(value, OfflineHost, StringComparison.OrdinalIgnoreCase);

    internal static bool IsExactHost(string? value)
    {
        if (value is not { Length: > 0 and <= 253 } || !value.Contains('.') ||
            value.StartsWith('.') || value.EndsWith('.') ||
            !value.All(char.IsAscii) || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            Uri.CheckHostName(value) != UriHostNameType.Dns)
            return false;
        foreach (var blocked in BlockedLocalSuffixes)
            if (value.EndsWith(blocked, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    internal static bool IsValidMediaHostSpec(string? value)
    {
        if (value is not { Length: > 0 and <= MaxLength } ||
            !value.All(char.IsAscii) || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return false;
        var entries = value.Split(',');
        if (entries.Length is < 1 or > MaxEntries)
            return false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry.Length == 0 || !seen.Add(entry))
                return false;
            if (entry.Equals(OfflineHost, StringComparison.OrdinalIgnoreCase))
            {
                if (entries.Length != 1)
                    return false;
                continue;
            }
            if (entry.EndsWith("." + OfflineHost, StringComparison.OrdinalIgnoreCase))
                return false;
            if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                var baseHost = entry[2..];
                if (baseHost.Contains('*') || !IsExactHost(baseHost) || IsBroadPublicSuffix(baseHost))
                    return false;
            }
            else if (entry.Contains('*') || !IsExactHost(entry))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool Matches(string? host, string? mediaHostSpec)
    {
        if (!IsExactHost(host) || !IsValidMediaHostSpec(mediaHostSpec))
            return false;
        foreach (var entry in mediaHostSpec!.Split(','))
        {
            if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = entry[1..]; // includes leading '.'
                if (host!.Length > suffix.Length && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (string.Equals(host, entry, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static string FormatForDisplay(string? mediaHostSpec) =>
        string.IsNullOrEmpty(mediaHostSpec) ? "" : string.Join(", ", mediaHostSpec.Split(','));

    private static bool IsBroadPublicSuffix(string baseHost)
    {
        var parts = baseHost.Split('.');
        // Reject two-label public suffixes such as *.com.cn or *.co.uk while allowing *.example.com or *.cdn.example.cn.
        return parts.Length == 2 && parts[1].Length == 2 && SecondLevelPublicPrefixes.Contains(parts[0]);
    }
}

// No executable paths, trust decisions or publisher identity in the plugin's declaration.
internal sealed record PluginManifest(int Protocol, string ProviderId, string DisplayName,
    string Package, long Version, Capability Requested, string MediaHost, string? LoginHost = null)
{
    internal const Capability Supported = Capability.Search | Capability.Resolve |
        Capability.Account | Capability.Playlists | Capability.Lyrics | Capability.Artwork;

    internal static PluginManifest Parse(ReadOnlySpan<byte> data, bool preflight = false)
    {
        if (data.Length is 0 or > 8192) throw new InvalidDataException("Invalid manifest size");
        var manifest = JsonSerializer.Deserialize(data, PluginJson.Strict.PluginManifest);
        if (preflight && manifest != null && (manifest.Protocol != MusicProtocol.Version ||
            (manifest.Requested & ~Supported) != 0)) throw new PluginCompatibilityException();
        if (manifest?.IsValid() != true) throw new InvalidDataException("Invalid plugin manifest");
        return manifest;
    }

    private static bool Identifier(string? value) => value is { Length: > 0 and <= 128 } &&
        value.Split('.').All(part => part.Length > 0 && char.IsAsciiLetterOrDigit(part[0]) &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    internal bool IsValid() => Protocol == MusicProtocol.Version && Version > 0 &&
        Identifier(ProviderId) && ProviderId.StartsWith("plugin.", StringComparison.Ordinal) &&
        ProviderId == ProviderId.ToLowerInvariant() && Identifier(Package) &&
        DisplayName is { Length: > 0 and <= 80 } && DisplayName == DisplayName.Trim() &&
        !DisplayName.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) &&
        Requested != Capability.None && (Requested & ~Supported) == 0 &&
        PluginMediaHostPolicy.IsValidMediaHostSpec(MediaHost) &&
        (LoginHost == null ? !Requested.HasFlag(Capability.Account) : PluginMediaHostPolicy.IsExactHost(LoginHost));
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
    string Revision = "", [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowDj = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreferredQuality = null);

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
