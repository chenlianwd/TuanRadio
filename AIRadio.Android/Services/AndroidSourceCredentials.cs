using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

internal enum CredentialSource { OpenSubsonic, Jamendo, SoundCloud }

/// <summary>凭据只经音源本身读写安全存储，界面不回填密钥。读取某一项失败不阻断其他音源。</summary>
internal sealed class AndroidSourceCredentials
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public OpenSubsonicProvider OpenSubsonic { get; }
    public JamendoProvider Jamendo { get; }
    public SoundCloudProvider SoundCloud { get; }
    public Task Ready { get; }

    internal AndroidSourceCredentials(ISecureStorage storage, HttpClient? client = null)
    {
        OpenSubsonic = new(storage, client, requireHttps: true);
        Jamendo = new(client, storage);
        SoundCloud = new(client, storage);
        // AndroidKeyStore 的读写是同步的，避免在主线程上解密。
        Ready = Task.Run(async () =>
        {
            await LoadAsync(OpenSubsonic.LoadAsync);
            await LoadAsync(Jamendo.LoadAsync);
            await LoadAsync(SoundCloud.LoadAsync);
        });
    }

    private static async Task LoadAsync(Func<CancellationToken, Task> load)
    {
        try { await load(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Serilog.Log.Warning("Music credential load failed: {ErrorType}", ex.GetType().Name);
        }
    }

    public bool IsConfigured(CredentialSource source) => source switch
    {
        CredentialSource.OpenSubsonic => OpenSubsonic.IsConfigured,
        CredentialSource.Jamendo => Jamendo.IsConfigured,
        CredentialSource.SoundCloud => SoundCloud.IsConfigured,
        _ => false
    };

    public async Task UpdateAsync(CredentialSource source, bool clear, string server, string id, string secret)
    {
        await Ready.ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                switch (source)
                {
                    case CredentialSource.OpenSubsonic:
                        if (clear) OpenSubsonic.Disconnect();
                        else await OpenSubsonic.ConnectAsync(server, id, secret);
                        break;
                    case CredentialSource.Jamendo:
                        if (clear) Jamendo.ClearClientId();
                        else await Jamendo.SaveClientIdAsync(id);
                        break;
                    case CredentialSource.SoundCloud:
                        if (clear) SoundCloud.ClearCredentials();
                        else await SoundCloud.SaveCredentialsAsync(id, secret);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(source));
                }
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
