using System;
using System.Collections.Generic;
using System.Linq;

namespace AIRadio.Desktop.Services.Music;

/// <summary>
/// 开放曲库（如 Jamendo CC 许可曲目）的署名、原页回链与许可元数据规范化读写。
/// 仅接受安全 HTTP/HTTPS 链接，供桌面与 Android 端统一展示与点击跳转。
/// </summary>
public static class TrackAttribution
{
    public const string SourceKey = "attribution_source";
    public const string UrlKey = "attribution_url";
    public const string LicenseUrlKey = "license_url";
    public const string LicenseLabelKey = "license_label";

    public static bool TryNormalizeHttpUrl(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.Length > 2048 || trimmed.IndexOf('\\') >= 0)
            return false;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            uri.UserInfo.Length != 0)
        {
            return false;
        }

        normalized = uri.AbsoluteUri;
        return true;
    }

    public static bool TryFormatLicenseLabel(string? licenseUrl, out string label)
    {
        label = string.Empty;
        if (!TryNormalizeHttpUrl(licenseUrl, out var normalized) ||
            !Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.');
        if (host.Equals("creativecommons.org", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".creativecommons.org", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length >= 3 && segments[0].Equals("licenses", StringComparison.OrdinalIgnoreCase))
            {
                var code = segments[1].ToUpperInvariant();
                var version = segments[2];
                label = $"CC {code} {version}";
                return true;
            }

            if (segments.Length >= 3 &&
                segments[0].Equals("publicdomain", StringComparison.OrdinalIgnoreCase) &&
                segments[1].Equals("zero", StringComparison.OrdinalIgnoreCase))
            {
                label = $"CC0 {segments[2]}";
                return true;
            }
        }

        label = "CC";
        return true;
    }

    public static string? GetAttributionUrl(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
            return null;
        if (metadata.TryGetValue(UrlKey, out var url) && TryNormalizeHttpUrl(url, out var normalized))
            return normalized;
        if (metadata.TryGetValue("permalink_url", out var legacy) && TryNormalizeHttpUrl(legacy, out normalized))
            return normalized;
        return null;
    }

    public static string? GetLicenseUrl(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
            return null;
        return metadata.TryGetValue(LicenseUrlKey, out var url) && TryNormalizeHttpUrl(url, out var normalized)
            ? normalized
            : null;
    }

    public static string GetLicenseLabel(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
            return string.Empty;
        if (metadata.TryGetValue(LicenseLabelKey, out var existing) && !string.IsNullOrWhiteSpace(existing))
            return existing.Trim();
        var licenseUrl = GetLicenseUrl(metadata);
        return TryFormatLicenseLabel(licenseUrl, out var label) ? label : string.Empty;
    }

    public static string GetAttributionSource(IReadOnlyDictionary<string, string>? metadata, string? fallbackSource = null)
    {
        if (metadata is not null &&
            metadata.TryGetValue(SourceKey, out var source) &&
            !string.IsNullOrWhiteSpace(source))
        {
            return source.Trim();
        }
        return string.IsNullOrWhiteSpace(fallbackSource) ? string.Empty : fallbackSource.Trim();
    }

    public static string BuildSummary(IReadOnlyDictionary<string, string>? metadata, string? fallbackSource = null)
    {
        var licenseLabel = GetLicenseLabel(metadata);
        var url = GetAttributionUrl(metadata);
        var licenseUrl = GetLicenseUrl(metadata);
        if (string.IsNullOrEmpty(licenseLabel) && url is null && licenseUrl is null)
            return string.Empty;

        var parts = new List<string>(2);
        var source = GetAttributionSource(metadata, fallbackSource);
        if (!string.IsNullOrEmpty(source))
            parts.Add(source);
        if (!string.IsNullOrEmpty(licenseLabel))
            parts.Add(licenseLabel);
        return string.Join(" · ", parts);
    }

    public static void ApplyTo(
        IDictionary<string, string> target,
        string source,
        string attributionUrl,
        string licenseUrl,
        string? licenseLabel = null)
    {
        if (!string.IsNullOrWhiteSpace(source))
            target[SourceKey] = source.Trim();
        if (TryNormalizeHttpUrl(attributionUrl, out var normalizedUrl))
            target[UrlKey] = normalizedUrl;
        if (TryNormalizeHttpUrl(licenseUrl, out var normalizedLicense))
        {
            target[LicenseUrlKey] = normalizedLicense;
            var label = !string.IsNullOrWhiteSpace(licenseLabel)
                ? licenseLabel.Trim()
                : TryFormatLicenseLabel(normalizedLicense, out var parsed) ? parsed : "CC";
            target[LicenseLabelKey] = label;
        }
    }
}
