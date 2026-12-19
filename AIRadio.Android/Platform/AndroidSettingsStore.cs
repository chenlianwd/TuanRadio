using System.Text.Json;
using System.Text.Json.Serialization;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android 端非敏感偏好持久化模型（所有 API Key 与音源凭据均存 AndroidKeyStore，不进入此文件）。
/// </summary>
public sealed class AndroidAppSettings
{
    public const int CurrentVersion = 2;

    public int Version { get; set; } = CurrentVersion;
    public bool IsDarkTheme { get; set; } = true;
    // 深浅色三态（AndroidThemeModes）。旧设置里没有这一项（null）：沿用 IsDarkTheme，升级不改观感
    public string? ThemeMode { get; set; }
    public string AccentPalette { get; set; } = "blue";
    public string SpectrumStyle { get; set; } = AndroidSpectrumStyles.DefaultRegular;
    // 切入/切出冬日圣诞时各自记忆的频谱样式（冬日默认极光微澜，不抢飘雪与彩灯视线）
    public string? RegularSpectrumStyle { get; set; }
    public string? WinterSpectrumStyle { get; set; }
    public bool StarfieldEnabled { get; set; } = true;
    // 舞台的频谱用播放器解码出的 PCM 来算；关掉后回到模拟波形
    public bool RealSpectrumEnabled { get; set; } = true;
    public string LanguageMode { get; set; } = LanguageModes.System;
    public string CharacterId { get; set; } = "haru";
    public bool TtsEnabled { get; set; } = true;

    // 内置主播的音色与语速音调覆盖：按主播编号存，只写改过的那一项。
    // 自定义主播的音色、语速音调和语音引擎存在它自己的配置里，不进这张表
    public Dictionary<string, AndroidCharacterOverride> CharacterOverrides { get; set; } = new();
    // 调频音效：选台与 DJ 开口前的扫频
    public bool RadioSoundFxEnabled { get; set; } = true;
    // 外部语音引擎连不上时退回内置音色
    public bool ExternalTtsFallbackToEdge { get; set; } = true;
    public bool ChatLearningEnabled { get; set; } = true;
    // 关闭 = 停止记录收听习惯，DJ 与推荐暂不参考；已有的记录保留，重开即恢复
    public bool ListeningProfileEnabled { get; set; } = true;
    public bool AiSetupPromptDismissed { get; set; }

    // DJ 聊天气用的城市：留空按网络位置估计；选了城市就带着坐标直取
    public string? WeatherCity { get; set; }
    public double? WeatherLatitude { get; set; }
    public double? WeatherLongitude { get; set; }

    // LLM 非敏感端点配置（API Key 独立存 AndroidSecureStorage）
    public string LlmPresetId { get; set; } = LlmProviderCatalog.FreeCloudPresetId;
    public string LlmEndpointId { get; set; } = LlmProviderCatalog.FreeCloudEndpointId;
    public string LlmProtocol { get; set; } = "openai";
    public string LlmBaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";
    public string LlmModel { get; set; } = LlmProviderCatalog.FreeCloudModelId;

    // 播客倍速记住上次的档位，只对播客单集生效
    public float PodcastPlaybackRate { get; set; } = 1.0f;

    // 关掉过更新提示的那个版本；出了更新的版本还会再提示
    public string? DismissedUpdateVersion { get; set; }

    // 音源的顺序与启停：顺序里没写的音源排在后面，按默认顺序
    public List<string> MusicSourceOrder { get; set; } = new();
    public List<string> DisabledMusicSources { get; set; } = new();
    public string MusicSourcePolicy { get; set; } = "coverage";
}

/// <summary>一位内置主播被改过的项目：没改的是 null，沿用主播默认值。</summary>
public sealed class AndroidCharacterOverride
{
    public string? VoiceId { get; set; }
    public int? EdgePitchHz { get; set; }
    public int? EdgeRatePct { get; set; }
}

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

/// <summary>深浅色三态：跟随系统 / 深色 / 浅色。</summary>
public static class AndroidThemeModes
{
    public const string System = "system";
    public const string Dark = "dark";
    public const string Light = "light";

