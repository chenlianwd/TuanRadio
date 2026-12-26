using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

internal enum StationSaveOutcome { Saved, Unreachable, NotHttps, Duplicate, NotFound }

// Detail 是探测到的台名、编码与码率；LooksLikeFile 为真时这个地址更像一个音频文件而不是直播流
internal sealed record StationSaveResult(StationSaveOutcome Outcome, string? Detail, bool LooksLikeFile = false);

public sealed partial class AndroidRadioHost
{
    private readonly SemaphoreSlim _stationFavoritesGate = new(1, 1);
    private readonly Task _stationFavoritesReady;
    private List<RadioStation> _favoriteStations = [];

    /// <summary>启动时在后台读出电台收藏；读完之前查询一律当作没收藏。</summary>
    public Task StationFavoritesReady => _stationFavoritesReady;

    public bool IsFavoriteStation(string? stationUuid)
    {
        lock (_favoriteStations)
            return stationUuid is not null && _favoriteStations.Any(station => station.StationUuid == stationUuid);
    }

    // 最近收藏的排在最前
    public IReadOnlyList<RadioStation> GetFavoriteStations()
    {
        lock (_favoriteStations)
            return _favoriteStations.ToArray();
    }

    // 收藏或取消收藏，返回操作后是否在收藏里。写盘失败只记日志：内存里的状态保留到进程结束
    public async Task<bool> ToggleFavoriteStationAsync(RadioStation station)
    {
        if (string.IsNullOrWhiteSpace(station.StationUuid) || GetAllowedStreamUrl(station.StreamUrl) is not { } allowed)
            return false;

        await _stationFavoritesReady.ConfigureAwait(false);
        await _stationFavoritesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool saved;
            lock (_favoriteStations)
            {
                // 再点一次是取消收藏：同一台只留一条
                var updated = _favoriteStations.Where(favorite => favorite.StationUuid != station.StationUuid).ToList();
                saved = updated.Count == _favoriteStations.Count;
                if (saved)
                    updated.Insert(0, new RadioStation
                    {
                        StationUuid = station.StationUuid,
                        Name = station.Name,
                        StreamUrl = allowed,
                        Tags = station.Tags,
                        Codec = station.Codec,
                        Bitrate = station.Bitrate
                    });
                _favoriteStations = updated;
            }
            await SaveStationFavoritesAsync().ConfigureAwait(false);
            return saved;
        }
        finally
        {
            _stationFavoritesGate.Release();
        }
    }

    // 删除自定义电台。收藏里有它的也一并撤掉，否则收藏列表里留一条放不出来的电台
    public async Task<bool> DeleteCustomStationAsync(string stationUuid, CancellationToken cancellationToken = default)
    {
        if (!await CustomRadio.RemoveStationAsync(stationUuid, cancellationToken).ConfigureAwait(false))
            return false;

        await _stationFavoritesReady.ConfigureAwait(false);
        await _stationFavoritesGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_favoriteStations)
            {
                _favoriteStations = _favoriteStations
                    .Where(favorite => !string.Equals(favorite.StationUuid, stationUuid, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            await SaveStationFavoritesAsync().ConfigureAwait(false);
        }
        finally
        {
            _stationFavoritesGate.Release();
        }
        return true;
    }

    // 添加或修改自定义电台。默认先探测地址能不能连通：连不通时不保存，由界面让用户决定要不要仍然保存。
    // 台名留空时用探测到的台名，再没有就用地址。地址与别的电台相同不算成功
    internal async Task<StationSaveResult> SaveCustomStationAsync(
        string name, string url, string? existingUuid = null, bool skipProbe = false, CancellationToken cancellationToken = default)
    {
        if (GetAllowedStreamUrl(url) is not { } allowed)
            return new(StationSaveOutcome.NotHttps, null);

        // 要修改的那台：编号不变，跳过探测时编码与码率沿用原先记下的
        RadioStation? existing = null;
        IReadOnlyList<RadioStation> saved = [];
        if (existingUuid is { Length: > 0 })
        {
            saved = await CustomRadio.LoadStationsAsync(cancellationToken).ConfigureAwait(false);
            existing = saved.FirstOrDefault(station => string.Equals(station.StationUuid, existingUuid, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
                return new(StationSaveOutcome.NotFound, null);
            if (saved.Any(station => station.StationUuid != existing.StationUuid && SameStreamUrl(station.StreamUrl, allowed)))
                return new(StationSaveOutcome.Duplicate, null);
        }

        string? probedName = null, codec = existing?.Codec, detail = null;
        var looksLikeFile = false;
        var bitrate = existing?.Bitrate ?? 0;
        if (!skipProbe)
        {
            StreamProbeResult probe;
            try
            {
                probe = await StationProbe.ProbeAsync(allowed, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                probe = new StreamProbeResult(false, null, null, null, null, false, ex.Message);
            }
            if (!probe.Success)
                return new(StationSaveOutcome.Unreachable, probe.ErrorMessage);
            probedName = probe.StationName;
            // 探测没报编码与码率时，保留原先记下的
            codec = probe.Codec ?? codec;
            bitrate = probe.BitrateKbps ?? bitrate;
            detail = string.Join(" · ", new[] { probe.StationName, probe.Codec, probe.BitrateKbps is { } kbps ? $"{kbps} kbps" : null }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            looksLikeFile = probe.LooksLikeStaticFile;
        }

        var station = new RadioStation
        {
            StationUuid = existing?.StationUuid ?? RadioStation.CreateCustomUuid(),
            Name = !string.IsNullOrWhiteSpace(name) ? name.Trim() : probedName ?? allowed,
            StreamUrl = allowed,
            Codec = codec ?? string.Empty,
            Bitrate = bitrate
        };
        if (existing is not null)
            return await CustomRadio.UpdateStationAsync(station, cancellationToken).ConfigureAwait(false)
                ? new(StationSaveOutcome.Saved, detail, looksLikeFile)
                : new(StationSaveOutcome.NotFound, null);
        return await CustomRadio.AddStationAsync(station, cancellationToken).ConfigureAwait(false)
            ? new(StationSaveOutcome.Saved, detail, looksLikeFile)
            : new(StationSaveOutcome.Duplicate, null);
    }

    // 与自定义电台存储的去重口径一致：忽略大小写与末尾的斜杠
    private static bool SameStreamUrl(string left, string right)
        => string.Equals(left.Trim().TrimEnd('/'), right.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    // 导入 M3U / M3U8 / PLS 播放列表。只收 HTTPS 地址，与已有电台重复的地址不重复添加。
    // 返回导入的个数和没导入的个数（含非 HTTPS、重复与文件里无效的条目）
    internal async Task<(int Imported, int Skipped)> ImportStationPlaylistAsync(string content, CancellationToken cancellationToken = default)
    {
        var parsed = PlaylistParser.ParseContent(content);
        var https = parsed.Stations
            .Select(station => new RadioStation
            {
                Name = station.Name,
                StreamUrl = GetAllowedStreamUrl(station.StreamUrl) ?? string.Empty,
                Tags = station.Tags,
                Country = station.Country,
                Codec = station.Codec,
                Bitrate = station.Bitrate
            })
            .Where(station => station.StreamUrl.Length > 0)
            .ToList();
        var imported = https.Count == 0 ? 0 : await CustomRadio.AddStationsAsync(https, cancellationToken).ConfigureAwait(false);
        return (imported, parsed.Stations.Count - imported + parsed.SkippedCount);
    }

    // 按流派取电台，只留符合传输策略的地址。没有可用结果时允许重试。
    public async Task<IReadOnlyList<RadioStation>> LoadStationCategoryAsync(string category, CancellationToken cancellationToken = default)
    {
        try
        {
            var stations = await RadioBrowser.GetStationsByCategoryAsync(category, cancellationToken: cancellationToken).ConfigureAwait(false);
            return stations.Where(station => GetAllowedStreamUrl(station.StreamUrl) is not null).Take(30).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            AppendLog($"Radio category load failed: {ex.GetType().Name}");
            return [];
        }
    }

    // 按关键词搜电台，只留 HTTPS 的。接口出错时按没搜到处理
    public async Task<IReadOnlyList<RadioStation>> SearchRadioStationsAsync(string keyword, CancellationToken cancellationToken = default)
    {
        try
        {
            var stations = await RadioBrowser.SearchStationsAsync(keyword, cancellationToken).ConfigureAwait(false);
            return stations.Where(station => GetAllowedStreamUrl(station.StreamUrl) is not null).Take(15).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            AppendLog($"Radio search failed: {ex.GetType().Name}");
            return [];
        }
    }

    private async Task SaveStationFavoritesAsync()
    {
        try
        {
            await AndroidStationFavoritesStore.SaveAsync(Paths, _favoriteStations).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppendLog($"Save station favorites failed: {ex.GetType().Name}");
        }
    }

    private async Task LoadStationFavoritesAsync()
    {
        var loaded = await AndroidStationFavoritesStore.LoadAsync(Paths).ConfigureAwait(false);
        lock (_favoriteStations)
            _favoriteStations = loaded;
    }

    // 直播、播客与自定义电台只允许协议与地址策略放行的取流地址
    private string? GetAllowedStreamUrl(string? url)
    {
        Uri.TryCreate(url, UriKind.Absolute, out var uri);
        var decision = StreamPolicy.Evaluate(uri);
        return decision.IsAllowed ? decision.EffectiveUri?.AbsoluteUri : null;
    }
}
