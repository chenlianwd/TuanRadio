using System;
using System.Collections.Generic;
using System.Linq;

namespace AIRadio.Desktop.Services;

/// <summary>带逐源报告的搜索结果：报告与结果同源，杜绝读到别的并发请求的状态。</summary>
public sealed record SearchOutcome(List<OnlineTrack> Tracks, IReadOnlyList<SourceSearchStatus> Report)
{
    public bool CanRetry => Report.Any(item => item.CanRetry);

    public bool IsIncomplete => Tracks.Count == 0 &&
        (Report.Any(item => item.IsSearchIssue) || !Report.Any(item => item.Status == "ok"));

    // 优先展示需要用户处理的故障，未配置的可选源不干扰其他音源的正常结果。
    public SourceSearchStatus? PrimaryIssue =>
        Report.FirstOrDefault(item => item.IsSearchIssue && !item.CanRetry)
        ?? Report.FirstOrDefault(item => item.IsSearchIssue)
        ?? (IsIncomplete ? Report.FirstOrDefault(item => item.Status == "disabled") : null);
}

/// <summary>单个音源搜索状态（成功/超时/失败 + 原因；Note 附加说明如"已过滤"；
/// FailureKind 为业务失败的结构化分类，供 UI 渲染用户可读文案，默认 None=非业务失败）。
/// 命名空间保持 AIRadio.Desktop.Services：PlaylistViewModel 等消费方以 Services. 前缀引用，
/// 迁入 Music/Contracts 只挪文件不换命名空间（docs/plans 2026-09-20 §3.6）。</summary>
public record SourceSearchStatus(
    string Name,
    string Status,
    int Count,
    string? Error,
    string? Note = null,
    MusicSourceFailureKind FailureKind = MusicSourceFailureKind.None)
{
    public TimeSpan? RetryAfter { get; init; }

    public bool CanRetry => RetryAfter != null || Status == "timeout" ||
        (Status == "failed" && FailureKind is MusicSourceFailureKind.None or MusicSourceFailureKind.Unknown);

    public bool IsSearchIssue => RetryAfter != null || Status is "timeout" or "failed";
}