    public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        Dark => Dark,
        Light => Light,
        _ => System
    };

    // 设置里生效的那一档：没写过的是旧设置，按原来的深浅色解读
    public static string Resolve(AndroidAppSettings settings)
        => settings.ThemeMode is null
            ? (settings.IsDarkTheme ? Dark : Light)
            : Normalize(settings.ThemeMode);
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AndroidAppSettings))]
internal sealed partial class AndroidSettingsJsonContext : JsonSerializerContext
{
}

public sealed class AndroidSettingsStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AndroidAppSettings Current { get; private set; } = new();

    public AndroidSettingsStore(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _filePath = paths.GetAppDataPath("android-settings.json");
    }

    /// <summary>
    /// 启动时一次读出偏好，保证首帧语言和第一次搜索、播控使用相同的已保存设置。
    /// 读取失败时由后台初始化重试。
    /// </summary>
    public bool TryPreload()
    {
        try
        {
            if (!File.Exists(_filePath))
                return true;

            var json = File.ReadAllText(_filePath);
            var loaded = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize(json, AndroidSettingsJsonContext.Default.AndroidAppSettings);
            if (loaded is not null)
            {
                ApplyMigrations(loaded);
                Current = loaded;
            }
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("Preload settings warning: {ErrorType}", ex.GetType().Name);
            return false;
        }
    }

    public async Task<AndroidAppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        var migrated = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
                return Current;

            var json = await File.ReadAllTextAsync(_filePath, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var loaded = JsonSerializer.Deserialize(json, AndroidSettingsJsonContext.Default.AndroidAppSettings);
                if (loaded != null)
                {
                    migrated = ApplyMigrations(loaded);
                    Current = loaded;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Serilog.Log.Warning("Load settings warning: {ErrorType}", ex.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }

        if (migrated)
            await SaveAsync(cancellationToken).ConfigureAwait(false);

        return Current;
    }

    private static bool ApplyMigrations(AndroidAppSettings settings)
    {
        var changed = false;

        if (settings.Version < AndroidAppSettings.CurrentVersion)
        {
            // 升级保留既有用户观感（不覆写已保存配色）；新默认仅对全新安装生效
            settings.Version = AndroidAppSettings.CurrentVersion;
            changed = true;
        }

        // 旧配置若保存了已移除的样式（如 vu / crt），读取时即刻归一，避免设置页无选中项
        var defaultFallback = AndroidSpectrumStyles.IsWinterPalette(settings.AccentPalette)
            ? AndroidSpectrumStyles.DefaultWinter
            : AndroidSpectrumStyles.DefaultRegular;
        var normalizedActive = AndroidSpectrumStyles.Normalize(settings.SpectrumStyle, defaultFallback);
        if (!string.Equals(settings.SpectrumStyle, normalizedActive, StringComparison.Ordinal))
        {
            settings.SpectrumStyle = normalizedActive;
            changed = true;
        }

        if (settings.RegularSpectrumStyle is not null)
        {
            var normalizedRegular = AndroidSpectrumStyles.Normalize(settings.RegularSpectrumStyle, AndroidSpectrumStyles.DefaultRegular);
            if (!string.Equals(settings.RegularSpectrumStyle, normalizedRegular, StringComparison.Ordinal))
            {
                settings.RegularSpectrumStyle = normalizedRegular;
                changed = true;
            }
        }

        if (settings.WinterSpectrumStyle is not null)
        {
            var normalizedWinter = AndroidSpectrumStyles.Normalize(settings.WinterSpectrumStyle, AndroidSpectrumStyles.DefaultWinter);
            if (!string.Equals(settings.WinterSpectrumStyle, normalizedWinter, StringComparison.Ordinal))
            {
                settings.WinterSpectrumStyle = normalizedWinter;
                changed = true;
            }
        }

        return changed;
    }

    // 返回有没有写进去：存盘出错只记一行日志、不抛，要先确认设置落盘再动别的东西的调用方得知道没存上
    public async Task<bool> SaveAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tmp = _filePath + ".tmp";
            var json = JsonSerializer.Serialize(Current, AndroidSettingsJsonContext.Default.AndroidAppSettings);
            await File.WriteAllTextAsync(tmp, json, cancellationToken).ConfigureAwait(false);
            File.Move(tmp, _filePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Serilog.Log.Warning("Save settings warning: {ErrorType}", ex.GetType().Name);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }
}
