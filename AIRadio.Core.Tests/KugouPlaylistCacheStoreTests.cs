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
        var loadedPlaylists = (await reader.LoadPlaylistsAsync("user-42"))?.Items;
        Assert.NotNull(loadedPlaylists);
        Assert.Equal(2, loadedPlaylists.Count);
        Assert.Equal("我喜欢", loadedPlaylists[0].Name);

        var loadedTracks = (await reader.LoadPlaylistTracksAsync("user-42", "pl-1"))?.Items;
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

    // 清单和每个歌单的曲目各自记着存下的时间：存别的歌单的曲目，不会让清单看起来变新了
    [Fact]
    public async Task Entries_RememberWhenEachPartWasSaved()
    {
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        using var store = new KugouPlaylistCacheStore(FilePath, () => now);
        await store.SavePlaylistsAsync("u1", [new KugouPlaylistInfo { Id = "pl-1", Name = "歌单A", TrackCount = 1 }]);

        now = now.AddHours(1);
        await store.SavePlaylistTracksAsync("u1", "pl-1", [new OnlineTrack { Id = "kugou:A", Title = "A" }]);

        now = now.AddHours(2);
        var playlists = await store.LoadPlaylistsAsync("u1") ?? throw new InvalidOperationException("清单没读出来");
        var tracks = await store.LoadPlaylistTracksAsync("u1", "pl-1") ?? throw new InvalidOperationException("曲目没读出来");

        Assert.Equal("歌单A", Assert.Single(playlists.Items).Name);
        Assert.Equal(TimeSpan.FromHours(3), playlists.Age);
        Assert.Equal("A", Assert.Single(tracks.Items).Title);
        Assert.Equal(TimeSpan.FromHours(2), tracks.Age);
    }

    [Fact]
    public async Task HashOnlyCache_MarksOnlyTracksStaleAndKeepsBothEntriesAfterRefresh()
    {
        await File.WriteAllTextAsync(FilePath, """
            {"version":1,"userId":"u1","playlistsUpdatedUtc":"2026-12-20T00:00:00Z",
             "playlists":[{"id":"p","name":"收藏","trackCount":2}],
             "playlistTracksUpdatedUtc":{"p":"2026-12-20T00:00:00Z"},
             "playlistTracks":{"p":[{"id":"kugou:A","title":"A"}]}}
            """);
        using (var store = new KugouPlaylistCacheStore(FilePath))
        {
            Assert.NotNull((await store.LoadPlaylistsAsync("u1"))?.Age);
            var old = (await store.LoadPlaylistTracksAsync("u1", "p"))!.Value;
            Assert.Null(old.Age);
            Assert.Single(old.Items);
            await store.SavePlaylistTracksAsync("u1", "p",
            [
                new OnlineTrack { Id = "kugou:A", Title = "A", ProviderMetadata = new() { ["album_audio_id"] = "11" } },
                new OnlineTrack { Id = "kugou:A", Title = "A", ProviderMetadata = new() { ["album_audio_id"] = "22" } }
            ]);
        }

        using var reopened = new KugouPlaylistCacheStore(FilePath);
        var fresh = (await reopened.LoadPlaylistTracksAsync("u1", "p"))!.Value;
        Assert.NotNull(fresh.Age);
        Assert.Equal(new[] { "11", "22" }, fresh.Items.Select(t => t.ProviderMetadata!["album_audio_id"]));
    }

    // 这两个时间字段出现之前写下的缓存文件：照旧读得出来，只是不知道放了多久
    [Fact]
    public async Task AFileSavedBeforeEntriesKeptTimes_LoadsWithoutAnAge()
    {
        await File.WriteAllTextAsync(FilePath,
            """{"version":1,"userId":"u1","updatedAtUtc":"2026-12-01T00:00:00+00:00","playlists":[{"id":"pl-1","name":"收藏","trackCount":1}],"playlistTracks":{"pl-1":[{"id":"kugou:A","title":"A","artist":"","album":"","durationMs":0,"source":""}]}}""");
        using var store = new KugouPlaylistCacheStore(FilePath);

        var playlists = await store.LoadPlaylistsAsync("u1") ?? throw new InvalidOperationException("清单没读出来");
        var tracks = await store.LoadPlaylistTracksAsync("u1", "pl-1") ?? throw new InvalidOperationException("曲目没读出来");

        Assert.Equal("收藏", Assert.Single(playlists.Items).Name);
        Assert.Null(playlists.UpdatedAtUtc);
        Assert.Null(playlists.Age);
        Assert.Equal("A", Assert.Single(tracks.Items).Title);
        Assert.Null(tracks.UpdatedAtUtc);
        Assert.Null(tracks.Age);
    }
}
