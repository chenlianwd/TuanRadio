using System;
using System.Collections.Generic;
using System.Linq;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 内置的十五档免费 Edge 音色：名称、适用的界面语言、回退顺序与每档的试听台词。
/// 桌面设置页与安卓设置页共用，两端的音色清单和「实际用哪一档」的规则保持一致。
/// </summary>
public static class EdgeVoiceCatalog
{
    // (音色 Id, 中文名, 英文名)。英语两档只在英文界面下提供，见 IsSupportedForLanguage
    private static readonly (string Id, string Zh, string En)[] Voices =
    [
        ("male-qn-qingse", "青涩男声", "Soft male"),
        ("male-qn-jingying", "精英男声", "Elite male"),
        ("male-qn-badao", "霸道男声", "Bold male"),
        ("female-shaonv", "少女音", "Girl voice"),
        ("female-yujie", "知性女声", "Refined female"),
        ("female-chengshu", "成熟女声", "Grown female"),
        ("zh-CN-YunxiaNeural", "少年男声（云夏）", "Youthful male (Yunxia)"),
        ("zh-CN-liaoning-XiaobeiNeural", "东北女声（晓北）", "Northeastern female (Xiaobei)"),
        ("zh-CN-shaanxi-XiaoniNeural", "陕西女声（晓妮）", "Shaanxi female (Xiaoni)"),
        ("zh-TW-HsiaoChenNeural", "台湾女声（晓臻）", "Taiwan female (HsiaoChen)"),
        ("zh-TW-YunJheNeural", "台湾男声（云哲）", "Taiwan male (YunJhe)"),
        ("zh-HK-HiuGaaiNeural", "粤语女声（晓佳）", "Cantonese female (HiuGaai)"),
        ("zh-HK-WanLungNeural", "粤语男声（云龙）", "Cantonese male (WanLung)"),
        ("en-US-AriaNeural", "英语女声（Aria）", "English female (Aria)"),
        ("en-US-GuyNeural", "英语男声（Guy）", "English male (Guy)")
    ];

    /// <summary>清单里的第一档，中文界面和英文界面下都可用，是最后的兜底。</summary>
    public const string FirstVoiceId = "male-qn-qingse";

    /// <summary>当前界面语言下可用的音色，顺序固定。</summary>
    public static IReadOnlyList<VoiceOption> ForLanguage(string? language)
        => Voices
            .Where(voice => IsSupportedForLanguage(voice.Id, language))
            .Select(voice => new VoiceOption { Id = voice.Id, DisplayName = AppLanguage.T(voice.Zh, voice.En) })
            .ToList();

