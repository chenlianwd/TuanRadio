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
using Serilog;

namespace AIRadio.Desktop.Services.Music;

public interface ILocalLibraryDocumentAccess
{
    IEnumerable<LocalLibraryDocument> Scan(string folder, CancellationToken cancellationToken);
    string? GetIdentity(string document);
    bool Exists(string document, CancellationToken cancellationToken);
}

public sealed record LocalLibraryDocument(string Uri, string Title, string Artist, string Album, long DurationMs);

/// <summary>用户选定文件与文件夹的本地索引。索引只保存路径和媒体标签，不复制音频。</summary>
public sealed class LocalLibraryProvider : IMusicProvider
{
    private const int MaxIndexedFiles = 100_000;
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".flac", ".wav", ".ogg", ".opus", ".m4a", ".wma", ".aac", ".aiff" };
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string _indexFile;
    private readonly ILocalLibraryDocumentAccess? _documentAccess;
    private readonly SemaphoreSlim _changeGate = new(1, 1);
    private LocalLibraryIndex _index = new();
    private IReadOnlyDictionary<string, string> _legacyDocumentIds =
        new Dictionary<string, string>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, LocalLibraryEntry> _entries =
        new Dictionary<string, LocalLibraryEntry>(StringComparer.Ordinal);

    public MusicProviderDescriptor Descriptor { get; } = new(
        "local", "Local Library", ProviderNetworkScope.LocalFileOnly);

    public int TrackCount => Volatile.Read(ref _entries).Count;
    public string? DocumentFolder => Volatile.Read(ref _index).DocumentFolder;
    internal bool HasDocumentAccess => _documentAccess is not null;

    public bool ContainsFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return Volatile.Read(ref _entries).ContainsKey(BuildId(fullPath));
    }

    public LocalLibraryProvider(IAppPaths paths, ILocalLibraryDocumentAccess? documentAccess = null)
        : this((paths ?? throw new ArgumentNullException(nameof(paths))).GetAppDataPath("local-library.json"), documentAccess)
    {
    }

    public LocalLibraryProvider(string indexFile, ILocalLibraryDocumentAccess? documentAccess = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexFile);
        _indexFile = indexFile;
        _documentAccess = documentAccess;
    }

    /// <summary>启动时恢复索引；坏文件按空库处理，避免阻断播放器。</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _changeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_indexFile)) return;
            await using var stream = File.OpenRead(_indexFile);
            var index = await JsonSerializer.DeserializeAsync(
                    stream,
                    MusicCompactJsonContext.Default.LocalLibraryIndex,
                    cancellationToken)
                .ConfigureAwait(false);
            index ??= new LocalLibraryIndex();
            index.Folders ??= new List<string>();
            index.ImportedFiles ??= new List<string>();
            index.Entries ??= new List<LocalLibraryEntry>();
            NormalizeDocumentIds(index.Entries, cancellationToken);
            _index = index;
            Publish(index.Entries);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Local library index could not be loaded");
            _index = new LocalLibraryIndex();
            Publish(_index.Entries);
        }
        finally { _changeGate.Release(); }
    }

    public async Task<int> AddFolderAsync(string folder, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(folder);
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException(fullPath);
        await _changeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = CopyIndex();
            if (!next.Folders.Contains(fullPath, PathComparer))
                next.Folders.Add(fullPath);
            await RescanCoreAsync(next, cancellationToken).ConfigureAwait(false);
            return TrackCount;
        }
        finally { _changeGate.Release(); }
    }

    public async Task<int> AddFilesAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        await _changeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = CopyIndex();
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullPath = Path.GetFullPath(path);
                if (IsAudioFile(fullPath) && File.Exists(fullPath) &&
                    !next.ImportedFiles.Contains(fullPath, PathComparer))
                    next.ImportedFiles.Add(fullPath);
            }
            await RescanCoreAsync(next, cancellationToken).ConfigureAwait(false);
            return TrackCount;
        }
        finally { _changeGate.Release(); }
    }

    public async Task<int> RescanAsync(CancellationToken cancellationToken = default)
    {
        await _changeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RescanCoreAsync(CopyIndex(), cancellationToken).ConfigureAwait(false);
            return TrackCount;
        }
        finally { _changeGate.Release(); }
    }

    public async Task<int> SetDocumentFolderAsync(string? folder, CancellationToken cancellationToken = default)
    {
        if (_documentAccess is null || (folder is not null && !IsContentUri(folder)))
            throw new ArgumentException("A supported local document folder is required.", nameof(folder));

        await _changeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = CopyIndex();
            next.DocumentFolder = folder;
            await RescanCoreAsync(next, cancellationToken).ConfigureAwait(false);
            return TrackCount;
        }
        finally { _changeGate.Release(); }
    }

    private LocalLibraryIndex CopyIndex() => new()
    {
        Folders = new List<string>(_index.Folders),
        ImportedFiles = new List<string>(_index.ImportedFiles),
        DocumentFolder = _index.DocumentFolder,
        Entries = new List<LocalLibraryEntry>(_index.Entries)
    };

    private async Task RescanCoreAsync(LocalLibraryIndex next, CancellationToken cancellationToken)
    {
        var entries = await Task.Run(() =>
        {
            var paths = EnumerateAudioPaths(next, cancellationToken);
            var result = new List<LocalLibraryEntry>(paths.Count);
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(ReadEntry(path));
            }
            if (_documentAccess is not null && next.DocumentFolder is { } folder)
            {
                foreach (var document in _documentAccess.Scan(folder, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.Count == MaxIndexedFiles)
                        break;
                    if (GetDocumentTrackId(document.Uri) is { } id)
                        result.Add(new LocalLibraryEntry(id, document.Uri,
                            document.Title, document.Artist, document.Album, document.DurationMs));
                }
            }
            return result;
        }, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        next.Entries = entries;
        await SaveAsync(next, cancellationToken).ConfigureAwait(false);
        _index = next;
        Publish(entries);
    }

    private List<string> EnumerateAudioPaths(LocalLibraryIndex index, CancellationToken cancellationToken)
    {
        var paths = new HashSet<string>(index.ImportedFiles.Where(File.Exists).Where(IsAudioFile), PathComparer);
        foreach (var root in index.Folders)
        {
            if (!Directory.Exists(root)) continue;
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0 && paths.Count < MaxIndexedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = pending.Pop();
                try
                {
                    foreach (var file in Directory.EnumerateFiles(current))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (IsAudioFile(file)) paths.Add(file);
                        if (paths.Count >= MaxIndexedFiles) break;
                    }
                    foreach (var child in Directory.EnumerateDirectories(current))
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(child);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Debug(ex, "Local library directory skipped: {Directory}", current);
                }
            }
        }
        return paths.Take(MaxIndexedFiles).ToList();
    }

    public static bool IsAudioFile(string path) => AudioExtensions.Contains(Path.GetExtension(path));

    private static bool IsContentUri(string path)
        => Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme == "content" && !string.IsNullOrEmpty(uri.Host);

    private static LocalLibraryEntry ReadEntry(string path)
    {
        var track = Track.FromFile(path);
        return new LocalLibraryEntry(
            BuildId(path),
            path, track.Title, track.Artist, track.Album, track.Duration.TotalMilliseconds)
            { ReplayGain = track.ProviderMetadata.GetValueOrDefault("replaygain_track_gain") };
    }

    private static string BuildId(string path)
        => HashId(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);

    private static string HashId(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private string? GetDocumentTrackId(string uri)
        => IsContentUri(uri) && _documentAccess?.GetIdentity(uri) is { Length: > 0 } identity
            ? HashId(identity)
            : null;

    private void NormalizeDocumentIds(List<LocalLibraryEntry> entries, CancellationToken cancellationToken)
    {
        if (_documentAccess is null)
            return;

        for (var i = 0; i < entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (GetDocumentTrackId(entry.Path) is not { } stableId || entry.Id == stableId)
                continue;

            entries[i] = entry with { Id = stableId };
        }
    }

    private async Task SaveAsync(LocalLibraryIndex index, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_indexFile)!;
        Directory.CreateDirectory(directory);
        var temporary = _indexFile + ".tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(
                        stream,
                        index,
                        MusicCompactJsonContext.Default.LocalLibraryIndex,
                        cancellationToken)
                    .ConfigureAwait(false);
            await AtomicFile.MoveAsync(temporary, _indexFile, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void Publish(IEnumerable<LocalLibraryEntry> entries)
    {
        var published = entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Id) &&
                                               !string.IsNullOrWhiteSpace(entry.Path))
            .GroupBy(entry => entry.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        if (_documentAccess is not null)
        {
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in published.Values)
            {
                if (IsContentUri(entry.Path))
                    aliases[HashId(entry.Path)] = entry.Id;
            }
            Volatile.Write(ref _legacyDocumentIds, aliases);
        }
        Volatile.Write(ref _entries, published);
    }

    public Task<List<OnlineTrack>> SearchAsync(string keyword, int limit, CancellationToken cancellationToken)
        => SearchPageAsync(keyword, 0, limit, cancellationToken);

    public Task<List<OnlineTrack>> SearchPageAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0) return Task.FromResult(new List<OnlineTrack>());
        keyword = keyword.Trim();
        var terms = keyword.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var entries = Volatile.Read(ref _entries);
        var results = new List<OnlineTrack>();
        // Stable title-first paging without sorting or materializing every match.
        var skip = Math.Max(0, offset);
        var secondary = new List<LocalLibraryEntry>();
        var needed = (long)skip + limit;
        foreach (var entry in entries.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                if (skip > 0) skip--;
                else results.Add(ToOnlineTrack(entry));
                if (results.Count == limit) break;
                continue;
            }
            if (secondary.Count >= needed) continue;
            var match = true;
            foreach (var term in terms)
            {
                if (entry.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    entry.Artist.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    entry.Album.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                match = false;
                break;
            }
            if (match) secondary.Add(entry);
        }
        if (results.Count < limit)
            results.AddRange(secondary.Skip(skip).Take(limit - results.Count).Select(ToOnlineTrack));
        return Task.FromResult(results);
    }

    public OnlineTrack? FindTrack(string sourceId)
    {
        var reference = ProviderTrackRef.FromSourceId(sourceId);
        return reference?.ProviderId == Descriptor.Id && FindEntry(reference.TrackId) is { } entry
            ? ToOnlineTrack(entry)
            : null;
    }

    private LocalLibraryEntry? FindEntry(string id)
    {
        var entries = Volatile.Read(ref _entries);
        if (entries.TryGetValue(id, out var entry))
            return entry;
        return Volatile.Read(ref _legacyDocumentIds).TryGetValue(id, out var stableId)
            && entries.TryGetValue(stableId, out entry) ? entry : null;
    }

    private static OnlineTrack ToOnlineTrack(LocalLibraryEntry entry) => new()
    {
        Id = $"local:{entry.Id}", Title = entry.Title, Artist = entry.Artist,
        Album = entry.Album, DurationMs = (long)entry.DurationMs, Source = "Local Library",
        ProviderMetadata = entry.ReplayGain == null ? new(StringComparer.OrdinalIgnoreCase) :
            new(StringComparer.OrdinalIgnoreCase) { ["replaygain_track_gain"] = entry.ReplayGain }
    };

    public async Task<MediaResolutionResult> ResolveAsync(
        ProviderTrackRef track,
        IReadOnlyDictionary<string, string>? providerMetadata,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(track.ProviderId, Descriptor.Id, StringComparison.OrdinalIgnoreCase) ||
            FindEntry(track.TrackId) is not { } entry)
            return MediaResolutionResult.Failed(track.ProviderId, PlaybackFailureKind.NotFound);
        var exists = IsContentUri(entry.Path)
            ? _documentAccess is not null &&
              await Task.Run(() => _documentAccess.Exists(entry.Path, cancellationToken), cancellationToken).ConfigureAwait(false)
            : File.Exists(entry.Path);
        if (!exists)
            return MediaResolutionResult.Failed(track.ProviderId, PlaybackFailureKind.NotFound);
        // 注意：不要对 path 预转义 '#'/'?'——new Uri 对 DOS 形态路径走 legacy 解析，
        // '#' 会被正确转义且 LocalPath 完整往返；预转义反而让 %23 被当作既成转义
        // 破坏往返（LocalLibraryProviderTests.HashInFileName 锚定此行为）
        return MediaResolutionResult.Playable(new ResolvedMedia(
            new ProviderTrackRef(track.ProviderId, entry.Id), new Uri(entry.Path)) { ReplayGain = entry.ReplayGain });
    }

    public sealed class LocalLibraryIndex
    {
        public List<string> Folders { get; set; } = new();
        public List<string> ImportedFiles { get; set; } = new();
        public string? DocumentFolder { get; set; }
        public List<LocalLibraryEntry> Entries { get; set; } = new();
    }

    public sealed record LocalLibraryEntry(
        string Id, string Path, string Title, string Artist, string Album, double DurationMs)
    {
        public string? ReplayGain { get; init; }
    }
}
