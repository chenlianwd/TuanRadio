using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.NativeProviders.Contracts;

/// <summary>
/// Normalized response returned by <see cref="IKugouApiClient"/> operations.
/// Includes <see cref="SsaCode"/> when upstream returns an <c>ssa-code</c> risk-control header.
/// </summary>
public sealed record KugouApiResponse(
    HttpStatusCode StatusCode,
    string BodyJson,
    IReadOnlyList<string> SetCookies,
    string? SsaCode = null);

/// <summary>
/// Transport-agnostic contract covering the exact KuGou endpoint subset used by TuanRadio
/// (music search/play, account QR/refresh/detail/VIP, playlist sync, and verification probe).
/// </summary>
public interface IKugouApiClient
{
    Task<KugouApiResponse> SearchAsync(
        string keywords,
        int page = 1,
        int pageSize = 30,
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> GetSongUrlAsync(
        string hash,
        string quality = "128",
        long albumId = 0,
        long albumAudioId = 0,
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> GetSongUrlAuthMergeAsync(
        string hash,
        string quality = "128",
        long albumId = 0,
        long albumAudioId = 0,
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> GetUserPlaylistsAsync(
        int page = 1,
        int pageSize = 30,
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> GetPlaylistTracksAsync(
        string listId,
        int page = 1,
        int pageSize = 30,
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> CreateQrKeyAsync(CancellationToken cancellationToken = default);

    Task<KugouApiResponse> CheckQrStatusAsync(
        string qrCodeKey,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> RefreshLoginTokenAsync(
        string cookie,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> RegisterDeviceAsync(
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> GetUserDetailAsync(
        string cookie,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> GetUserVipDetailAsync(
        string cookie,
        CancellationToken cancellationToken = default);

    Task<KugouApiResponse> GetUserVerifyAuthAsync(
        string cookie,
        CancellationToken cancellationToken = default);
}
