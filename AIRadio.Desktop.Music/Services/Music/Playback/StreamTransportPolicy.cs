using System;
using System.Collections.Generic;
using System.Linq;

namespace AIRadio.NativeProviders.Common;

public enum StreamTransportDecisionKind
{
    AllowedHttps = 0,
    UpgradedToHttps = 1,
    AllowedWhitelistedCleartext = 2,
    RejectedCleartext = 3,
    RejectedInvalidUri = 4,
}

public sealed record StreamTransportDecision(
    StreamTransportDecisionKind Kind,
    Uri? EffectiveUri,
    IReadOnlyDictionary<string, string> EffectiveHeaders)
{
    public bool IsAllowed => Kind is StreamTransportDecisionKind.AllowedHttps
        or StreamTransportDecisionKind.UpgradedToHttps
        or StreamTransportDecisionKind.AllowedWhitelistedCleartext;
}

/// <summary>
/// Enforces Android v1 HTTPS-first audio stream transport policy (§5.3):
/// 1) Upgrade known HTTPS-capable CDN stream hosts from http:// to https://.
/// 2) Allow cleartext http:// only for explicitly whitelisted audio-stream CDN hosts
///    that were verified not to support HTTPS.
/// 3) Never send sensitive auth/anti-hotlink headers (Authorization, Cookie, Referer, User-Agent)
///    to cleartext http:// destinations.
/// </summary>
public sealed class StreamTransportPolicy
{
    private static readonly HashSet<string> SensitiveHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "Referer",
        "User-Agent",
        "X-Api-Key",
        "X-Auth-Token",
    };

    private static readonly string[] DefaultHttpsUpgradeSuffixes =
    [
#if !TUANRADIO_PUBLIC
        ".music.126.net",
        ".tx.kugou.com",
#endif
        ".srg-ssr.ch",
    ];

    private readonly string[] _upgradeHostSuffixes;
    private readonly HashSet<string> _cleartextStreamWhitelist;

    public StreamTransportPolicy(
        IEnumerable<string>? cleartextStreamWhitelist = null,
        IEnumerable<string>? httpsUpgradeHostSuffixes = null)
    {
        _upgradeHostSuffixes = (httpsUpgradeHostSuffixes ?? DefaultHttpsUpgradeSuffixes)
            .Select(static s => s.Trim().ToLowerInvariant())
            .Where(static s => s.Length > 0)
            .ToArray();
        _cleartextStreamWhitelist = new HashSet<string>(
            (cleartextStreamWhitelist ?? Array.Empty<string>())
                .Select(static h => h.Trim().ToLowerInvariant())
                .Where(static h => h.Length > 0),
            StringComparer.OrdinalIgnoreCase);
    }

    public StreamTransportDecision Evaluate(
        Uri? rawUri,
        IReadOnlyDictionary<string, string>? requestedHeaders = null)
    {
        if (rawUri is null || !rawUri.IsAbsoluteUri || !string.IsNullOrEmpty(rawUri.UserInfo))
            return new StreamTransportDecision(StreamTransportDecisionKind.RejectedInvalidUri, null, EmptyHeaders);

        var headers = CopyHeaders(requestedHeaders);

        if (string.Equals(rawUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new StreamTransportDecision(StreamTransportDecisionKind.AllowedHttps, rawUri, headers);
        }

        if (!string.Equals(rawUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return new StreamTransportDecision(StreamTransportDecisionKind.RejectedInvalidUri, null, EmptyHeaders);
        }

        var host = rawUri.Host.ToLowerInvariant();
        if (MatchesUpgradeSuffix(host) && rawUri.IsDefaultPort)
        {
            var builder = new UriBuilder(rawUri)
            {
                Scheme = Uri.UriSchemeHttps,
                Port = -1,
            };
            return new StreamTransportDecision(StreamTransportDecisionKind.UpgradedToHttps, builder.Uri, headers);
        }

        if (_cleartextStreamWhitelist.Contains(host))
        {
            // Hard invariant (§5.3): sensitive headers must never travel over cleartext HTTP.
            var sanitized = StripSensitiveHeaders(headers);
            return new StreamTransportDecision(StreamTransportDecisionKind.AllowedWhitelistedCleartext, rawUri, sanitized);
        }

        return new StreamTransportDecision(StreamTransportDecisionKind.RejectedCleartext, null, EmptyHeaders);
    }

    public static bool ContainsSensitiveHeaders(IReadOnlyDictionary<string, string> headers)
        => headers.Keys.Any(SensitiveHeaderNames.Contains);

    private bool MatchesUpgradeSuffix(string host)
    {
        foreach (var suffix in _upgradeHostSuffixes)
        {
            if (suffix.StartsWith('.'))
            {
                // RFC 6125 single-label wildcard semantics: *.music.126.net matches m701.music.126.net,
                // not nested multi-level subdomains that fail single-level wildcard TLS certificates.
                if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length)
                {
                    var label = host[..^suffix.Length];
                    if (!label.Contains('.'))
                        return true;
                }
            }
            else if (string.Equals(host, suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static Dictionary<string, string> CopyHeaders(IReadOnlyDictionary<string, string>? source)
    {
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (source is not null)
        {
            foreach (var (key, value) in source)
                copy[key] = value;
        }
        return copy;
    }

    private static Dictionary<string, string> StripSensitiveHeaders(Dictionary<string, string> source)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            if (!SensitiveHeaderNames.Contains(key))
                result[key] = value;
        }
        return result;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
