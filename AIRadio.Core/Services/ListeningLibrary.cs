using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

// No FilePath, playback grants, image bytes, credentials or arbitrary metadata on the wire.
internal sealed record LibrarySong(string Id, string Title, string Artist, string Album, long Duration,
    string? AlbumId, string? Attribution, string? License)
{
    internal static LibrarySong? From(Track t, bool portable = false)
    {
        if (t.IsLiveStream || t.IsPodcastEpisode || t.IsPreviewStream || !Allowed(t.SourceId, portable)) return null;
        var info = PlaybackSessionTrack.Capture(t);
        if (info == null) return null;
        return new(info.SourceId, info.Title, info.Artist, info.Album, info.DurationMs,
            info.Metadata.GetValueOrDefault("album_id"), PublicLink(t.AttributionUrl), PublicLink(t.LicenseUrl));
    }

    private static string? PublicLink(string? input) =>
        TrackAttribution.TryNormalizeHttpUrl(input, out var url) && !url.Contains('?') && !url.Contains('#') &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        (uri.Host is "jamendo.com" or "www.jamendo.com" or "creativecommons.org" or "audius.co") ? url : null;

    private static bool Allowed(string? id, bool portable)
    {
        if (id is not { Length: > 2 and <= 512 } || ProviderTrackRef.FromSourceId(id) is not { } r) return false;
        return (r.ProviderId is "jamendo" or "audius" || MusicSourceBroker.IsPluginTrack(id) ||
            (!portable && r.ProviderId is "opensubsonic" or "local")) &&
            r.TrackId.Length > 0 && (r.ProviderId + r.TrackId).All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    internal bool Valid(bool portable) => Allowed(Id, portable) && Title is { Length: <= 512 } &&
        Artist is { Length: <= 512 } && Album is { Length: <= 512 } && Duration is >= 0 and <= 86400000 &&
        (AlbumId == null || AlbumId.Length <= 128 && AlbumId.All(char.IsAsciiLetterOrDigit)) &&
        Attribution == PublicLink(Attribution) && License == PublicLink(License);

    internal OnlineTrack Online()
    {
        var result = new OnlineTrack { Id = Id, Title = Title, Artist = Artist, Album = Album,
            Source = Id.Split(':')[0], DurationMs = Duration };
        if (AlbumId != null) result.ProviderMetadata["album_id"] = AlbumId;
        if (Attribution != null) result.ProviderMetadata[TrackAttribution.UrlKey] = Attribution;
        if (License != null) result.ProviderMetadata[TrackAttribution.LicenseUrlKey] = License;
        return result;
    }

    internal static LibrarySong[] Export(IEnumerable<Track> tracks) =>
        tracks.Select(t => From(t, true)).OfType<LibrarySong>().Where(t => t.Valid(true)).DistinctBy(t => t.Id).ToArray();
}

internal sealed record LibraryList(string Name, LibrarySong[] Songs, bool Generated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ResumeMs = null);
internal sealed class LibraryChangedException : InvalidOperationException;

internal sealed record LibraryHost(string Name, string Bio, string Prompt, string Accent, string Voice, int Pitch, int Rate)
{
    internal static LibraryHost From(CharacterProfile p) => new(p.DisplayName, p.Description, p.PersonalityPrompt,
        p.AccentKey, p.VoiceId, p.TtsConfig?.EdgePitchHz ?? 0, p.TtsConfig?.EdgeRatePct ?? 0);

    internal CharacterProfile Create()
    {
        var id = CustomCharacterStore.CreateNewCustomId();
        return new() { Id = id, IsCustom = true, DisplayName = Name, Description = Bio, PersonalityPrompt = Prompt,
            AccentKey = CustomCharacterStore.NormalizeAccentKey(Accent), VoiceId = Voice,
            TtsConfig = new() { EdgePitchHz = CharacterTtsConfig.ClampEdgePitch(Pitch),
                EdgeRatePct = CharacterTtsConfig.ClampEdgeRate(Rate), ApiKeySlot = CustomCharacterStore.GetTtsApiKeySlot(id) } };
    }
}

internal sealed record LibraryPreferences([property: JsonRequired] bool Speech, [property: JsonRequired] bool RadioFx);
internal sealed record LibraryBundle(int Version, LibrarySong[] Favorites, LibraryList[] Lists, LibraryHost[] Hosts,
    LibraryPreferences? Preferences)
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal static LibraryBundle Empty => new(1, [], [], [], null);
    internal bool IsEmpty => Favorites.Length + Lists.Length + Hosts.Length == 0 && Preferences == null;
    internal void Validate(bool portable = true)
    {
        if (Version != 1 || Favorites is not { Length: <= 5000 } || Lists is not { Length: <= 100 } ||
            Hosts is not { Length: <= 40 } || Lists.Any(l => l == null || string.IsNullOrWhiteSpace(l.Name) ||
                l.Name.Length > 128 || (l.Note != null && (l.Note.Length > 160 || l.Note.Any(char.IsControl))) ||
                l.ResumeMs is < 0 or > 86400000 || l.Songs is not { Length: > 0 and <= 5000 }) ||
            Lists.Sum(l => l.Songs.Length) > 10000 ||
            Favorites.Concat(Lists.SelectMany(l => l.Songs)).Any(t => t == null || !t.Valid(portable)) ||
            Hosts.Any(h => h == null || string.IsNullOrWhiteSpace(h.Name) || h.Name.Length > 40 ||
                h.Bio is not { Length: <= 120 } || h.Prompt is not { Length: <= 4000 } ||
                h.Accent is not { Length: <= 64 } || h.Voice is not { Length: <= 100 } ||
                h.Voice.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')))
            throw new InvalidDataException();
    }

    internal byte[] Encode(bool portable = true)
    {
        Validate(portable);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, ListeningJson.Default.LibraryBundle);
        return bytes.Length <= MaxBytes ? bytes : throw new InvalidDataException();
    }

    internal static LibraryBundle Decode(byte[] bytes, bool portable = true)
    {
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        var data = JsonSerializer.Deserialize(bytes, ListeningJson.Default.LibraryBundle) ?? throw new InvalidDataException();
        data.Validate(portable);
        return data;
    }

    internal LibraryBundle Additions(LibraryBundle existing)
    {
        var ids = existing.Favorites.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var names = existing.Lists.Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hosts = existing.Hosts.Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additions = this with { Favorites = Favorites.Where(t => ids.Add(t.Id)).ToArray(),
            Lists = Lists.Where(l => names.Add(l.Name)).ToArray(), Hosts = Hosts.Where(h => hosts.Add(h.Name)).ToArray(),
            Preferences = Preferences == existing.Preferences ? null : Preferences };
        if (existing.Hosts.Length + additions.Hosts.Length > CustomCharacterStore.MaxCustomCharacters)
            throw new InvalidDataException();
        return additions;
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(LibraryBundle))]
internal sealed partial class ListeningJson : JsonSerializerContext;

internal sealed class ListeningLibrary(IAppPaths paths)
{
    private readonly string _path = paths.GetAppDataPath("listening-library.json");
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal async Task<LibraryList[]> ReadAsync()
    {
        if (!File.Exists(_path)) return [];
        if (new FileInfo(_path).Length > LibraryBundle.MaxBytes) throw new InvalidDataException();
        return LibraryBundle.Decode(await File.ReadAllBytesAsync(_path), false).Lists;
    }

    internal async Task UpdateAsync(Func<LibraryList[], LibraryList[]> change)
    {
        await Gate.WaitAsync();
        try
        {
            var data = LibraryBundle.Empty with { Lists = change(await ReadAsync()) };
            var bytes = data.Encode(false);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(tmp, bytes);
                File.Move(tmp, _path, true);
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }
        finally { Gate.Release(); }
    }

    internal Task RemoveAsync(LibraryList expected) => UpdateAsync(all =>
    {
        var index = Array.FindIndex(all, l => l.Name == expected.Name);
        if (index < 0 || all[index] with { Songs = expected.Songs } != expected || !all[index].Songs.SequenceEqual(expected.Songs))
            throw new LibraryChangedException();
        return [.. all.Take(index), .. all.Skip(index + 1)];
    });

    internal static string Slot(DateTime day, bool evening) =>
        day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + (evening ? " PM" : " AM");

    internal static string BuildDailyNote(DateTime day, bool evening, RadioProgram? program = null)
    {
        var weekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        var baseNote = (weekend, evening) switch
        {
            (false, false) => AppLanguage.T("工作日晨间 · 清爽开场，唤醒节奏", "Weekday morning · Fresh start for the day"),
            (true, false) => AppLanguage.T("周末晨间 · 慢享轻松时光", "Weekend morning · Easy, unhurried start"),
            (false, true) => AppLanguage.T("工作日傍晚 · 放缓脚步，卸下疲惫", "Weekday evening · Unwind after the day"),
            (true, true) => AppLanguage.T("周末夜晚 · 氛围精选，自在收听", "Weekend evening · Laid-back evening picks")
        };
        var moodLabel = program?.Context.Mood?.ToLowerInvariant() switch
        {
            "calm" => AppLanguage.T("舒缓", "Calm"),
            "focus" => AppLanguage.T("专注", "Focus"),
            "energetic" => AppLanguage.T("活力", "Energetic"),
            "sad" => AppLanguage.T("治愈", "Reflective"),
            _ => null
        };
        return moodLabel == null ? baseNote : $"{baseNote} · {moodLabel}";
    }

    internal async Task<LibraryList?> DailyAsync(DateTime day, bool evening, bool refresh,
        Func<DateTime, CancellationToken, Task<RadioProgram>> generate, CancellationToken token)
    {
        var key = Slot(day, evening);
        var old = (await ReadAsync()).FirstOrDefault(l => l.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (old is { Generated: false }) throw new InvalidDataException();
        if (old != null && !refresh) return old;
        var program = await generate(day.Date.AddHours(evening ? 20 : 8), token);
        token.ThrowIfCancellationRequested();
        var songs = program.Tracks.Where(t => t.IsPlayable).Select(t => LibrarySong.From(t.Track))
            .OfType<LibrarySong>().Where(t => t.Valid(false)).DistinctBy(t => t.Id).ToArray();
        if (songs.Length == 0) return null;
        var current = new LibraryList(key, songs, true, BuildDailyNote(day, evening, program));
        await UpdateAsync(all =>
        {
            token.ThrowIfCancellationRequested();
            var latest = all.FirstOrDefault(l => l.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (latest?.Generated != old?.Generated || (latest != null && !latest.Songs.SequenceEqual(old!.Songs)))
                throw new LibraryChangedException();
            var remaining = all.Where(l => l != latest).ToList();
            if (old != null && !old.Songs.SequenceEqual(songs))
                remaining.Insert(0, old with { Name = key + " · " + DateTime.Now.ToString("HHmmssfff") });
            // Only generated programs age out. Manual playlists remain until explicitly removed.
            return new[] { current }.Concat(remaining.Where(l => l.Generated)).Take(28)
                .Concat(remaining.Where(l => !l.Generated)).ToArray();
        });
        return current;
    }

}
