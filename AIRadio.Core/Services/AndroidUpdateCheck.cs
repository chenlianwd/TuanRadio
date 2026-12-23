using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 应用内检查更新的结果。没有比现在更新的版本时后两项为空；
/// 没查成（版本号读不出、断网、被限流）时 <see cref="Checked"/> 为 false。
/// </summary>
public sealed record AndroidUpdateInfo(string CurrentVersion, string? LatestVersion, string? ReleasePageUrl)
{
    /// <summary>这次是不是真的拿到了发布列表并比过了。</summary>
    public bool Checked { get; init; } = true;

    /// <summary>新版本的更新内容摘要（最多三条纯文本，取自发布正文）；发布没写正文或提炼不出时为空。</summary>
    public IReadOnlyList<string> ReleaseNotes { get; init; } = [];

    /// <summary>安装包的下载地址与字节数，取自发布里的 .apk 附件；附件没登记地址时为空，应用内下不了，退回到发布页。</summary>
    public string? ApkUrl { get; init; }
    public long? ApkSize { get; init; }
    public string? ApkName { get; init; }
    public string? ApkSha256 { get; init; }
    public string? ChecksumsUrl { get; init; }
    public bool CanInstallInApp => !string.IsNullOrWhiteSpace(ApkUrl) &&
        (ApkSha256 != null || !string.IsNullOrWhiteSpace(ChecksumsUrl));
}

/// <summary>
/// Android 侧载包的更新检查：安装包走 GitHub Release（标签 android-vX.Y.Z），应用内发现新版本后自己下载安装包、
/// 交给系统安装器，发布页是后备。检查失败一律当作没有新版本——它是锦上添花，不能因为网络不通打断使用。
/// </summary>
public static class AndroidUpdateCheck
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/chenlianwd/TuanRadio/releases?per_page=30";
    public const string ReleasesPageUrl = "https://github.com/chenlianwd/TuanRadio/releases";
    private const string TagPrefix = "android-v";

    /// <summary>向 GitHub 取发布列表，找出比当前版本新的 Android 版本。</summary>
    public static async Task<AndroidUpdateInfo> CheckAsync(
        HttpClient http, string currentVersion, CancellationToken cancellationToken)
    {
        var current = ParseVersion(currentVersion);
        if (current is null)
            return Unchecked(currentVersion);

        string json;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            // GitHub 的接口要求请求带 User-Agent，不带会被拒
            request.Headers.UserAgent.ParseAdd("TuanRadio-Android");
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Unchecked(currentVersion);
            json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Unchecked(currentVersion);
        }

        return FindLatest(json, currentVersion);
    }

    /// <summary>
    /// 从发布列表里找最新的 Android 正式版：标签形如 android-v0.3.0，不是草稿或预发布，并且带安装包。
    /// 桌面版的 v* 标签不参与。列表读不懂时算没查成。
    /// </summary>
    public static AndroidUpdateInfo FindLatest(string releasesJson, string currentVersion)
    {
        var current = ParseVersion(currentVersion);
        if (current is null)
            return Unchecked(currentVersion);

        var latest = new AndroidUpdateInfo(currentVersion, null, null);
        try
        {
            using var doc = JsonDocument.Parse(releasesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return Unchecked(currentVersion);

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object ||
                    IsTrue(release, "draft") || IsTrue(release, "prerelease"))
                    continue;

                var tag = GetString(release, "tag_name");
                if (tag is null || !tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var version = tag[TagPrefix.Length..];
                var parsed = ParseVersion(version);
                if (parsed is null || parsed <= current)
                    continue;

                // 没带安装包的发布不算（比如只发了说明）。侧载只发 arm64 一种，取第一个 .apk 附件
                if (FindApk(release) is not { } apk)
                    continue;

                if (latest.LatestVersion is null || parsed > ParseVersion(latest.LatestVersion))
                {
                    // 发布列表里就带着正文，更新内容顺手从这里提炼，不用再单独请求
                    var notes = ReleaseNotesExtractor.Extract(GetString(release, "body"))?.Items ?? [];
                    latest = new AndroidUpdateInfo(currentVersion, version, GetString(release, "html_url"))
                    {
                        ReleaseNotes = notes,
                        ApkUrl = GetString(apk, "browser_download_url"),
                        ApkSize = GetLong(apk, "size"),
                        ApkName = GetString(apk, "name"),
                        ApkSha256 = GetString(apk, "digest") is { } digest &&
                            digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                            ? ParseSha256(digest[7..]) : null,
                        ChecksumsUrl = FindChecksumsUrl(release)
                    };
                }
            }
        }
        catch (JsonException)
        {
            return Unchecked(currentVersion);
        }

        return latest;
    }

    private static AndroidUpdateInfo Unchecked(string currentVersion)
        => new(currentVersion, null, null) { Checked = false };

    // 版本号逐段按数值比：X.Y、X.Y.Z、X.Y.Z.W；只写一段的或带预发布后缀的不认
    internal static Version? ParseVersion(string? text)
        => Version.TryParse(text?.Trim(), out var version) ? version : null;

    internal static string? ParseSha256(string value)
    {
        if (value.Length != 64)
            return null;
        foreach (var c in value)
            if (!Uri.IsHexDigit(c))
                return null;
        return value;
    }

    private static string? FindChecksumsUrl(JsonElement release)
    {
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
            if (asset.ValueKind == JsonValueKind.Object && GetString(asset, "name") == "SHA256SUMS.txt")
                return GetString(asset, "browser_download_url");
        return null;
    }

    private static JsonElement? FindApk(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind == JsonValueKind.Object &&
                GetString(asset, "name") is { } name && name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                return asset;
        }
        return null;
    }

    private static bool IsTrue(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? GetLong(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt64(out var number)
            ? number
            : null;
}
