using AIRadio.Desktop.Services.Music;

namespace TuanRadio.Plugins.Example;

// Runs against two independently signed offline fixtures. The caller supplies trusted pins.
internal static class DualProbe
{
    internal static async Task RunAsync(PluginManager manager, MusicSourceBroker broker,
        VerifiedPlugin first, string pinA, VerifiedPlugin second, string pinB,
        Func<Task> interruptFirst, CancellationToken token)
    {
        var a = first.Manifest.ProviderId;
        var b = second.Manifest.ProviderId;
        const Capability scope = Capability.Search | Capability.Account | Capability.Playlists;
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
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
            var result = await provider.AccountAsync(Operation.PollLogin, token, prompt.Challenge);
            Require(result.State == LoginState.SignedIn && result.Session != null, "Sign in");
            return result.Session!;
        }
        Require(a != b && await manager.PairAsync(first, pinA, scope) &&
            await manager.PairAsync(second, pinB, scope), "Pairing");
        var left = await Wait(a);
        var right = await Wait(b);
        Require((await left.SearchAsync("demo", 1, token)).Single().Id !=
            (await right.SearchAsync("demo", 1, token)).Single().Id, "Track identity");
        var account = await Login(right);
        Require((await left.AccountAsync(Operation.Account, token)).State == LoginState.SignedOut &&
            await Login(left) != account, "Account isolation");
        var generation = right.Generation;
        var page = await right.TracksAsync("demo", null, generation, token);
        Require(page.Items.Count == 50 && page.NextCursor != null, "First page");
        await interruptFirst();
        var recovered = await Wait(a, left);
        Require(left.IsSuspended && (await recovered.AccountAsync(Operation.Account, token)).State ==
            LoginState.SignedOut, "Stale connection");
        Require(await manager.EnableAsync(a, false) && recovered.IsSuspended &&
            broker.Plugins.Single() == right, "Independent disable");
        Require(await manager.EnableAsync(a, true), "Enable");
        var enabled = await Wait(a);
        Require(await manager.ForgetAsync(a) && enabled.IsSuspended, "Forget");
        Require(broker.Plugins.Single() == right &&
            (await right.AccountAsync(Operation.Account, token)).Session == account &&
            (await right.TracksAsync("demo", page.NextCursor, generation, token)).Items.Count == 3,
            "Peer session and cursor must survive");
        Require(await manager.ForgetAsync(b) && broker.Plugins.Count == 0, "Cleanup");
    }
}
