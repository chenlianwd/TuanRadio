using System;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 保留历史旧凭据槽位常量与设置兼容占位，公开宿主不再主动读取或写入旧平台凭据。
/// </summary>
public sealed class MusicAccountStore
{
    public const string NeteaseCredentialService = "netease-cookie";
    public const string KugouCredentialService = "kugou-cookie";
    public const string KugouDeviceIdentityService = "kugou-device-v1";
    public const string KugouDfidOwnerService = "kugou-dfid-owner-v1";
    public const string SoundCloudClientIdService = "soundcloud-client-id-v1";
    public const string SoundCloudClientSecretService = "soundcloud-client-secret-v1";

    public string YtdlpCookieBrowser { get; set; } = "";

    public MusicAccountStore(ISecureStorage storage)
    {
        _ = storage;
    }
}
