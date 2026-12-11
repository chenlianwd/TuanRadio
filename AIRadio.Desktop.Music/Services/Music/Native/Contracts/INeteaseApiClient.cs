using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace AIRadio.NativeProviders.Contracts;

/// <summary>
/// Normalized response returned by <see cref="INeteaseApiClient"/> operations, matching the
/// payload shape expected by existing Netease music/account services while exposing response cookies.
/// </summary>
public sealed record NeteaseApiResponse(
    HttpStatusCode StatusCode,
    string BodyJson,
    IReadOnlyList<string> SetCookies);

/// <summary>
/// Transport-agnostic contract covering the exact NetEase Cloud Music endpoint subset used by TuanRadio.
/// Implementations can be either the desktop local Node proxy or the pure C# native client.
/// </summary>
public interface INeteaseApiClient
{
    Task<NeteaseApiResponse> RegisterAnonymousAsync(CancellationToken cancellationToken = default);

    Task<NeteaseApiResponse> SearchAsync(
        string keywords,
        int limit = 20,
        int offset = 0,
        int type = 1,
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<NeteaseApiResponse> GetSongUrlV1Async(
        string trackId,
        string level = "exhigh",
        string? cookie = null,
        CancellationToken cancellationToken = default);

    Task<NeteaseApiResponse> CreateQrKeyAsync(CancellationToken cancellationToken = default);

    /// <summary>Builds the login QR URL locally without a network roundtrip.</summary>
    string BuildQrLoginUrl(string unikey);

    Task<NeteaseApiResponse> CheckQrStatusAsync(
        string unikey,
        CancellationToken cancellationToken = default);

    Task<NeteaseApiResponse> GetLoginStatusAsync(
        string cookie,
        CancellationToken cancellationToken = default);
}
