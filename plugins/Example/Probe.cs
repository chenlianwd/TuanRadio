using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using System.Net;

namespace TuanRadio.Plugins.Example;

public static class Probe
{
    private const string Address = "https://media.example.invalid/tone.wav";

    public static async Task RunAsync(IMusicChannel channel, Func<IPlaybackEngine> createEngine,
        Action<string> log, CancellationToken token, Func<Task<IMusicChannel>>? rebind = null,
        Action? releaseSession = null)
    {
        var binding = new PluginBinding("plugin.example", "Example", "development", "example",
            "media.example.invalid", Capability.Search | Capability.Resolve | Capability.Account |
                Capability.Playlists, "login.example.invalid");
        var provider = await PluginMusicProvider.ConnectAsync(binding, "development", "example", channel, token);
        using var client = new HttpClient(new FixtureEndpoint());
        MusicSourceBroker CreateBroker(PluginMusicProvider source) => new(source)
        {
            MediaUriValidator = (_, uri, _) => Task.FromResult(uri.AbsoluteUri == Address),
            RedirectGuard = new PlaybackRedirectGuard(client)
        };
        var broker = CreateBroker(provider);
        var challenge = await provider.AccountAsync(Operation.BeginLogin, token);
        var account = await provider.AccountAsync(Operation.PollLogin, token, challenge.Challenge);
        if (account.State != LoginState.SignedIn) throw new InvalidDataException("Demo login");
        var lists = await provider.PlaylistsAsync(null, provider.Generation, token);
        var page = await provider.TracksAsync(lists.Items.Single().Id, null, lists.Generation, token);
        var song = (await broker.SearchAcrossProvidersAsync("tone", 1, binding.ProviderId, token)).Single();
        if (page.Items.Single().Id != song.Id) throw new InvalidDataException("Demo library");
        log("login/library");
        var resolved = await broker.ResolveTrackAsync(song, false, token);
        if (resolved?.Url != Address) throw new InvalidDataException("Unexpected fixture");
        var bytes = await channel.ExchangeAsync("fixture:tone"u8.ToArray(), token);
        if (song.DurationMs != 12000 || bytes.Length != 44 + song.DurationMs * 8 || !bytes.AsSpan(0,4).SequenceEqual("RIFF"u8) ||
            bytes.AsSpan(44).IndexOfAnyExcept((byte)128) < 0) throw new InvalidDataException("Invalid WAV");
        await using var server = new ToneServer(bytes);
        {
            var engine = new FixtureEngine(createEngine(), server.Address);
            var audio = new AudioService(engine, new NullTtsOutput()) { Volume = 0.08f };
            // AudioService owns the engine. Its cleanup thread needs a responsive Android looper.
            await using var lifetime = new AudioLifetime(audio, releaseSession);
            audio.BindMusicSessions(broker);
            int renewals = 0;
            audio.SetTrackUrlResolver(async (_, ct) =>
            {
                var next = await broker.ResolveTrackAsync(song, true, ct);
                if (next == null) return null;
                Interlocked.Increment(ref renewals);
                return new TrackUrlResolution(next.Url, next.Track.ToSourceId()) { PluginGrant = next.Grant };
            });
            async Task WaitFor(Func<bool> condition, string step)
            {
                for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(80, token);
                if (!condition()) throw new TimeoutException(step);
                log($"{step} {engine.GetPositionMs()}ms");
            }

            var track = song.ToTrack(resolved);
            audio.PlayTrack(track);
            await WaitFor(() => audio.IsPlaying && engine.GetPositionMs() >= 600, "playing");
            audio.Pause();
            await WaitFor(() => !audio.IsPlaying, "paused");
            await Task.Delay(500, token);
            long paused = engine.GetPositionMs();
            await Task.Delay(600, token);
            if (Math.Abs(engine.GetPositionMs() - paused) > 200) throw new InvalidOperationException("Pause drift");
            audio.Seek(TimeSpan.FromSeconds(4));
            audio.Play();
            await WaitFor(() => audio.IsPlaying && engine.GetPositionMs() is >= 4250 and < 6500, "seek/resume");
            await WaitFor(() => engine.GetPositionMs() >= 6900, "continued");
            provider.InvalidateSession();
            await WaitFor(() => !audio.IsPlaying, "revoked");
            if (rebind != null)
            {
                channel = await rebind();
                provider = await PluginMusicProvider.ConnectAsync(binding, "development", "example", channel, token);
                broker = CreateBroker(provider);
                audio.BindMusicSessions(broker);
                log("rebound");
            }
            await channel.ExchangeAsync("fixture:expire"u8.ToArray(), token);
            var shortLease = await broker.ResolveTrackAsync(song, true, token)
                ?? throw new InvalidDataException("Missing short lease");
            await Task.Delay(1100, token);
            audio.PlayTrack(song.ToTrack(shortLease));
            await WaitFor(() => renewals == 1 && audio.IsPlaying && engine.GetPositionMs() is >= 400 and < 3000,
                "renewed");
            if (server.Redirects < 2 || server.Transfers < 2) throw new IOException("Missing HTTP playback");
            log($"HTTP redirects={server.Redirects} transfers={server.Transfers}");
            await provider.AccountAsync(Operation.SignOut, token);
            await WaitFor(() => !audio.IsPlaying, "logout");

            // A late resolution must not restart playback after the user has stopped it.
            var pending = new TaskCompletionSource<TrackUrlResolution?>();
            var started = new TaskCompletionSource();
            audio.SetTrackUrlResolver((_, _) => { started.TrySetResult(); return pending.Task; });
            audio.PlayTrack(song.ToTrack(""));
            await started.Task.WaitAsync(token);
            audio.Stop();
            var late = await broker.ResolveTrackAsync(song, true, token)
                ?? throw new InvalidDataException("Missing late lease");
            pending.SetResult(new TrackUrlResolution(late.Url, song.Id) { PluginGrant = late.Grant });
            await Task.Delay(400, token);
            if (audio.IsPlaying || engine.Opens != 2) throw new InvalidOperationException("Late playback");
            log("cancelled");
        }
    }

