using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Contracts;

namespace AIRadio.Desktop.Services.Music;

// Compatibility boundary until the two built-in clients are moved out.
// Both compositions delegate to the same snapshot, validation and lifecycle code.
public partial class MusicSourceBroker
{
    public MusicSourceBroker(HttpClient httpClient, params IMusicSearchService[] extraSources)
        : this(httpClient, accounts: null, extraSources)
    {
    }

    public MusicSourceBroker(HttpClient httpClient, MusicAccountStore? accounts, params IMusicSearchService[] extraSources)
        : this(httpClient, accounts, kugouVerification: null, extraSources)
    {
    }

    /// <summary>与原 MultiSourceMusicService 兼容的默认五源组装（自壳构造函数平移）。</summary>
    public MusicSourceBroker(HttpClient httpClient, MusicAccountStore? accounts,
        KugouVerificationService? kugouVerification, params IMusicSearchService[] extraSources)
        : this(httpClient, accounts, kugouVerification, Array.Empty<IMusicProvider>(), extraSources)
    {
    }

    /// <summary>生产组合根可将本地曲库和用户配置的私有服务器排在在线源前面。</summary>
    public MusicSourceBroker(HttpClient httpClient, MusicAccountStore? accounts,
        KugouVerificationService? kugouVerification, IEnumerable<IMusicProvider> preferredProviders,
        params IMusicSearchService[] extraSources)
        : this(httpClient, accounts, kugouVerification, preferredProviders,
            Array.Empty<IMusicProvider>(), extraSources)
    {
    }

    public MusicSourceBroker(HttpClient httpClient, MusicAccountStore? accounts,
        KugouVerificationService? kugouVerification, IEnumerable<IMusicProvider> preferredProviders,
        IEnumerable<IMusicProvider> supplementalProviders, params IMusicSearchService[] extraSources)
        : this(Compose(preferredProviders,
            new NeteaseMusicService(httpClient, accounts),
            new KugouMusicService(httpClient, accounts, kugouVerification),
            supplementalProviders, extraSources, httpClient))
    {
        SubscribeToAccounts(accounts);
    }

    public static MusicSourceBroker CreateNative(
        MusicAccountStore? accounts, INeteaseApiClient neteaseClient, IKugouApiClient kugouClient,
        KugouVerificationService? kugouVerification = null,
        IEnumerable<IMusicProvider>? preferredProviders = null,
        IEnumerable<IMusicProvider>? supplementalProviders = null,
        StreamTransportPolicy? streamPolicy = null,
        params IMusicSearchService[] extraSources)
    {
        ArgumentNullException.ThrowIfNull(neteaseClient);
        ArgumentNullException.ThrowIfNull(kugouClient);
        var broker = new MusicSourceBroker(Compose(preferredProviders ?? [],
            new NeteaseMusicService(accounts, neteaseClient, streamPolicy),
            new KugouMusicService(kugouClient, accounts, kugouVerification, streamPolicy),
            supplementalProviders ?? [], extraSources, null));
        broker.SubscribeToAccounts(accounts);
        return broker;
    }

    private static IMusicProvider[] Compose(IEnumerable<IMusicProvider> preferred,
        NeteaseMusicService netease, KugouMusicService kugou, IEnumerable<IMusicProvider> supplemental,
        IMusicSearchService[] extras, HttpClient? desktop)
    {
        var providers = new List<IMusicProvider>(preferred)
        {
            MusicSearchServiceAdapter.CreateWithPlaybackHeaderProfile(netease,
                searchBudget: desktop == null ? SourceTimeout : null),
            MusicSearchServiceAdapter.CreateWithPlaybackHeaderProfile(kugou)
        };
        if (desktop != null && Environment.GetEnvironmentVariable("AIRADIO_ENABLE_LEGACY_WEB_SOURCES") == "1")
        {
            providers.Add(MusicSearchServiceAdapter.CreateWithPlaybackHeaderProfile(
                new KuwoMusicService(desktop), isExperimental: true));
            providers.Add(MusicSearchServiceAdapter.CreateWithPlaybackHeaderProfile(
                new MiguMusicService(desktop), isExperimental: true));
        }
        providers.AddRange(supplemental);
        providers.AddRange(extras.Select(source => MusicSearchServiceAdapter.CreateWithPlaybackHeaderProfile(source)));
        return providers.ToArray();
    }

    private void SubscribeToAccounts(MusicAccountStore? accounts)
    {
        if (accounts == null) return;
        accounts.KugouCredentialChanged += (_, _) => InvalidateProvider("kugou");
        accounts.NeteaseCookieChanged += (_, _) => InvalidateProvider("netease");
    }
}
