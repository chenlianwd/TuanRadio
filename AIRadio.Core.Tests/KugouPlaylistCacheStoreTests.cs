using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Xunit;

namespace AIRadio.Core.Tests;

public sealed class KugouPlaylistCacheStoreTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("TuanRadio-KgPlCache-");
    private string FilePath => Path.Combine(_dir.FullName, "kugou-playlists-cache.json");

    public void Dispose()
    {
        try { _dir.Delete(recursive: true); } catch { }
    }

    [Fact]
    public async Task SaveAndLoad_PersistsPlaylistsAndTracksAcrossInstances()
    {
        var playlists = new[]
        {
            new KugouPlaylistInfo { Id = "pl-1", Name = "我喜欢", TrackCount = 2 },
            new KugouPlaylistInfo { Id = "pl-2", Name = "夜跑", TrackCount = 1 }
        };
        var tracks = new[]
        {
            new OnlineTrack
            {
                Id = "kugou:HASH1",
                Title = "一直很安静",
                Artist = "阿桑",
                Album = "寂寞在唱歌",
                DurationMs = 249_000,
                Source = "酷狗",
                ProviderMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["album_id"] = "972917",
                    ["album_audio_id"] = "328622",
                    ["hash_128"] = "HASH1"
                }
            }
        };

        using (var writer = new KugouPlaylistCacheStore(FilePath))
        {
            await writer.SavePlaylistsAsync("user-42", playlists);
            await writer.SavePlaylistTracksAsync("user-42", "pl-1", tracks);
        }

        using var reader = new KugouPlaylistCacheStore(FilePath);
        var loadedPlaylists = await reader.LoadPlaylistsAsync("user-42");
        Assert.NotNull(loadedPlaylists);
        Assert.Equal(2, loadedPlaylists.Count);
        Assert.Equal("我喜欢", loadedPlaylists[0].Name);

        var loadedTracks = await reader.LoadPlaylistTracksAsync("user-42", "pl-1");
        Assert.NotNull(loadedTracks);
        var track = Assert.Single(loadedTracks);
        Assert.Equal("kugou:HASH1", track.Id);
        Assert.Equal("一直很安静", track.Title);
        Assert.Equal("972917", track.ProviderMetadata["album_id"]);
        Assert.Equal("328622", track.ProviderMetadata["album_audio_id"]);

        // 不同账号不得读到旧账号歌单缓存
        Assert.Null(await reader.LoadPlaylistsAsync("user-99"));
        Assert.Null(await reader.LoadPlaylistTracksAsync("user-99", "pl-1"));
    }

    [Fact]
    public async Task SavePlaylists_InvalidatesChangedOrClearedTrackCache()
    {
        using var store = new KugouPlaylistCacheStore(FilePath);
        await store.SavePlaylistsAsync("u1", new[]
        {
            new KugouPlaylistInfo { Id = "pl-1", Name = "歌单A", TrackCount = 10 },
            new KugouPlaylistInfo { Id = "pl-2", Name = "歌单B", TrackCount = 5 }
        });
        await store.SavePlaylistTracksAsync("u1", "pl-1", new[] { new OnlineTrack { Id = "kugou:A", Title = "A" } });
        await store.SavePlaylistTracksAsync("u1", "pl-2", new[] { new OnlineTrack { Id = "kugou:B", Title = "B" } });

        // pl-1 曲目数变化时自动失效其曲目缓存，pl-2 保持命中
        await store.SavePlaylistsAsync("u1", new[]
        {
            new KugouPlaylistInfo { Id = "pl-1", Name = "歌单A", TrackCount = 11 },
            new KugouPlaylistInfo { Id = "pl-2", Name = "歌单B", TrackCount = 5 }
        }, clearTrackCache: false);

        Assert.Null(await store.LoadPlaylistTracksAsync("u1", "pl-1"));
        Assert.NotNull(await store.LoadPlaylistTracksAsync("u1", "pl-2"));

        // 手动全量刷新清掉全部曲目缓存
        await store.SavePlaylistsAsync("u1", new[]
        {
            new KugouPlaylistInfo { Id = "pl-2", Name = "歌单B", TrackCount = 5 }
        }, clearTrackCache: true);

        Assert.Null(await store.LoadPlaylistTracksAsync("u1", "pl-2"));
    }

    [Fact]
    public async Task ClearAsync_DeletesDiskFileAndCorruptFileSelfHeals()
    {
        using var store = new KugouPlaylistCacheStore(FilePath);
        await store.SavePlaylistsAsync("u1", new[]
        {
            new KugouPlaylistInfo { Id = "pl-1", Name = "收藏", TrackCount = 1 }
        });
        Assert.True(File.Exists(FilePath));

        await store.ClearAsync();
        Assert.False(File.Exists(FilePath));
        Assert.Null(await store.LoadPlaylistsAsync("u1"));

        await File.WriteAllTextAsync(FilePath, "{corrupt json");
        using var fresh = new KugouPlaylistCacheStore(FilePath);
        Assert.Null(await fresh.LoadPlaylistsAsync("u1"));
    }
}
