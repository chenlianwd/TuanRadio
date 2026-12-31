using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Tests;

public sealed class LocalLibraryProviderTests
{
    [Fact]
    public async Task SearchPagesKeepTitleMatchesFirstAcrossArtistAndAlbumHits()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            const string folder = "content://documents.example/tree/music";
            var access = new DocumentAccess(new(folder + "/1", "First", "Lake", "Blue", 1000))
            {
                More = [
                    new(folder + "/2", "Lake Two", "A", "Blue", 1000),
                    new(folder + "/3", "Third", "B", "Lake", 1000),
                    new(folder + "/4", "Lake Four", "C", "Blue", 1000)]
            };
            var provider = new LocalLibraryProvider(Path.Combine(dir.FullName, "index.json"), access);
            Assert.Equal(4, await provider.SetDocumentFolderAsync(folder));
            async Task<string[]> Page(int offset) => (await provider.SearchPageAsync("Lake", offset, 2, default))
                .Select(t => t.Title).ToArray();
            Assert.Equal(["Lake Two", "Lake Four"], await Page(0));
            Assert.Equal(["Lake Four", "First"], await Page(1));
            Assert.Equal(["First", "Third"], await Page(2));
            Assert.Empty(await Page(int.MaxValue));
            Assert.Equal("First", Assert.Single(await provider.SearchAsync("Blue\tLake First", 20, default)).Title);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task DocumentFolder_ReloadKeepsIdAndUri_RevocationInvalidatesPlayback()
    {
        var root = Path.Combine(Path.GetTempPath(), "airadio-saf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var indexFile = Path.Combine(root, "index.json");
            const string folder = "content://documents.example/tree/music%3A";
            const string document = folder + "/document/music%3Atrack%23.mp3";
            var access = new DocumentAccess(new LocalLibraryDocument(document, "Night Drive", "Artist", "Album", 1000));
            var provider = new LocalLibraryProvider(indexFile, access);
            Assert.Equal(1, await provider.SetDocumentFolderAsync(folder));
            var track = Assert.Single(await provider.SearchAsync("drive artist", 20, CancellationToken.None));

            var reloaded = new LocalLibraryProvider(indexFile, access);
            await reloaded.LoadAsync();
            Assert.Equal(folder, reloaded.DocumentFolder);
            var restored = Assert.IsType<OnlineTrack>(reloaded.FindTrack(track.Id));
            var broker = new MusicSourceBroker(reloaded);
            Assert.Equal(document, await broker.GetPlayUrlAsync(restored, CancellationToken.None));
            access.Available = false;
            Assert.Null(await broker.GetPlayUrlAsync(restored, CancellationToken.None));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reloaded.SetDocumentFolderAsync(folder + "other"));
            Assert.Equal(folder, reloaded.DocumentFolder);
            Assert.Equal(0, await reloaded.SetDocumentFolderAsync(null));
            Assert.Null(reloaded.FindTrack(track.Id));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DocumentTrack_NeverFallsBackToNetworkEvenWhenDisabled(bool enabled)
    {
        var access = new DocumentAccess(new LocalLibraryDocument("content://documents.example/1", "Private", "", "", 1));
        var local = new LocalLibraryProvider(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json"), access);
        var fast = new Moq.Mock<IMusicProvider>();
        var slow = new Moq.Mock<IMusicProvider>();
        fast.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("fast", "Fast"));
        slow.SetupGet(p => p.Descriptor).Returns(new MusicProviderDescriptor("slow", "Slow", IsSlowSource: true));
        var broker = new MusicSourceBroker(local, fast.Object, slow.Object);
        broker.ConfigureProviders([], enabled ? [] : ["LOCAL"]);
        Assert.Equal(enabled, broker.IsProviderEnabled("local"));
        var track = new OnlineTrack { Id = "local:missing", Title = "Private", Artist = "Artist" };

        Assert.Null(await broker.ResolveTrackAsync(track, false, CancellationToken.None));
        Assert.Null(await broker.ResolveTrackAsync(track, true, CancellationToken.None));
        Assert.Null(await broker.ResolveAlternativeTrackAsync(track, CancellationToken.None));
        Assert.Null(await broker.ResolveSlowAlternativeTrackAsync(track, CancellationToken.None));
        foreach (var provider in new[] { fast, slow })
            provider.Verify(p => p.SearchAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<int>(), Moq.It.IsAny<CancellationToken>()),
                Moq.Times.Never);
    }

    private sealed class DocumentAccess(LocalLibraryDocument document) : ILocalLibraryDocumentAccess
    {
        public bool Available { get; set; } = true;
        public LocalLibraryDocument Document { get; set; } = document;
        public LocalLibraryDocument[] More { get; init; } = [];

        public IEnumerable<LocalLibraryDocument> Scan(string folder, CancellationToken cancellationToken)
            => Available ? [Document, .. More] : throw new UnauthorizedAccessException();

        public string? GetIdentity(string uri)
        {
            var documentPath = new Uri(uri);
            return documentPath.Authority + "/" + documentPath.Segments[^1];
        }

        public bool Exists(string uri, CancellationToken cancellationToken) => Available && uri == Document.Uri;
    }

    [Fact]
    public async Task DocumentTrack_KeepsIdentityAcrossAuthorizationRootsAndMigratesPreviewId()
    {
        var root = Path.Combine(Path.GetTempPath(), "airadio-saf-id-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string parent = "content://documents.example/tree/music%3A";
            const string child = parent + "Jazz";
            const string documentSuffix = "/document/music%3AJazz%2Fsong.mp3";
            var previousUri = parent + documentSuffix;
            var previousId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(previousUri)));
            var indexFile = Path.Combine(root, "index.json");
            await File.WriteAllTextAsync(indexFile, JsonSerializer.Serialize(new LocalLibraryProvider.LocalLibraryIndex
            {
                DocumentFolder = parent,
                Entries = [new(previousId, previousUri, "Song", "", "", 1)]
            }));

