using System;
using System.Collections.Generic;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Platform;

/// <summary>五套配色的键与两种语言下的名称。</summary>
public static class AndroidAccentPalettes
{
    public static readonly IReadOnlyList<(string Key, string NameZh, string NameEn)> Presets =
    [
        ("blue", "极光午夜", "Midnight Aurora"),
        ("violet", "星云霓虹", "Nebula Neon"),
        ("emerald", "翡翠黑胶", "Emerald Vinyl"),
        ("amber", "暖金黑胶", "Warm Champagne"),
        ("winter", "冬日圣诞", "Winter Frost"),
    ];
}

/// <summary>移动端可用的频谱样式清单与旧值归一化（移除 VU 表与示波器后旧配置平滑回落）。</summary>
public static class AndroidSpectrumStyles
{
    public const string DefaultRegular = "bars";
    public const string DefaultWinter = "aurora";
    public const string WinterPaletteKey = "winter";

    public static readonly string[] All =
        ["bars", "mirror", "wave", "particles", "vfd", "aurora", "off"];

    public static bool IsWinterPalette(string? accentPalette)
        => string.Equals(accentPalette?.Trim(), WinterPaletteKey, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string? style, string fallback = DefaultRegular) => style?.Trim().ToLowerInvariant() switch
    {
        "bars" => "bars",
        "mirror" => "mirror",
        "wave" => "wave",
        "particles" => "particles",
        "vfd" => "vfd",
        "aurora" => "aurora",
        "off" => "off",
        _ => fallback
    };

    // 设置页、舞台与对话改设置的回执共用这一份名称
    public static string GetLabel(string style) => style.Trim().ToLowerInvariant() switch
    {
        "mirror" => AppLanguage.T("镜像脉冲", "Mirror"),
        "wave" => AppLanguage.T("霓虹波形", "Wave"),
        "particles" => AppLanguage.T("星点粒子", "Particles"),
        "vfd" => AppLanguage.T("复古荧光", "VFD"),
        "aurora" => AppLanguage.T("极光微澜", "Aurora"),
        "off" => AppLanguage.T("关闭", "Off"),
        _ => AppLanguage.T("经典柱状", "Bars"),
    };
}