/// <summary>把单个音源的搜索状态写成给听众看的一行话。桌面的搜索状态行与安卓的诊断面板共用。
/// hasCaptchaEntry：这一端的设置页有没有「滑块验证」入口，决定风控那条怎么指路。</summary>
public static class SourceStatusText
{
    public static string Format(SourceSearchStatus status, bool hasCaptchaEntry = true)
    {
        var name = AppLanguage.MusicSourceName(status.Name);
        if (status.RetryAfter is { } delay)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds));
            return AppLanguage.T($"{name}连续连接失败，已暂停请求，请在 {seconds} 秒后重试",
                $"{name} paused after repeated connection failures. Retry in {seconds}s.");
        }
        return status.Status switch
        {
            "ok" => LocalizeDetail(status.Note) is { Length: > 0 } note
                ? AppLanguage.T($"{name}搜到{status.Count}条({note})", $"{name}: {status.Count} results ({note})")
                : AppLanguage.T($"{name}成功{status.Count}条", $"{name}: {status.Count} result(s)"),
            "ready" => LocalizeDetail(status.Note ?? status.Error) is { Length: > 0 } info
                ? AppLanguage.T($"{name}已就绪（{info}）", $"{name} ready ({info})")
                : AppLanguage.T($"{name}已就绪", $"{name} ready"),
            "timeout" => AppLanguage.T($"{name}响应超时，请重试或切换音源", $"{name} timed out. Retry or switch sources."),
            "disabled" => LocalizeDetail(status.Note ?? status.Error) is { Length: > 0 } reason
                ? AppLanguage.T($"{name}已停用（{reason}）", $"{name} disabled ({reason})")
                : AppLanguage.T($"{name}已停用", $"{name} disabled"),
            _ => FormatFailed(status, name, hasCaptchaEntry)
        };
    }

    private static string? LocalizeDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return detail;
        return detail switch
        {
            "已在设置中停用" or "Disabled in settings"
                => AppLanguage.T("已在设置中停用", "Disabled in settings"),
            "尚未配置服务器" or "Server not configured"
                => AppLanguage.T("尚未配置服务器", "Server not configured"),
            "尚未配置 Client ID" or "Client ID not configured"
                => AppLanguage.T("尚未配置 Client ID", "Client ID not configured"),
            "按条款不做主动探测" or "Remote probe skipped per API terms"
                => AppLanguage.T("按条款不做主动探测", "Remote probe skipped per API terms"),
            "可播性检查超时，已跳过" or "playability check timed out, skipped"
                => AppLanguage.T("可播性检查超时，已跳过", "playability check timed out, skipped"),
            "试听或失效片段，已过滤" or "preview or stale clips only, filtered"
                => AppLanguage.T("试听或失效片段，已过滤", "preview or stale clips only, filtered"),
            _ when TryExtractCircuitSeconds(detail, out var seconds)
                => AppLanguage.T($"连续接口故障，暂停请求 {seconds} 秒", $"circuit open for {seconds}s after repeated transport failures"),
            _ => detail
        };
    }

    private static bool TryExtractCircuitSeconds(string detail, out string seconds)
    {
        const string zhPrefix = "连续接口故障，暂停请求 ";
        const string zhSuffix = " 秒";
        if (detail.StartsWith(zhPrefix, StringComparison.Ordinal) && detail.EndsWith(zhSuffix, StringComparison.Ordinal))
        {
            seconds = detail[zhPrefix.Length..^zhSuffix.Length];
            return seconds.Length > 0;
        }
        const string enPrefix = "circuit open for ";
        const string enSuffix = "s after repeated transport failures";
        if (detail.StartsWith(enPrefix, StringComparison.Ordinal) && detail.EndsWith(enSuffix, StringComparison.Ordinal))
        {
            seconds = detail[enPrefix.Length..^enSuffix.Length];
            return seconds.Length > 0;
        }
        seconds = string.Empty;
        return false;
    }

    /// <summary>
    /// failed 状态按结构化分类渲染用户可读文案与恢复建议；
    /// 未分类异常不向用户显示上游错误原文。
    /// AuthExpired 同时覆盖"酷狗登录态失效"（扫码可解）与"网易 code≠200"（常见为本地
    /// 代理未就绪，扫码无效），文案必须取两类场景皆不误导的措辞。
    /// </summary>
    private static string FormatFailed(SourceSearchStatus status, string name, bool hasCaptchaEntry)
    {
        if (string.Equals(status.Name, "OpenSubsonic", StringComparison.OrdinalIgnoreCase) &&
            status.FailureKind is MusicSourceFailureKind.NotSignedIn or MusicSourceFailureKind.AuthExpired)
            return AppLanguage.T(
                $"{name}认证失败，请到设置检查私有曲库地址和账号",
                $"{name} authentication failed; check the private library server and account in Settings");
        return status.FailureKind switch
        {
            MusicSourceFailureKind.PluginSignIn => AppLanguage.T(
                $"{name}需要登录，请检查音乐插件的账号和授权",
                $"{name} requires sign-in. Check the music plugin account and permissions."),
            MusicSourceFailureKind.PluginVerification => AppLanguage.T(
                $"{name}需要额外验证，请按音源提供方的提示操作",
                $"{name} requires additional verification. Follow the provider's instructions."),
            MusicSourceFailureKind.PluginRegion => AppLanguage.T(
                $"{name}在当前地区不可用", $"{name} is unavailable in your region."),
            MusicSourceFailureKind.NotSignedIn => AppLanguage.T(
                $"{name}未登录，请到设置的音源账号扫码登录",
                $"{name} is not signed in; scan the QR code under Music accounts in Settings"),
            MusicSourceFailureKind.AuthExpired => AppLanguage.T(
                $"{name}登录态或本地服务异常，请到设置检查音源账号后重试",
                $"{name} sign-in or local service issue; check the music account in Settings and retry"),
            MusicSourceFailureKind.RiskControl => hasCaptchaEntry
                ? AppLanguage.T(
                    $"{name}触发风控验证，请到设置点击「滑块验证」；播放时会尝试自动弹出验证页",
                    $"{name} triggered a captcha check; use \"Captcha verify\" in Settings. Playback will try to open the verification page automatically")
                : AppLanguage.T(
                    $"{name}触发了风控验证，暂时用不了，过一会儿再试",
                    $"{name} triggered a captcha check and can't be used right now; try again later"),
            MusicSourceFailureKind.ApiBroken => AppLanguage.T(
                $"{name}接口暂时不可用，已跳过",
                $"{name} is temporarily unavailable; skipped"),
            _ => AppLanguage.T($"{name}暂时不可用，请检查网络后重试或切换音源",
                $"{name} is unavailable. Check your connection and retry or switch sources.")
        };
    }
}