            var access = new DocumentAccess(new LocalLibraryDocument(previousUri, "Song", "", "", 1));
            var provider = new LocalLibraryProvider(indexFile, access);
            await provider.LoadAsync();
            var stable = Assert.Single(await provider.SearchAsync("Song", 10, CancellationToken.None));
            Assert.NotEqual($"local:{previousId}", stable.Id);
            Assert.Equal(stable.Id, provider.FindTrack($"local:{previousId}")?.Id);

            var newUri = child + documentSuffix;
            access.Document = access.Document with { Uri = newUri };
            Assert.Equal(1, await provider.SetDocumentFolderAsync(child));
            var reloaded = new LocalLibraryProvider(indexFile, access);
            await reloaded.LoadAsync();
            var sameSong = Assert.IsType<OnlineTrack>(reloaded.FindTrack(stable.Id));
            var broker = new MusicSourceBroker(reloaded);
            Assert.Equal(newUri, await broker.GetPlayUrlAsync(sameSong, CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FolderIndex_SearchResolveReloadAndRescan()
    {
        var root = Path.Combine(Path.GetTempPath(), "airadio-local-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var folder = Path.Combine(root, "music");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "Night Drive.mp3");
            await File.WriteAllBytesAsync(file, [0, 1, 2, 3]);
            var indexFile = Path.Combine(root, "index.json");
            var provider = new LocalLibraryProvider(indexFile);
            Assert.Equal(1, await provider.AddFolderAsync(folder));
            Assert.True(provider.ContainsFile(file));

            var found = Assert.Single(await provider.SearchAsync("Night Drive", 10, CancellationToken.None));
            Assert.StartsWith("local:", found.Id);
            var broker = new MusicSourceBroker(provider);
            var results = await broker.SearchAsync("Night Drive", 10, MusicSearchIntent.Automatic, CancellationToken.None);
            Assert.Equal(found.Id, Assert.Single(results).Id);
            Assert.Equal(file, await broker.GetPlayUrlAsync(found, CancellationToken.None));

            var reloaded = new LocalLibraryProvider(indexFile);
            await reloaded.LoadAsync();
            Assert.Single(await reloaded.SearchAsync("Drive", 10, CancellationToken.None));
            File.Delete(file);
            Assert.Equal(PlaybackFailureKind.NotFound, (await reloaded.ResolveAsync(
                new ProviderTrackRef("local", found.Id["local:".Length..]), null, CancellationToken.None)).Failure);
            Assert.Equal(0, await reloaded.RescanAsync());
            Assert.False(reloaded.ContainsFile(file));
            Assert.Empty(await reloaded.SearchAsync("Drive", 10, CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ImportedFile_IsSearchableWithoutFolderScan()
    {
        var root = Path.Combine(Path.GetTempPath(), "airadio-local-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Quiet Morning.flac");
            await File.WriteAllBytesAsync(file, [0, 1, 2, 3]);
            var provider = new LocalLibraryProvider(Path.Combine(root, "index.json"));
            Assert.Equal(1, await provider.AddFilesAsync([file]));
            Assert.Single(await provider.SearchAsync("Morning", 10, CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // '#' 与字面 '%23' 均为 Windows 合法文件名：.NET 10 的 new Uri(DOS 路径) 走 legacy
    // 解析正确转义，LocalPath 完整往返。审查曾疑此链路丢 Fragment（实为误报），这两个
    // 测试锚定真实行为——未来任何一侧引入"额外转义"都会立即被抓住
    [Fact]
    public async Task HashInFileName_ResolvesToOriginalPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "airadio-local-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var hashFile = Path.Combine(root, "a#b.mp3");
            await File.WriteAllBytesAsync(hashFile, [0, 1, 2, 3]);
            var provider = new LocalLibraryProvider(Path.Combine(root, "index.json"));
            Assert.Equal(1, await provider.AddFilesAsync([hashFile]));

            var found = Assert.Single(await provider.SearchAsync("a#b", 10, CancellationToken.None));
            var broker = new MusicSourceBroker(provider);
            Assert.Equal(hashFile, await broker.GetPlayUrlAsync(found, CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task LiteralPercentSequenceInFileName_ResolvesToOriginalPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "airadio-local-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pctFile = Path.Combine(root, "pct%23file.mp3");
            await File.WriteAllBytesAsync(pctFile, [0, 1, 2, 3]);
            var provider = new LocalLibraryProvider(Path.Combine(root, "index.json"));
            Assert.Equal(1, await provider.AddFilesAsync([pctFile]));

            var found = Assert.Single(await provider.SearchAsync("pct", 10, CancellationToken.None));
            var broker = new MusicSourceBroker(provider);
            Assert.Equal(pctFile, await broker.GetPlayUrlAsync(found, CancellationToken.None));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FailedIndexSave_DoesNotRetainUncommittedFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "airadio-local-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var folder = Path.Combine(root, "music");
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, "Track.mp3"), [0, 1, 2, 3]);
            var indexDirectory = Path.Combine(root, "index-parent");
            await File.WriteAllTextAsync(indexDirectory, "blocking file");
            var provider = new LocalLibraryProvider(Path.Combine(indexDirectory, "index.json"));

            await Assert.ThrowsAsync<IOException>(() => provider.AddFolderAsync(folder));
            File.Delete(indexDirectory);
            Directory.CreateDirectory(indexDirectory);

            Assert.Equal(0, await provider.RescanAsync());
            Assert.Equal(1, await provider.AddFolderAsync(folder));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
