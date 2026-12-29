using System;

namespace TuanRadio.Plugins.Example;

// No external catalogue, requests or credentials. Reserved .invalid URL is for offline contract tests.
public sealed class ExampleSource
{
    public const string Id = "plugin.example";
    // Leave enough audio after the 7s checkpoint for buffered outputs, including VLC dummy.
    private const int DurationSeconds = 12;
    private static readonly Song Demo = new("tone", "TuanRadio Test Tone", "TuanRadio", "Demo", DurationSeconds * 1000);

    // Private test fixture outside the product protocol. No network, path or arbitrary input.
    private static byte[] Tone()
    {
        const int rate = 8000, count = rate * DurationSeconds;
        using var stream = new System.IO.MemoryStream();
        using var writer = new System.IO.BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + count);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate);
        writer.Write((short)1);
        writer.Write((short)8);
        writer.Write("data"u8);
        writer.Write(count);
        for (int i = 0; i < count; ++i)
            writer.Write((byte)(128 + Math.Round(5 * Math.Sin(2 * Math.PI * 440 * i / rate))));
        return stream.ToArray();
    }

    public static byte[] Handle(byte[] data) => new ExampleSource().Exchange(data);

    private AccountInfo _account = new(LoginState.SignedOut);
    private string? _pending;
    private bool _shortLease;

    public byte[] Exchange(byte[] data)
    {
        if (data.AsSpan().SequenceEqual("fixture:tone"u8)) return Tone();
        if (data.AsSpan().SequenceEqual("fixture:expire"u8)) { _shortLease = true; return [1]; }
        var request = MusicProtocol.ReadRequest(data);
        var reply = new Reply(MusicProtocol.Version, request.RequestId, request.Generation, request.Operation, Status.Ok);
        return MusicProtocol.Encode(request.Operation switch
        {
            Operation.Hello => reply with { Provider = Id, Capabilities = Capability.Search | Capability.Resolve |
                Capability.Account | Capability.Playlists },
            Operation.Account => reply with { Account = _account },
            Operation.BeginLogin => reply with { Account = new(LoginState.Waiting,
                Challenge: _pending = Guid.NewGuid().ToString("N"), QrUrl: "https://login.example.invalid/demo") },
            Operation.PollLogin when request.Value == _pending => reply with { Account = FinishLogin(true) },
            Operation.CancelLogin or Operation.SignOut => reply with { Account = FinishLogin(false) },
            Operation.Playlists or Operation.Tracks when _account.State != LoginState.SignedIn =>
                reply with { Status = Status.SignIn },
            Operation.Playlists => reply with { Lists = [new("demo", "Demo")] },
            Operation.Tracks when request.Value == "demo" => reply with { Songs = [Demo] },
            Operation.Search => reply with { Songs = Demo.Title.Contains(request.Value, StringComparison.OrdinalIgnoreCase)
                ? [Demo] : [] },
            Operation.Resolve when request.Value == Demo.Id => reply with
            {
                MediaUrl = "https://media.example.invalid/tone.wav",
                ExpiresAt = NextExpiry(),
                Codec = "WAV",
                BitrateKbps = 64
            },
            Operation.Lyrics when request.Value == Demo.Id => reply with
            {
                Lyrics = "[00:00.00]TuanRadio Test Tone\n[00:04.00]Signal Check",
                TranslatedLyrics = "[00:00.00]测试音\n[00:04.00]信号检查",
                Attribution = "Example Source"
            },
            Operation.Artwork when request.Value == Demo.Id => reply with
            {
                CoverUrl = "https://media.example.invalid/cover.png"
            },
            _ => reply with { Status = Status.Missing }
        });
    }

    private DateTimeOffset NextExpiry()
    {
        var expiry = DateTimeOffset.UtcNow.AddSeconds(_shortLease ? 1 : 90);
        _shortLease = false;
        return expiry;
    }

    private AccountInfo FinishLogin(bool signedIn)
    {
        _pending = null;
        return _account = signedIn
            ? new(LoginState.SignedIn, "Test listener", Session: Guid.NewGuid().ToString("N"))
            : new(LoginState.SignedOut);
    }
}
