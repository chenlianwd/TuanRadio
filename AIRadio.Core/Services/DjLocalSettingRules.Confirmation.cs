using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

public static partial class DjLocalSettingRules
{
    // 在生成卡片时解析为具体主播，确认时仍用卡片上的 ID，避免列表变化后换错人。
    public const string NextHost = "下一位主播";

    public static CharacterProfile? NextCharacter(IEnumerable<CharacterProfile> characters, string? currentId)
    {
        var hosts = characters.ToArray();
        if (hosts.Length == 0)
            return null;
        var current = Array.FindIndex(hosts, host => string.Equals(host.Id, currentId, StringComparison.OrdinalIgnoreCase));
        return hosts[(current + 1) % hosts.Length];
    }

    private const string ChangeTo = "(?:换成|改成|切换成|切换到|切到|设成|设置为|设为|改为|换到|换为)";
    private static readonly Regex NamedHost = new(
        @"^(?:(?:把|将)?(?:值班)?主播" + ChangeTo + @"|换主播到)(?<name>[\p{L}\p{N}_-]{1,32})$");
    private static readonly Regex Language = new(
        @"^(?:(?:把|将)?(?:界面)?语言)?" + ChangeTo + @"(?<language>中文|英文|英语|汉语)(?:界面)?$");
    private static readonly Regex Policy = new(
        @"^(?:(?:把|将)?(?:换源策略|音源策略|音源路由策略))?" + ChangeTo + @"(?<policy>稳定|覆盖|音质)优先$");
    private static readonly Regex Toggle = new(
        @"^(?:(?<verb>开启|启用|打开|关闭|关掉|停用|禁用)|(?:把|将))(?<name>学习我的口味|学习收听口味|口味学习|聊天学习|网易云音乐|网易云|酷狗音乐|酷狗|酷我音乐|酷我|咪咕音乐|咪咕|本地曲库|私有曲库|Audius|Jamendo|SoundCloud|OpenSubsonic)(?:音源)?(?(verb)|(?<verb>开启|启用|打开|关闭|关掉|停用|禁用))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 只生成提案，最终校验、确认、取消和撤销沿用各端的设置控制器。
    private static DjSettingChangeRequest? ParseConfirmation(string clause)
    {
        if (clause is "换主播" or "换一位主播" or "换个主播" or "换一个主播" or "换下一位主播" or NextHost)
            return new("character_id", Text(NextHost));
        if (NamedHost.Match(clause) is { Success: true } host)
            return new("character_id", Text(host.Groups["name"].Value));
        if (Language.Match(clause) is { Success: true } language)
            return new("language", Text(language.Groups["language"].Value is "中文" or "汉语" ? "zh" : "en"));
        if (clause is "语言跟随系统" or "界面语言跟随系统" or "把界面语言改成跟随系统")
            return new("language", Text("system"));
        if (Policy.Match(clause) is { Success: true } policy)
            return new("music_source_policy", Text(policy.Groups["policy"].Value switch
            {
                "稳定" => "stability",
                "音质" => "quality",
                _ => "coverage"
            }));
        if (Toggle.Match(clause) is not { Success: true } toggle)
            return null;
        var enabled = toggle.Groups["verb"].Value is "开启" or "启用" or "打开";
        var name = toggle.Groups["name"].Value;
        if (name == "聊天学习")
            return new("chat_learning_enabled", Bool(enabled));
        if (name is "学习我的口味" or "学习收听口味" or "口味学习")
            return new("listener_profile_enabled", Bool(enabled));

        var provider = DjSettingValues.NormalizeProviderId(name).ToLowerInvariant();
        using var document = JsonDocument.Parse($$"""{"provider":"{{provider}}","enabled":{{(enabled ? "true" : "false")}}}""");
        return new("music_provider_enabled", document.RootElement.Clone());
    }
}
