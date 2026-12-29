using System;
using System.Globalization;
using System.Linq;

namespace TuanRadio.Plugins.Example;

// Canned answers for the dual-plugin acceptance probe (「两个离线插件联合验收」 in plugins/README.md).
// The same program is packed twice under different identities; the host grants Resolve only to the copy declared
// with media host offline.invalid, which then also plays the scripted sign-in expiry. No catalogue, requests or credentials.
public sealed class DualFixtureSource(string role)
{
    public const string FirstId = "plugin.example.first";
    public const string SecondId = "plugin.example.second";
    // The reserved marker the host turns into "offline authorization passed"; never a real media address
    private const string GrantPrefix = "https://offline.invalid/grant/";
    private const int TrackCount = 53;

    public string Id { get; } = role == "first" ? FirstId : SecondId;

    // 53 tracks: the first page holds 50, the cursor brings the remaining 3
    private static Song Track(int index) => new($"sample-{index + 1:00}", $"Dual Demo {index + 1:00}", "TuanRadio",
        "Demo", 180_000 + index * 1000, Version: "Demo", Codec: "FLAC", BitrateKbps: 960);

    private static int IndexOf(string? id) => id is { Length: 9 } && id.StartsWith("sample-", StringComparison.Ordinal) &&
        int.TryParse(id.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= TrackCount
            ? n - 1 : -1;

    private AccountInfo _account = new(LoginState.SignedOut);
    private string? _pending;
    private bool _confirming;
    // Each plugin instance expires the session the first time track 08 is resolved; the same track works after a fresh login
    private bool _expireOnce = true;

    public byte[] Exchange(byte[] data)
    {
        var request = MusicProtocol.ReadRequest(data);
        var reply = new Reply(MusicProtocol.Version, request.RequestId, request.Generation, request.Operation, Status.Ok);
        var signedIn = _account.State == LoginState.SignedIn;
        var index = IndexOf(request.Value);
        return MusicProtocol.Encode(request.Operation switch
        {
            Operation.Hello => reply with { Provider = Id, Capabilities = Capability.Search | Capability.Resolve |
                Capability.Account | Capability.Playlists | Capability.Lyrics | Capability.Artwork },
            Operation.Account => reply with { Account = _account },
            Operation.BeginLogin => reply with { Account = BeginLogin() },
            Operation.PollLogin when request.Value == _pending => reply with { Account = PollLogin() },
            Operation.CancelLogin or Operation.SignOut => reply with { Account = SignOut() },
            Operation.Search => reply with { Songs = request.Value.Contains("demo", StringComparison.OrdinalIgnoreCase) ? [Track(0)] : [] },
            Operation.Playlists => !signedIn ? reply with { Status = Status.SignIn }
                : reply with { Lists = [new("demo", "Demo"), new("empty", "Empty")] },
            Operation.Tracks when request.Value == "demo" && request.Cursor is null or "page2" => !signedIn
                ? reply with { Status = Status.SignIn }
                : reply with { Songs = (request.Cursor is null ? Enumerable.Range(0, 50) : Enumerable.Range(50, TrackCount - 50))
                    .Select(Track).ToArray(), NextCursor = request.Cursor is null ? "page2" : null },
            Operation.Resolve => Resolve(index, reply),
            Operation.Lyrics when index >= 0 => index == 1
                ? reply with { IsInstrumental = true }
                : reply with
                {
                    Lyrics = $"[00:00.00]Dual demo line {index + 1}\n[00:04.00]Second line",
                    TranslatedLyrics = $"[00:00.00]联合样例第 {index + 1} 行\n[00:04.00]第二行",
                    Attribution = "TuanRadio Example"
                },
            Operation.Artwork when index >= 0 => reply with { CoverUrl = $"https://offline.invalid/artwork/{request.Value}.png" },
            _ => reply with { Status = Status.Missing }
        });
    }

    // Tracks 02–09 stand for the reasons a platform can refuse a stream; every other track is granted
    private Reply Resolve(int index, Reply reply) => index switch
    {
        < 0 => reply with { Status = Status.Missing },
        7 when _account.State == LoginState.SignedIn && _expireOnce => Expire(reply),
        _ when _account.State != LoginState.SignedIn => reply with { Status = Status.SignIn },
        1 => reply with { Status = Status.Preview },
        2 => reply with { Status = Status.Subscription },
        3 => reply with { Status = Status.Purchase },
        4 => reply with { Status = Status.Region },
        5 => reply with { Status = Status.Verification },
        6 => reply with { Status = Status.Unavailable },
        8 => reply with { Status = Status.Missing },
        _ => reply with { MediaUrl = GrantPrefix + Guid.NewGuid().ToString("N"), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10) }
    };

    private Reply Expire(Reply reply)
    {
        _expireOnce = false;
        _account = _account with { State = LoginState.Expired, Session = null };
        return reply with { Status = Status.SignIn };
    }

    private AccountInfo BeginLogin()
    {
        _pending = Guid.NewGuid().ToString("N");
        _confirming = false;
        return _account = new(LoginState.Waiting, Challenge: _pending, QrUrl: "https://login.example.invalid/" + _pending);
    }

    // The first poll stands for the scan, the second for the confirmation
    private AccountInfo PollLogin()
    {
        if (!_confirming)
        {
            _confirming = true;
            return _account = _account with { State = LoginState.Confirming };
        }
        return _account = new(LoginState.SignedIn, "Dual listener", Session: Guid.NewGuid().ToString("N"));
    }

    private AccountInfo SignOut()
    {
        _pending = null;
        return _account = new(LoginState.SignedOut);
    }
}
