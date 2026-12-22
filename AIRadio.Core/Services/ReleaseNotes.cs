using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace AIRadio.Desktop.Services;

/// <summary>某个版本的发布说明摘要：从 Release 正文提炼出的纯文本条目（最多三条）。</summary>
public sealed record ReleaseNotes(IReadOnlyList<string> Items)
{
    /// <summary>
    /// 摘要与界面语言对不对得上（中文正文配英文界面，或反过来）。对不上时界面只显示版本与发布页链接。
    /// </summary>
    public bool MatchesUiLanguage(string uiLanguage)
    {
        var text = string.Concat(Items);
        var hasHan = text.Any(c => c is >= '\u4E00' and <= '\u9FFF');
        return uiLanguage == "en" ? !hasHan : hasHan;
    }
}

/// <summary>
/// 把 Release 的 Markdown 正文提炼成几句纯文本：优先取「本版更新」小节下的列表项，
/// 没有这个小节时取正文开头的说明。图片与 HTML 一律去掉，界面不加载任何远程资源。
/// 桌面端按标签单独读取正文；安卓端的发布列表里本来就带着正文，两端共用这一份提炼规则。
/// </summary>
public static class ReleaseNotesExtractor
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
