using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace TuanRadio.Plugins.Example;

// Runs against two independently signed offline fixtures. The caller supplies trusted pins.
internal static class DualProbe
{
    internal static async Task RunAsync(PluginManager manager, MusicSourceBroker broker,
        VerifiedPlugin first, string pinA, VerifiedPlugin second, string pinB,
        Func<Task> interruptFirst, CancellationToken token, bool secondFirst = false)
    {
        var a = first.Manifest.ProviderId;
        var b = second.Manifest.ProviderId;
        const Capability baseScope = Capability.Search | Capability.Account | Capability.Playlists;
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
        static Track AsTrack(OnlineTrack item) => new()
        {
            SourceId = item.Id,
            Title = item.Title,
            Artist = item.Artist,
            Album = item.Album
        };
        async Task<PluginMusicProvider> Wait(string id, PluginMusicProvider? previous = null)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var found = broker.Plugins.SingleOrDefault(p => p.Descriptor.Id == id);
                if (found != null && found != previous) return found;
                await Task.Delay(50, token);
            }
        }
        async Task<string> Login(PluginMusicProvider provider)
        {
            var prompt = await provider.AccountAsync(Operation.BeginLogin, token);
            var result = prompt;
            for (int attempt = 0; attempt < 4 && result.State is LoginState.Waiting or LoginState.Confirming; attempt++)
                result = await provider.AccountAsync(Operation.PollLogin, token, prompt.Challenge);
            Require(result.State == LoginState.SignedIn && result.Session != null, "Sign in");
            return result.Session!;
        }
        var firstScope = baseScope | (first.Manifest.Requested & (Capability.Lyrics | Capability.Artwork));
        var secondScope = (second.Manifest.MediaHost == "offline.invalid" ? baseScope | Capability.Resolve : baseScope)
            | (second.Manifest.Requested & (Capability.Lyrics | Capability.Artwork));
        // Pairing order decides which plugin is started first; the caller can ask for the second one first
        Require(a != b && (secondFirst
            ? await manager.PairAsync(second, pinB, secondScope) && await manager.PairAsync(first, pinA, firstScope)
            : await manager.PairAsync(first, pinA, firstScope) && await manager.PairAsync(second, pinB, secondScope)), "Pairing");
        var left = await Wait(a);
        var right = await Wait(b);
        var leftDemo = (await left.SearchAsync("demo", 1, token)).Single();
        var rightDemo = (await right.SearchAsync("demo", 1, token)).Single();
        Require(leftDemo.Id != rightDemo.Id, "Track identity");
        var account = await Login(right);
        Require((await left.AccountAsync(Operation.Account, token)).State == LoginState.SignedOut &&
            await Login(left) != account, "Account isolation");
        var generation = right.Generation;
        var page = await right.TracksAsync("demo", null, generation, token);
        Require(page.Items.Count == 50 && page.NextCursor != null, "First page");
        var lyricService = new PluginLyricService(broker);
        if (right.Granted.HasFlag(Capability.Lyrics))
        {
            var demoMeta = page.Items[0].ProviderMetadata;
            Require(demoMeta != null &&
                demoMeta.TryGetValue("version", out var version) && version == "Demo" &&
                demoMeta.TryGetValue("codec", out var codec) && codec == "FLAC" &&
                demoMeta.TryGetValue("bitrate", out var bitrate) && bitrate == "960",
                "Track version and quality metadata");
            var bilingual = await lyricService.GetLyricsAsync(AsTrack(page.Items[0]), token);
            Require(bilingual is { IsInstrumental: false, Lines.Count: >= 2 } &&
                bilingual.Lines[1].Text.Contains('\n'), "Bilingual lyrics");
            var instrumental = await lyricService.GetLyricsAsync(AsTrack(page.Items[1]), token);
            Require(instrumental is { IsInstrumental: true }, "Instrumental lyrics");
        }
        if (right.Granted.HasFlag(Capability.Artwork) && right.IsOfflineCheck)
        {
            using var artworkService = new PluginArtworkService(broker);
            Require(await artworkService.GetArtworkAsync(AsTrack(page.Items[0]), token) == null,
                "Offline artwork must never reach network");
        }
        if (right.IsOfflineCheck)
        {
            async Task Check(int index, PlaybackFailureKind expected)
            {
                var outcome = await broker.ResolveTrackDetailedAsync(page.Items[index], false, token);
                Require(outcome.Track == null && outcome.Failure == expected, "Offline authorization");
            }
            await Check(0, PlaybackFailureKind.OfflineAuthorized);
            await Check(2, PlaybackFailureKind.SubscriptionRequired);
            await Check(7, PlaybackFailureKind.AuthRequired);
            Require(generation != right.Generation, "Session expired");
            await Check(0, PlaybackFailureKind.AuthRequired);
            var next = await Login(right);
            Require(next != account, "Fresh login required");
            account = next;
            generation = right.Generation;
            page = await right.TracksAsync("demo", null, generation, token);
            await Check(7, PlaybackFailureKind.OfflineAuthorized);
        }
        await interruptFirst();
        var recovered = await Wait(a, left);
        Require(left.IsSuspended && (await recovered.AccountAsync(Operation.Account, token)).State ==
            LoginState.SignedOut, "Stale connection");
        Require(await manager.EnableAsync(a, false) && recovered.IsSuspended &&
            broker.Plugins.Single() == right, "Independent disable");
        if (left.Granted.HasFlag(Capability.Lyrics))
            Require(await lyricService.GetLyricsAsync(AsTrack(leftDemo), token) == null,
                "Disabled plugin must not serve lyrics");
        Require(await manager.EnableAsync(a, true), "Enable");
        var enabled = await Wait(a);
        Require(await manager.ForgetAsync(a) && enabled.IsSuspended, "Forget");
        Require(broker.Plugins.Single() == right &&
            (await right.AccountAsync(Operation.Account, token)).Session == account &&
            (await right.TracksAsync("demo", page.NextCursor, generation, token)).Items.Count == 3,
            "Peer session and cursor must survive");
        Require(await manager.ForgetAsync(b) && broker.Plugins.Count == 0, "Cleanup");
        if (right.Granted.HasFlag(Capability.Lyrics))
            Require(await lyricService.GetLyricsAsync(AsTrack(page.Items[0]), token) == null,
                "Forgotten plugin must not serve lyrics");
    }
}
