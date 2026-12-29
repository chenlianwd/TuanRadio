using System;
using AIRadio.Desktop.Models;
using static AIRadio.Desktop.Services.AppLanguage;

namespace AIRadio.Desktop.Services;

// 只认整句，避免把歌名、否定句或带点歌的复合指令当成偏好。
internal enum StationTaste { Default, Classics, Brighter, Gentler, Upbeat, Cantonese,
    CantoneseClassics, GentleCantonese, GentleClassics, GentleCantoneseClassics, UpbeatCantonese }

internal static class StationTasteRules
{
    // 临时偏好自然到期时长：覆盖单次晚间/半日收听，避免跨天残留影响长期收听。
    internal static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(4);

    internal static StationTaste? Parse(string text) =>
        text.Trim().TrimEnd('。', '！', '!', '.').TrimEnd().ToLowerInvariant() switch
        {
            "多来点老歌" or "多放点老歌" or "今天多放点老歌" or "多来点经典老歌" or "来点老歌" or "来点经典老歌" or "换点老歌" or "放点老歌" or "more oldies" or "play more oldies" or "classic oldies" => StationTaste.Classics,
            "今天别放这么伤感的" or "别放这么伤感的" or "今天别放伤感的歌" or "少放点伤感的歌" or "少放点悲伤的" or "少放点悲伤的歌" or "别放悲伤的歌" or "来点开心的" or "换点开心的" or "来点轻快的" or "less sad music" or "play something cheerful" => StationTaste.Brighter,
            "接下来轻柔一点" or "接下来轻松一点" or "轻松一点" or "今晚轻松一点" or "多放点轻音乐" or "来点舒缓的" or "换点轻松的" or "来点轻松的" or "轻柔一点" or "柔和一点" or "放点轻音乐" or "more relaxing music" or "play something relaxing" or "something relaxing" => StationTaste.Gentler,
            "接下来活泼一点" or "多放点欢快的歌" or "来点有活力的" or "提神一点" or "来点提神的" or "来点节奏感强的" or "换点欢快的" or "活泼一点" or "more upbeat music" or "play something upbeat" or "something upbeat" => StationTaste.Upbeat,
            "今晚只听粤语" or "只听粤语" or "今晚听粤语" or "多放点粤语歌" or "来点粤语歌" or "换点粤语歌" or "cantonese only tonight" or "only cantonese tonight" or "play cantonese songs" => StationTaste.Cantonese,
            "恢复默认推荐" or "恢复正常推荐" or "取消临时偏好" or "恢复默认" or "清除临时偏好" or "恢复正常" or "reset recommendations" or "back to normal" or "clear preference" => StationTaste.Default,
            "来点粤语老歌" or "今晚听点粤语老歌" or "play cantonese oldies" => StationTaste.CantoneseClassics,
            "来点轻松的粤语歌" or "今晚听点轻松的粤语歌" or "play relaxing cantonese songs" => StationTaste.GentleCantonese,
            "来点轻松的老歌" or "今晚听点轻松的老歌" or "play relaxing oldies" => StationTaste.GentleClassics,
            "来点轻松的粤语老歌" or "今晚听点轻松的粤语老歌" or "play relaxing cantonese oldies" => StationTaste.GentleCantoneseClassics,
            "来点欢快的粤语歌" or "今晚听点欢快的粤语歌" or "play upbeat cantonese songs" => StationTaste.UpbeatCantonese,
            _ => null
        };

    internal static string Query(this StationTaste taste) => taste switch
    {
        StationTaste.Classics => T("经典老歌", "classic oldies"),
        StationTaste.Brighter => T("轻快 愉悦", "cheerful pop"),
        StationTaste.Gentler => T("舒缓 轻音乐", "relaxing music"),
        StationTaste.Upbeat => T("欢快 活力", "upbeat pop"),
        StationTaste.Cantonese => T("粤语 经典流行", "cantonese pop"),
        StationTaste.CantoneseClassics => T("粤语老歌", "Cantonese oldies"),
        StationTaste.GentleCantonese => T("轻松的粤语歌", "relaxing Cantonese songs"),
        StationTaste.GentleClassics => T("轻松的老歌", "relaxing oldies"),
        StationTaste.GentleCantoneseClassics => T("轻松的粤语老歌", "relaxing Cantonese oldies"),
        StationTaste.UpbeatCantonese => T("欢快的粤语歌", "upbeat Cantonese songs"),
        _ => string.Empty
    };

    internal static string Hint(this StationTaste taste) => taste switch
    {
        StationTaste.Brighter => T("轻快的歌，尽量避开伤感的曲子", "cheerful songs and avoid sad ones"),
        StationTaste.Gentler => T("舒缓的轻音乐", "relaxing music"),
        StationTaste.Upbeat => T("节奏欢快的歌", "upbeat songs"),
        StationTaste.Cantonese => T("粤语歌", "Cantonese songs"),
        _ => taste.Query()
    };

    internal static string Reply(this StationTaste taste, RadioSceneMode scene)
    {
        if (taste == StationTaste.Default)
            return T("已取消临时偏好，下次自动推荐按原来的方式选歌。", "Temporary preference cleared. The next recommendation will use your usual mix.");
        var when = scene is RadioSceneMode.Sleep or RadioSceneMode.Focus
            ? T("退出当前场景后", "After leaving this mode")
            : T("从下次自动推荐起", "From the next automatic recommendation");
        return T($"{when}，我会优先选{taste.Hint()}。仅本次收听有效，说「恢复默认推荐」就能取消。",
            $"{when}, I’ll favor {taste.Hint()} for this session. Say “reset recommendations” to clear it.");
    }

    internal static bool AvoidSadTitle(string title) =>
        title.Contains("伤感") || title.Contains("悲伤") || title.Contains("心碎") ||
        title.Contains("melancholy", StringComparison.OrdinalIgnoreCase) ||
        Array.Exists(title.Split([' ', '-', '_', '(', ')']), part => part.Equals("sad", StringComparison.OrdinalIgnoreCase));
}
