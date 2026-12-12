using Android.Content;
using Android.Media;
using Android.OS;
using Android.Provider;
using AIRadio.Desktop.Services.Music;
using Document = Android.Provider.DocumentsContract.Document;
using Uri = Android.Net.Uri;

namespace AIRadio.Android.Platform;

internal sealed class AndroidLocalLibraryAccess(Context context) : ILocalLibraryDocumentAccess
{
    private readonly ContentResolver _resolver = context.ContentResolver
        ?? throw new InvalidOperationException("Android content resolver is unavailable.");

    public IEnumerable<LocalLibraryDocument> Scan(string folder, CancellationToken cancellationToken)
    {
        using var tree = Uri.Parse(folder)!;
        if (!DocumentsContract.IsTreeUri(tree) ||
            _resolver.PersistedUriPermissions?.Any(grant => grant.IsReadPermission && grant.Uri?.Equals(tree) == true) != true)
            throw new UnauthorizedAccessException("The local library folder needs to be authorized again.");

        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(DocumentsContract.GetTreeDocumentId(tree)!);
        using var signal = new CancellationSignal();
        using var cancellation = cancellationToken.Register(signal.Cancel);

        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(directory))
                continue;

            using var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, directory)!;
            using var cursor = _resolver.Query(children,
                [Document.ColumnDocumentId, Document.ColumnDisplayName, Document.ColumnMimeType, Document.ColumnFlags],
                null, null, null, signal);
            if (cursor is null)
                throw new IOException("The local library folder could not be read.");

            while (cursor.MoveToNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = cursor.GetString(0);
                var name = cursor.GetString(1);
                var mime = cursor.GetString(2);
                if (string.IsNullOrEmpty(id))
                    continue;
                if (mime == Document.MimeTypeDir)
                {
                    pending.Push(id);
                    continue;
                }
                const int virtualDocumentFlag = 1 << 9;
                if ((cursor.GetInt(3) & virtualDocumentFlag) != 0 || string.IsNullOrWhiteSpace(name) ||
                    (mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true && !LocalLibraryProvider.IsAudioFile(name)))
                    continue;

                using var uri = DocumentsContract.BuildDocumentUriUsingTree(tree, id)!;
                yield return ReadMetadata(uri, name);
            }
        }
    }

    public string? GetIdentity(string document)
    {
        using var uri = Uri.Parse(document);
        if (uri?.Authority is not { Length: > 0 } authority)
            return null;

        try
        {
            // The canonical document URI is only an identity. Playback still uses the authorized tree URI.
            var documentId = DocumentsContract.GetDocumentId(uri);
            if (string.IsNullOrEmpty(documentId))
                return null;
            using var identity = DocumentsContract.BuildDocumentUri(authority, documentId);
            return identity?.ToString();
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            return null;
        }
    }

    public bool Exists(string document, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var uri = Uri.Parse(document);
        if (uri is null || !DocumentsContract.IsDocumentUri(context, uri))
            return false;

        using var signal = new CancellationSignal();
        using var cancellation = cancellationToken.Register(signal.Cancel);
        try
        {
            using var cursor = _resolver.Query(uri, [Document.ColumnDocumentId], null, null, null, signal);
            return cursor?.MoveToFirst() == true;
        }
        catch (global::Android.OS.OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (Java.Lang.RuntimeException)
        {
            return false;
        }
    }

    public byte[]? ReadArtwork(string document)
    {
        using var uri = Uri.Parse(document);
        if (uri is null || !DocumentsContract.IsDocumentUri(context, uri))
            return null;

        try
        {
            using var retriever = new MediaMetadataRetriever();
            retriever.SetDataSource(context, uri);
            var picture = retriever.GetEmbeddedPicture();
            return picture is { Length: > 0 and <= 4 * 1024 * 1024 } ? picture : null;
        }
        catch (Java.Lang.Exception)
        {
            return null;
        }
    }

    private LocalLibraryDocument ReadMetadata(Uri uri, string name)
    {
        var title = Path.GetFileNameWithoutExtension(name);
        var address = uri.ToString()!;
        try
        {
            using var retriever = new MediaMetadataRetriever();
            retriever.SetDataSource(context, uri);
            var tagTitle = retriever.ExtractMetadata(MetadataKey.Title);
            var duration = retriever.ExtractMetadata(MetadataKey.Duration);
            return new LocalLibraryDocument(
                address, string.IsNullOrWhiteSpace(tagTitle) ? title : tagTitle,
                retriever.ExtractMetadata(MetadataKey.Artist) ?? string.Empty,
                retriever.ExtractMetadata(MetadataKey.Album) ?? string.Empty,
                long.TryParse(duration, out var milliseconds) ? Math.Max(0, milliseconds) : 0);
        }
        catch (Java.Lang.Exception)
        {
            return new LocalLibraryDocument(address, title, string.Empty, string.Empty, 0);
        }
    }
}
