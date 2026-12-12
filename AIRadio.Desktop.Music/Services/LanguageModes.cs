using System;
using System.Collections.Generic;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 界面语言设置的三态：
/// - <see cref="System"/>：跟随系统语言，取系统语言列表里第一个受支持的中文或英文；
/// - <see cref="Zh"/> / <see cref="En"/>：手动固定。
/// 由宿主解析成 zh/en 后交给 AppLanguage.Apply；本类不读取平台 API，可无头测试。
/// </summary>
public static class LanguageModes
{
    public const string System = "system";
    public const string Zh = "zh";
    public const string En = "en";

    public static readonly IReadOnlyList<string> All = new[] { System, Zh, En };

    /// <summary>规范化语言模式字符串；空值或非法值一律回退为跟随系统（system）。</summary>
    public static string Normalize(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return System;

        return mode.Trim().ToLowerInvariant() switch
        {
            Zh => Zh,
            En => En,
            _ => System,
        };
    }

    /// <summary>
    /// 解析当前实际生效的语言。手动固定优先；跟随系统时取 systemLanguages（按优先级排列的
    /// 语言标签）里第一个中文或英文；都不受支持或列表为空时回落中文（与 AppLanguage 的默认一致）。
    /// </summary>
    public static string Resolve(string? mode, IReadOnlyList<string> systemLanguages)
    {
        var normalized = Normalize(mode);
        if (normalized == Zh || normalized == En)
            return normalized;

        foreach (var language in systemLanguages)
        {
            if (string.IsNullOrWhiteSpace(language))
                continue;

            var tag = language.Trim();
            if (tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return Zh;
            if (tag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                return En;
        }

        return Zh;
    }
}
