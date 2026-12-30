using System;
using System.Collections.Generic;
using System.Linq;

namespace AIRadio.Desktop.Services;

// A view of the current device. Never persist playback URLs or plugin grants here.
internal sealed class MusicLibraryIndex
{
    private readonly HashSet<string> _favorites;
    private readonly LibraryList[] _lists;
    internal LibrarySong[] Songs { get; }
    internal bool IsFavorite(LibrarySong song) => _favorites.Contains(song.Id);
    internal static string[] SearchTerms(string? query) =>
        string.IsNullOrWhiteSpace(query) ? [] : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    internal static bool Matches(string[] terms, string title, string artist, string album, string? version = null)
    {
        foreach (var term in terms)
            if (!title.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !artist.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !album.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                version?.Contains(term, StringComparison.OrdinalIgnoreCase) != true) return false;
        return true;
    }

    internal LibrarySong[] Search(string? query, bool favoritesOnly)
    {
        var terms = SearchTerms(query);
        return Songs.Where(s => (!favoritesOnly || IsFavorite(s)) && Matches(terms, s.Title, s.Artist, s.Album)).ToArray();
    }
    internal static string Artist(LibrarySong song) => song.Artist.Trim().Normalize().ToUpperInvariant();
    internal static (string Artist, string Album) Album(LibrarySong song) =>
        (Artist(song), song.Album.Trim().Normalize().ToUpperInvariant());

    internal MusicLibraryIndex(LibraryBundle data, IEnumerable<LibrarySong> extra)
    {
        _favorites = data.Favorites.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        _lists = data.Lists.Where(l => l.Name is not ("Windows · 曲库" or "Windows · Library")).ToArray();
        Songs = data.Favorites.Concat(data.Lists.SelectMany(l => l.Songs)).Concat(extra)
            .Where(s => s.Valid(false)).DistinctBy(s => s.Id).ToArray();
    }

    internal LibrarySong[] Related(LibrarySong seed)
    {
        var shared = _lists.Where(l => l.Songs.Length <= 250 && l.Songs.Any(s => s.Id == seed.Id))
            .SelectMany(l => l.Songs.DistinctBy(s => s.Id)).GroupBy(s => s.Id)
            .ToDictionary(g => g.Key, g => g.Count());
        var artist = Artist(seed);
        var album = Album(seed);
        int Score(LibrarySong s)
        {
            var sameArtist = artist.Length > 0 && Artist(s) == artist;
            return (sameArtist ? 3 : 0) + (sameArtist && album.Album.Length > 0 && Album(s) == album ? 3 : 0)
                + Math.Min(shared.GetValueOrDefault(s.Id), 3);
        }
        return Songs.Where(s => s.Id != seed.Id &&
                !(Artist(s) == artist && string.Equals(seed.Title.Trim(), s.Title.Trim(), StringComparison.OrdinalIgnoreCase)))
            .Select(s => (Song: s, Score: Score(s))).Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenByDescending(x => IsFavorite(x.Song))
            .Take(30).Select(x => x.Song).ToArray();
    }
}
