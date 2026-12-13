using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

/// <summary>DJ 聊天回复里的一条播放指令，由控制块解析而来。</summary>
/// <param name="Query">点歌关键词；一组点播时是歌手或主题的兜底关键词；调氛围时是氛围。</param>
/// <param name="Queries">一组点播的逐首关键词。</param>
/// <param name="Count">一组点播的首数。</param>
/// <param name="Title">模型给这一组点播起的名字，没有则为 null。</param>
public sealed record DjPlaybackCommand(
    DjPlaybackAction Action,
    string? Query,
    IReadOnlyList<string> Queries,
    int Count,
    string? Title = null);

public enum DjPlaybackAction
{
    Play,
    PlaySet,
    Next,
    Pause,
    Resume,
    RecommendMore,
    ChangeMood,
}

/// <summary>DJ 聊天回复的解析结果。</summary>
/// <param name="DisplayText">去掉情绪标签与全部控制块之后的气泡文本。</param>
/// <param name="Command">本次要执行的播放指令，没有则为 null。</param>
/// <param name="SettingChanges">回复里认出的设置变更（每轮至多 3 项）；不在此执行，由调用方决定怎么处理。</param>
/// <param name="SettingBlockSeen">回复里带有调整设置的控制块，哪怕没认出要改什么。</param>
public sealed record DjChatReply(
    string DisplayText,
    DjPlaybackCommand? Command,
    IReadOnlyList<DjSettingChangeRequest> SettingChanges,
    bool SettingBlockSeen = false)
{
    /// <summary>回复里带有认得出的设置变更。</summary>
    public bool HasSettingChanges => SettingChanges.Count > 0;
}

/// <summary>
/// 解析 DJ 聊天回复里的 JSON 控制块：控制块一律不进气泡；调整设置的控制块取出键与取值，
/// 播放控制块取首个解析成功的指令，多条纯点歌合并成一组。
/// </summary>
public static partial class DjChatReplyParser
{
    public const int DefaultPlaySetSize = 5;
    public const int MinPlaySetSize = 2;
    public const int MaxPlaySetSize = 10;
    /// <summary>一轮回复里最多认几项设置变更，多出的不取。</summary>
    public const int MaxSettingChangesPerTurn = 3;

    private static readonly string[] PlaySetListProperties = ["queries", "tracks", "songs"];
    private static readonly string[] SettingActions = ["set_pref", "set_setting", "update_setting"];

    public static DjChatReply Parse(string? reply, int defaultPlaySetSize = DefaultPlaySetSize)
    {
        if (string.IsNullOrWhiteSpace(reply))
            return new DjChatReply(string.Empty, null, Array.Empty<DjSettingChangeRequest>());

        var clampedDefault = Math.Clamp(defaultPlaySetSize, MinPlaySetSize, MaxPlaySetSize);
        var first = default(DjPlaybackCommand?);
        var plainPlayQueries = new List<string>();
        // 只有多条全是纯点歌才合并成一组；夹着别的指令或坏块时仍按首个生效
        var mergeable = true;
        var settingChanges = new List<DjSettingChangeRequest>();
        var settingBlockSeen = false;

        var displayText = EmotionTagRegex().Replace(reply, string.Empty);
        displayText = ControlBlockRegex().Replace(displayText, match =>
        {
            if (TryReadBlock(match.Groups[1].Value.Trim(), clampedDefault, settingChanges, out var command))
            {
                settingBlockSeen = true;
                return string.Empty;
            }

            if (command is null)
                mergeable = false;
            else if (command.Action == DjPlaybackAction.Play)
                plainPlayQueries.Add(command.Query!);
            else
                mergeable = false;
            first ??= command;
            return string.Empty;
        });

        if (mergeable && plainPlayQueries.Count >= 2)
        {
            var merged = plainPlayQueries
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxPlaySetSize)
                .ToList();
            // 去重后只剩一条就不是一组，仍按单首点歌处理
            if (merged.Count >= 2)
                first = new DjPlaybackCommand(DjPlaybackAction.PlaySet, null, merged, merged.Count);
        }

