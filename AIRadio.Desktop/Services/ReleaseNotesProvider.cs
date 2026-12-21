using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace AIRadio.Desktop.Services;

/// <summary>某个版本的发布说明摘要：从 Release 正文提炼出的纯文本条目（最多三条）。</summary>
public sealed record ReleaseNotes(IReadOnlyList<string> Items);

public interface IReleaseNotesProvider
{
    /// <summary>按确切的桌面版本标签读取 Release 正文并提炼摘要；超时、限流、没有正文时返回 null。</summary>
    Task<ReleaseNotes?> GetAsync(string version, CancellationToken cancellationToken = default);
}

/// <summary>
/// 从本仓库对应版本的 GitHub Release 读取正文（按确切标签查询，不取 latest——安卓草稿与桌面标签共用一个仓库）。
/// 只在用户展开已确认的新版详情时才请求，同一个目标版本在一次运行里只问一次。
/// </summary>
internal sealed class GitHubReleaseNotesProvider : IReleaseNotesProvider
{
    private readonly TimeSpan _fetchTimeout;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Task<ReleaseNotes?>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public GitHubReleaseNotesProvider(HttpClient http) : this(http, TimeSpan.FromSeconds(8))
    {
    }

    internal GitHubReleaseNotesProvider(HttpClient http, TimeSpan fetchTimeout)
    {
        _http = http;
        _fetchTimeout = fetchTimeout;
    }

    public async Task<ReleaseNotes?> GetAsync(string version, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        var key = version.Trim();
        while (true)
        {
            var fetch = _cache.GetOrAdd(key, FetchAsync);
            var notes = await fetch.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (notes != null)
                return notes;

            // 没取到就不留着，下次展开详情会再试。只移除自己等过的那一次：
            // 它可能在还没进表时就同步跑完了，也可能已被别人换成新的一次请求
            if (_cache.TryRemove(KeyValuePair.Create(key, fetch)))
                return null;
        }
    }

    private async Task<ReleaseNotes?> FetchAsync(string version)
    {
        try
        {
            return await FetchCoreAsync(version).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 取不到摘要不影响更新本身：卡片只显示版本与「查看完整更新日志」
            Log.Debug(ex, "Release notes request for v{Version} failed", version);
            return null;
        }
    }

    private async Task<ReleaseNotes?> FetchCoreAsync(string version)
    {
        using var timeout = new CancellationTokenSource(_fetchTimeout);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{AppUpdateService.ReleasesApiBaseUrl}/tags/v{Uri.EscapeDataString(version)}");
        // 单参的构造函数是「注释」而不是产品名，字符串不合法会直接抛异常；这里与检查更新用同一种写法
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TuanRadio", AppUpdateService.ResolveAssemblyVersion()));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            Log.Debug("Release notes request for v{Version} returned {Status}", version, (int)response.StatusCode);
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var body = doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("body", out var bodyElement)
                   && bodyElement.ValueKind == JsonValueKind.String
            ? bodyElement.GetString()
            : null;
        return ReleaseNotesExtractor.Extract(body);
    }
}

/// <summary>
/// 把 Release 的 Markdown 正文提炼成几句纯文本：优先取「本版更新」小节下的列表项，
/// 没有这个小节时取正文开头的说明。图片与 HTML 一律去掉，卡片里不加载任何远程资源。
/// </summary>
internal static class ReleaseNotesExtractor
{
    public const int MaxItems = 3;
    public const int MaxItemLength = 64;

    private const RegexOptions RemoteText = RegexOptions.Compiled | RegexOptions.NonBacktracking;

    private static readonly Regex HeadingLine = new(@"^\s{0,3}#{1,6}(\s|$)", RemoteText);
    private static readonly Regex ChangelogHeading = new(@"^\s{0,3}#{1,6}\s*本版更新", RemoteText);
    private static readonly Regex ListItem = new(@"^\s*(?:[-*+]|\d+[.)])\s+(.*)$", RemoteText);
    private static readonly Regex CodeFence = new(@"^\s*(?:```|~~~)", RemoteText);
    private static readonly Regex ImageMarkdown = new(@"!\[[^\]]*\]\([^)]*\)", RemoteText);
    private static readonly Regex LinkMarkdown = new(@"\[([^\]]*)\]\([^)]*\)", RemoteText);
    // 换行类标签先变成空格，免得两边的词粘在一起
    private static readonly Regex BreakTag = new(@"<\s*(?:br|/p|/li|/h\d)\s*/?\s*>", RemoteText | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTag = new(@"<[^>]*>", RemoteText);
    private static readonly Regex WhitespaceRun = new(@"\s+", RemoteText);

    public static ReleaseNotes? Extract(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return null;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var items = TakeChangelogItems(lines);
        if (items.Count == 0)
            items = TakeLeadItems(lines);

        var cleaned = items.Select(ToPlainText)
            .Where(text => text.Length > 0)
            .Take(MaxItems)
            .ToList();
        return cleaned.Count == 0 ? null : new ReleaseNotes(cleaned);
    }

    private static List<string> TakeChangelogItems(string[] lines)
    {
        var start = Array.FindIndex(lines, line => ChangelogHeading.IsMatch(line));
        if (start < 0)
            return new List<string>();

        var items = new List<string>();
        var sawItem = false;
        var inFence = false;
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (CodeFence.IsMatch(line))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence)
                continue;
            // 到下一个标题为止
            if (HeadingLine.IsMatch(line))
                break;

            var match = ListItem.Match(line);
            if (match.Success)
            {
                items.Add(match.Groups[1].Value);
                sawItem = true;
            }
            else if (!sawItem && !string.IsNullOrWhiteSpace(line))
            {
                // 小节开头先是一段说明文字：当作第一条
                items.Add(line);
            }

            if (items.Count >= MaxItems)
                break;
        }

        return items;
    }

    private static List<string> TakeLeadItems(string[] lines)
    {
        var items = new List<string>();
        var inFence = false;
        foreach (var line in lines)
        {
            if (CodeFence.IsMatch(line))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence)
                continue;
            // 只看第一个标题之前的说明
            if (HeadingLine.IsMatch(line))
                break;

            var match = ListItem.Match(line);
            var text = match.Success ? match.Groups[1].Value : line;
            if (!string.IsNullOrWhiteSpace(text))
                items.Add(text);
            if (items.Count >= MaxItems)
                break;
        }

        return items;
    }

    private static string ToPlainText(string markdown)
    {
        // 图片整段去掉（不加载远程资源），链接只留文字，HTML 标签与 Markdown 强调记号一并去掉
        var text = ImageMarkdown.Replace(markdown, string.Empty);
        text = LinkMarkdown.Replace(text, "$1");
        text = BreakTag.Replace(text, " ");
        text = HtmlTag.Replace(text, string.Empty);
        text = text.Replace("**", string.Empty)
            .Replace("__", string.Empty)
            .Replace("~~", string.Empty)
            .Replace("`", string.Empty)
            .Replace('*', ' ');
        text = WebUtility.HtmlDecode(text);
        text = WhitespaceRun.Replace(text, " ").Trim();
        return Truncate(text, MaxItemLength);
    }

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max)
            return text;
        // 别把代理对（表情等）从中间切开
        var cut = max - 1;
        if (cut > 0 && char.IsLowSurrogate(text[cut]))
            cut--;
        return text[..cut].TrimEnd() + "…";
    }
}