    private sealed class AudioLifetime(AudioService audio, Action? releaseSession) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            releaseSession?.Invoke();
            return new(Task.Run(audio.Dispose));
        }
    }

    // The transport fixture exists only in the two probe executables. It cannot open plugin-supplied paths.
    private sealed class FixtureEndpoint : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(new HttpResponseMessage(request.RequestUri?.AbsoluteUri == Address
                ? HttpStatusCode.OK : HttpStatusCode.Forbidden));
    }

    private sealed class FixtureEngine(IPlaybackEngine inner, string path) : IPlaybackEngine
    {
        public int Opens;
        public event Action<int>? Playing { add => inner.Playing += value; remove => inner.Playing -= value; }
        public event Action<int>? Paused { add => inner.Paused += value; remove => inner.Paused -= value; }
        public event Action<int>? Stopped { add => inner.Stopped += value; remove => inner.Stopped -= value; }
        public event Action<int>? EncounteredError { add => inner.EncounteredError += value; remove => inner.EncounteredError -= value; }
        public event Action<int>? EndReached { add => inner.EndReached += value; remove => inner.EndReached -= value; }
        public event Action<int,string>? LiveMetadataChanged { add => inner.LiveMetadataChanged += value; remove => inner.LiveMetadataChanged -= value; }
        public event Action<int,TrackMediaInfo>? MediaInfoParsed { add => inner.MediaInfoParsed += value; remove => inner.MediaInfoParsed -= value; }
        public void OpenAndPlay(PlaybackMediaRequest request)
        {
            if (request.Source != Address || request.TrackId != "plugin.example:tone")
                throw new InvalidDataException("Unexpected media");
            Interlocked.Increment(ref Opens);
            // The synthetic server is loopback-only and never part of a shipping player.
            inner.OpenAndPlay(request with { Source = path, IsUrl = true, CollectMediaInfo = true, PluginOrigin = null });
        }
        public void Play() => inner.Play();
        public void Pause() => inner.Pause();
        public void Seek(long positionMs) => inner.Seek(positionMs);
        public void SetRate(float rate) => inner.SetRate(rate);
        public void SetVolume(int value) => inner.SetVolume(Math.Min(value, 8));
        public void Stop() => inner.Stop();
        public long GetPositionMs() => inner.GetPositionMs();
        public void Dispose() => inner.Dispose();
    }
}
