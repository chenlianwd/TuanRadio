namespace AIRadio.Desktop.Services.Music;

/// <summary>播放解析的可诊断结果。诊断码只能是本地稳定分类，不保存上游响应或带签名地址。</summary>
public enum PlaybackFailureKind
{
    None,
    NotFound,
    PreviewOnly,
    AuthRequired,
    SubscriptionRequired,
    PurchaseRequired,
    RegionRestricted,
    RiskVerificationRequired,
    SourceUnavailable,
    Timeout,
    TransportRejected,
    PluginPermissionRequired,
    OfflineAuthorized
}

internal static class PluginPlaybackFeedback
{
    internal static string Message(PlaybackFailureKind reason) => reason switch
    {
        PlaybackFailureKind.OfflineAuthorized => AppLanguage.T("离线授权通过，样例不提供音频。", "Offline authorization passed. No audio is provided."),
        PlaybackFailureKind.PluginPermissionRequired => AppLanguage.T("请在音乐插件设置中检查播放权限。", "Check playback permission in Music Plugins."),
        PlaybackFailureKind.AuthRequired => AppLanguage.T("请在音乐插件中登录后重新点播。", "Sign in under Music Plugins and select the track again."),
        PlaybackFailureKind.RiskVerificationRequired => AppLanguage.T("音源限制了播放，请先完成账号验证。", "Playback is restricted. Verify your account with the provider."),
        PlaybackFailureKind.SubscriptionRequired => AppLanguage.T("这首歌需要会员权限。", "A subscription is required for this track."),
        PlaybackFailureKind.PurchaseRequired => AppLanguage.T("这首歌需要单独购买。", "This track requires a separate purchase."),
        PlaybackFailureKind.RegionRestricted => AppLanguage.T("当前地区无法播放这首歌。", "This track is unavailable in your region."),
        PlaybackFailureKind.PreviewOnly => AppLanguage.T("这首歌仅提供试听。", "Only a preview is available."),
        PlaybackFailureKind.Timeout => AppLanguage.T("音源连接超时，请稍后重试。", "The source timed out. Try again later."),
        PlaybackFailureKind.NotFound => AppLanguage.T("未找到这首歌，可能已下架。", "This track could not be found."),
        PlaybackFailureKind.TransportRejected => AppLanguage.T("播放地址或授权无效，已停止请求。", "Invalid media address or authorization. Request stopped."),
        _ => AppLanguage.T("音源暂时不可用，请稍后重试。", "The source is unavailable. Try again later.")
    };
}

public sealed record MediaResolutionResult(
    ResolvedMedia? Media,
    PlaybackFailureKind Failure,
    string ProviderId,
    string? DiagnosticCode,
    bool IsRetryable)
{
    public static MediaResolutionResult Playable(ResolvedMedia media)
        => new(media, PlaybackFailureKind.None, media.Track.ProviderId, null, false);

    public static MediaResolutionResult Failed(string providerId, PlaybackFailureKind failure,
        bool retryable = false)
        => new(null, failure, providerId, failure.ToString(), retryable);
}