    // Edge 神经音色不能跨语种朗读（实测英语音色遇中文台词返回空音频，日语音色把中文念成
    // 日文）。DJ 只说中文或英文：英语音色只在英文界面提供，其它语种的音色一律不用；
    // 中文音色读英文台词可行，两种界面语言下都保留
    public static bool IsSupportedForLanguage(string? voiceId, string? language)
    {
        // 音色 Id 形如 zh-CN-XiaoxiaoNeural / en-US-AriaNeural，首段是语种；
        // 内置旧音色（female-shaonv 等）没有语种前缀，都是中文
        var voiceLanguage = voiceId is { Length: > 2 } && voiceId[2] == '-'
            ? voiceId[..2].ToLowerInvariant()
            : "zh";
        return voiceLanguage == "zh"
               || (voiceLanguage == "en" && string.Equals(language, "en", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 主播在当前界面语言下实际生效的音色：已保存音色 → 主播默认音色 → 清单第一档。
    /// 切换界面语言后，旧配置里的英语音色不再可用，直接沿用会让 DJ 念不出声。
    /// </summary>
    public static string ResolveEffectiveVoice(string? savedVoiceId, string? defaultVoiceId, string? language)
    {
        // 空的不算「已保存」：IsSupportedForLanguage 对没有语种前缀的 Id 一律放行，空串也会被放行
        if (!string.IsNullOrWhiteSpace(savedVoiceId) && IsSupportedForLanguage(savedVoiceId, language))
            return savedVoiceId;
        return !string.IsNullOrWhiteSpace(defaultVoiceId) && IsSupportedForLanguage(defaultVoiceId, language)
            ? defaultVoiceId
            : FirstVoiceId;
    }

    /// <summary>
    /// 每档音色一句专属介绍语：展示各自声线气质、时间中立不预设时段；
    /// 未知 Id 回落通用句。
    /// </summary>
    public static string GetPreviewText(string voiceId) => voiceId switch
    {
        "female-shaonv" => AppLanguage.T(
            "哇，欢迎回来！我就是你的电台 DJ，准备好把心情调到最亮了吗？",
            "Welcome back! I'm your radio DJ — ready to turn the mood all the way up?"),
        "female-yujie" => AppLanguage.T(
            "欢迎回来，我是你的电台 DJ。世界有点吵，我们把音量调到刚刚好。",
            "Welcome back, I'm your radio DJ. The world is a bit loud — let's set the volume just right."),
        "female-chengshu" => AppLanguage.T(
            "好久不见，我是你的电台 DJ。这一首歌，送给认真生活的你。",
            "Good to have you back. I'm your radio DJ, and this one goes out to you."),
        "male-qn-qingse" => AppLanguage.T(
            "嗨，你好呀！我是新来的实习 DJ，第一期节目，请多多关照。",
            "Hi there! I'm the new intern DJ — go easy on me, it's my first show!"),
        "male-qn-jingying" => AppLanguage.T(
            "欢迎收听，我是你的电台 DJ。节奏由我掌控，你只管交给耳朵。",
            "Welcome. I'm your radio DJ — I set the pace, you just lend me your ears."),
        "male-qn-badao" => AppLanguage.T(
            "别换台，这个频道我说了算。我是你的电台 DJ，现在，听我的。",
            "Don't touch that dial — this channel plays by my rules. I'm your radio DJ. Now, listen."),
        "zh-CN-YunxiaNeural" => AppLanguage.T(
            "哈喽！我是活力满满的少年电台 DJ，挑一首好歌，咱们这就出发吧！",
            "Hey! I'm your upbeat young radio DJ — let's queue up a great track and roll!"),
        "zh-CN-liaoning-XiaobeiNeural" => AppLanguage.T(
            "哎呀来啦！我是你的东北电台 DJ，啥烦心事儿都先放放，咱边听歌边唠嗑！",
            "Hey there! I'm your warm Northeastern radio DJ — put your worries aside and enjoy the music!"),
        "zh-CN-shaanxi-XiaoniNeural" => AppLanguage.T(
            "你好呀！我是爽朗的电台 DJ，好歌已经备齐了，舒舒服服听起来吧。",
            "Hello! I'm your cheerful radio DJ — the playlist is ready, sit back and tune in."),
        "zh-TW-HsiaoChenNeural" => AppLanguage.T(
            "哈囉，歡迎收聽！我是你的電台 DJ，讓溫柔的旋律陪你度過這段時光。",
            "Hello and welcome! I'm your radio DJ, bringing gentle melodies to keep you company."),
        "zh-TW-YunJheNeural" => AppLanguage.T(
            "你好，歡迎回到這個頻道。我是你的電台 DJ，接下來放一首輕鬆的好歌給你。",
            "Hello, welcome back to the station. I'm your radio DJ — next up is an easygoing favorite."),
        "zh-HK-HiuGaaiNeural" => AppLanguage.T(
            "哈囉，歡迎收聽！我係你嘅電台 DJ，放鬆心情，一齊聽首靚歌啦。",
            "Hello and welcome! I'm your Cantonese radio DJ — relax and enjoy a lovely song together."),
        "zh-HK-WanLungNeural" => AppLanguage.T(
            "你好，歡迎返到呢個頻道。我係你嘅電台 DJ，而家同你分享下一首好歌。",
            "Hello, welcome back. I'm your Cantonese radio DJ, sharing the next great track with you."),
        "en-US-AriaNeural" =>
            "Hey there! I'm Aria, your radio DJ — sit back, relax, and enjoy the music on air.",
        "en-US-GuyNeural" =>
            "Welcome to the station. I'm Guy, your radio DJ, spinning handpicked tracks just for you.",
        _ => AppLanguage.T(
            "你好，我是你的电台 DJ，很高兴在这里遇见你。",
            "Hi, I'm your radio DJ — great to have you here.")
    };
}