        return new DjChatReply(displayText.Trim(), first, settingChanges, settingBlockSeen);
    }

    /// <summary>
    /// 读一个控制块。返回 true 表示它是调整设置的（变更已追加进 settingChanges）；
    /// 否则 <paramref name="command"/> 是播放指令，认不出时为 null。
    /// </summary>
    private static bool TryReadBlock(
        string json,
        int defaultPlaySetSize,
        List<DjSettingChangeRequest> settingChanges,
        out DjPlaybackCommand? command)
    {
        command = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("action", out var actionElement)
                || actionElement.ValueKind != JsonValueKind.String)
                return false;

            // action 去首尾空白、转小写
            if (actionElement.GetString()?.Trim().ToLowerInvariant() is not { } action)
                return false;

            if (SettingActions.Contains(action))
            {
                ReadSettingChanges(root, settingChanges);
                return true;
            }

            command = ReadPlaybackCommand(root, action, defaultPlaySetSize);
            return false;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static DjPlaybackCommand? ReadPlaybackCommand(JsonElement root, string action, int defaultPlaySetSize)
    {
        switch (action)
        {
            case "play" when TryGetTrimmedString(root, "query", out var query):
                return new DjPlaybackCommand(DjPlaybackAction.Play, query, Array.Empty<string>(), 0);
            case "play_set":
                return ParsePlaySet(root, defaultPlaySetSize);
            case "next":
                return Simple(DjPlaybackAction.Next);
            case "pause":
                return Simple(DjPlaybackAction.Pause);
            case "resume":
                return Simple(DjPlaybackAction.Resume);
            case "recommend_more":
                return Simple(DjPlaybackAction.RecommendMore);
            case "change_mood" when TryGetTrimmedString(root, "mood", out var mood):
                return new DjPlaybackCommand(DjPlaybackAction.ChangeMood, mood, Array.Empty<string>(), 0);
            default:
                return null;
        }
    }

    private static DjPlaybackCommand Simple(DjPlaybackAction action)
        => new(action, null, Array.Empty<string>(), 0);

    // 取值先克隆出来：JsonDocument 在本轮解析结束时就释放了
    private static void ReadSettingChanges(JsonElement root, List<DjSettingChangeRequest> sink)
    {
        if (root.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in changes.EnumerateArray())
            {
                if (sink.Count >= MaxSettingChangesPerTurn)
                    break;
                if (item.ValueKind == JsonValueKind.Object
                    && TryGetTrimmedString(item, "key", out var key)
                    && item.TryGetProperty("value", out var value))
                {
                    sink.Add(new DjSettingChangeRequest(key, value.Clone()));
                }
            }

            return;
        }

        // 小模型简写容错：{"action":"set_pref","key":"volume","value":50}
        if (sink.Count < MaxSettingChangesPerTurn
            && TryGetTrimmedString(root, "key", out var singleKey)
            && root.TryGetProperty("value", out var singleValue))
        {
            sink.Add(new DjSettingChangeRequest(singleKey, singleValue.Clone()));
        }
    }

    private static DjPlaybackCommand? ParsePlaySet(JsonElement root, int defaultPlaySetSize)
    {
        var hasQuery = TryGetTrimmedString(root, "query", out var query)
            || TryGetTrimmedString(root, "artist", out query)
            || TryGetTrimmedString(root, "theme", out query);
        var hasTitle = TryGetTrimmedString(root, "title", out var title);

        var queries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in PlaySetListProperties)
        {
            if (!root.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in list.EnumerateArray())
            {
                var entry = ReadPlaySetItem(item);
                if (string.IsNullOrEmpty(entry) || !seen.Add(entry))
                    continue;

                queries.Add(entry);
                if (queries.Count >= MaxPlaySetSize)
                    break;
            }

            if (queries.Count > 0)
                break;
        }

        if (queries.Count == 0 && !hasQuery)
            return null;

        // 明确列出的曲目不足两首时回落到默认首数
        var count = queries.Count >= MinPlaySetSize ? queries.Count : defaultPlaySetSize;
        if (root.TryGetProperty("count", out var requested) &&
            requested.ValueKind == JsonValueKind.Number &&
            requested.TryGetInt32(out var requestedCount))
            count = requestedCount;

        return new DjPlaybackCommand(
            DjPlaybackAction.PlaySet,
            hasQuery ? query : null,
            queries,
            Math.Clamp(count, MinPlaySetSize, MaxPlaySetSize),
            hasTitle ? title : null);
    }

    private static string? ReadPlaySetItem(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
            return item.GetString()?.Trim();
        if (item.ValueKind != JsonValueKind.Object)
            return null;

        if (TryGetTrimmedString(item, "query", out var query))
            return query;
        var hasArtist = TryGetTrimmedString(item, "artist", out var artist);
        var hasTitle = TryGetTrimmedString(item, "title", out var title);
        return (hasArtist, hasTitle) switch
        {
            (true, true) => $"{artist} {title}",
            (false, true) => title,
            _ => null,
        };
    }

    private static bool TryGetTrimmedString(JsonElement root, string property, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        var trimmed = element.GetString()!.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;
        value = trimmed;
        return true;
    }

    [GeneratedRegex(@"\[(happy|sad|calm|neutral|angry|surprised)\]", RegexOptions.IgnoreCase)]
    private static partial Regex EmotionTagRegex();

    [GeneratedRegex(@"<cmd>([\s\S]*?)</cmd>", RegexOptions.IgnoreCase)]
    private static partial Regex ControlBlockRegex();
}
