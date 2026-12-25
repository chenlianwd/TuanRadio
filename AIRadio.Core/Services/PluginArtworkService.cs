using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;
using TuanRadio.Plugins;

namespace AIRadio.Desktop.Services;

/// <summary>
/// 严格原源隔离的插件封面服务：仅当当前曲目来自已启用且已授权 Artwork 能力的音乐插件时，
/// 按曲目原 ID 向该插件请求受 MediaHost 约束的 HTTPS 封面地址并下载（默认禁止自动重定向、
/// 512 KB 上限、48 条有界缓存）；插件会话变更、停用或撤权时自动清理该来源缓存。
/// </summary>
public sealed class PluginArtworkService : IDisposable
{
    internal const int MaxCoverBytes = 512 * 1024;
    internal const int CacheCapacity = 48;
    private const string UserAgent = "TuanRadio/1.7";

    private readonly MusicSourceBroker _broker;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ConcurrentDictionary<string, byte[]> _cache = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public PluginArtworkService(MusicSourceBroker broker, HttpClient? httpClient = null)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(6)
            };
            _ownsHttpClient = true;
        }

        _broker.SessionInvalidated += ClearProvider;
    }

    public async Task<byte[]?> GetArtworkAsync(Track track, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || track is null || track.IsLiveStream || track.IsPodcastEpisode)
            return null;
        if (!MusicSourceBroker.IsPluginTrack(track.SourceId) ||
            ProviderTrackRef.FromSourceId(track.SourceId) is not { } trackRef)
            return null;
        if (!_broker.IsProviderEnabled(trackRef.ProviderId))
            return null;

        var plugin = _broker.Plugins.FirstOrDefault(p =>
            string.Equals(p.Descriptor.Id, trackRef.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (plugin is null || plugin.IsSuspended || !plugin.Granted.HasFlag(Capability.Artwork))
            return null;

        var cacheKey = track.SourceId!;
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        var generation = plugin.Generation;
        var coverUri = await plugin.ArtworkAsync(trackRef.TrackId, cancellationToken).ConfigureAwait(false);
        if (coverUri is null ||
            !coverUri.IsAbsoluteUri ||
            !string.Equals(coverUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!await _broker.MediaUriValidator(ProviderNetworkScope.PublicInternet, coverUri, cancellationToken)
                .ConfigureAwait(false))
            return null;

        var bytes = await DownloadImageBytesAsync(coverUri, cancellationToken).ConfigureAwait(false);
        if (bytes is not { Length: > 0 })
            return null;

        // 下载途中若插件被停用、撤权或换号，不得落缓存也不得回传旧会话素材。
        if (Volatile.Read(ref _disposed) != 0 ||
            plugin.IsSuspended ||
            plugin.Generation != generation ||
            !_broker.IsProviderEnabled(trackRef.ProviderId))
            return null;

        if (_cache.Count >= CacheCapacity)
            _cache.Clear();
        _cache[cacheKey] = bytes;
        return bytes;
    }

    public void ClearProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return;
        var prefix = providerId + ":";
        foreach (var key in _cache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                _cache.TryRemove(key, out _);
        }
    }

    private async Task<byte[]?> DownloadImageBytesAsync(Uri coverUri, CancellationToken cancellationToken)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, coverUri);
            req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await _httpClient
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if ((int)resp.StatusCode is >= 300 and < 400)
                return null;

            var finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri is not null &&
                (!string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(finalUri.IdnHost, coverUri.IdnHost, StringComparison.OrdinalIgnoreCase)))
                return null;

            if (!resp.IsSuccessStatusCode)
                return null;
            if (resp.Content.Headers.ContentLength is > MaxCoverBytes)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxCoverBytes)
                    return null;
                ms.Write(buf, 0, read);
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _broker.SessionInvalidated -= ClearProvider;
        _cache.Clear();
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
