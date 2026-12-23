using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
#if !TUANRADIO_PUBLIC
using AIRadio.NativeProviders.Common;
using AIRadio.NativeProviders.Contracts;
#endif

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private int _musicSourcesVersion;
    internal AndroidSourceCredentials SourceCredentials { get; }

#if !TUANRADIO_PUBLIC
    private MusicSourceBroker CreateMusicBroker(MusicAccountStore accounts, INeteaseApiClient netease,
        IKugouApiClient kugou, KugouVerificationService? verification, StreamTransportPolicy policy,
        IReadOnlyList<PluginMusicProvider> plugins)
        => MusicSourceBroker.CreateNative(accounts, netease, kugou, verification,
            preferredProviders: [LocalLibrary, SourceCredentials.OpenSubsonic],
            supplementalProviders: [Audius, SourceCredentials.Jamendo, SourceCredentials.SoundCloud, .. plugins],
            streamPolicy: policy);
#else
    private MusicSourceBroker CreateMusicBroker(IReadOnlyList<PluginMusicProvider> plugins)
        => new([LocalLibrary, SourceCredentials.OpenSubsonic, Audius, SourceCredentials.Jamendo,
            SourceCredentials.SoundCloud, .. plugins]);
#endif

    // 撤销凭据后，队列里的旧直链也必须经过音源重新解析。
    private bool IsPlayableSource(string id) => MusicBroker.IsProviderEnabled(id) &&
        (id.ToLowerInvariant() switch
        {
            "opensubsonic" => SourceCredentials.OpenSubsonic.IsConfigured,
            "jamendo" => SourceCredentials.Jamendo.IsConfigured,
            "soundcloud" => SourceCredentials.SoundCloud.IsConfigured,
            _ => true
        });

    internal async Task UpdateSourceCredentialsAsync(
        CredentialSource source, bool clear, string server = "", string id = "", string secret = "")
    {
        await SourceCredentials.UpdateAsync(source, clear, server, id, secret).ConfigureAwait(false);
        Interlocked.Increment(ref _musicSourcesVersion);
        NotifyUpdated();
    }

    public int MusicSourcesVersion => Volatile.Read(ref _musicSourcesVersion);
    public bool LocalMusicEnabled => MusicBroker.IsProviderEnabled(LocalLibrary.Descriptor.Id);
    public bool IsMusicSourceAvailable(string id) => IsPlayableSource(id);

    public MusicSourcePolicy SourcePolicy
        => SettingsStore.Current.MusicSourcePolicy switch
        {
            "stability" => MusicSourcePolicy.Stability,
            "quality" => MusicSourcePolicy.Quality,
            _ => MusicSourcePolicy.Coverage
        };

    // 当前顺序里的音源与启停，设置页照这个渲染：排过的在前面，没排过的按默认顺序跟在后面
    public IReadOnlyList<(MusicProviderDescriptor Descriptor, bool Enabled)> GetMusicSources()
    {
        var disabled = SettingsStore.Current.DisabledMusicSources;
        return MusicBroker.GetProviderDescriptors()
            .Select((descriptor, index) => (descriptor, index))
            .OrderBy(item => RankOf(item.descriptor.Id))
            .ThenBy(item => item.index)
            .Select(item => (item.descriptor, Enabled: !disabled.Contains(item.descriptor.Id, StringComparer.OrdinalIgnoreCase)))
            .ToList();
    }

    // 关不掉最后一个启用的音源，否则搜歌全瘫；关不掉时返回一句说明，改成了返回 null
    public async Task<string?> SetMusicSourceEnabledAsync(string id, bool enabled)
    {
        var sources = GetMusicSources();
        if (!enabled && sources.All(item => !item.Enabled || string.Equals(item.Descriptor.Id, id, StringComparison.OrdinalIgnoreCase)))
            return AppLanguage.T("至少需要保留一个启用的音源。", "At least one music source must stay on.");

        var disabled = SettingsStore.Current.DisabledMusicSources;
        disabled.RemoveAll(saved => string.Equals(saved, id, StringComparison.OrdinalIgnoreCase));
        if (!enabled)
            disabled.Add(id);
        await ApplyMusicSourcesAsync().ConfigureAwait(false);
        return null;
    }

    // 把一个音源往前（-1）或往后（+1）挪一位
    public async Task MoveMusicSourceAsync(string id, int direction)
    {
        var order = GetMusicSources().Select(item => item.Descriptor.Id).ToList();
        var index = order.FindIndex(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
        var target = index + direction;
        if (index < 0 || target < 0 || target >= order.Count)
            return;

        (order[index], order[target]) = (order[target], order[index]);
        SettingsStore.Current.MusicSourceOrder = LegacyMusicData.MergeOrder(SettingsStore.Current.MusicSourceOrder, order).ToList();
        await ApplyMusicSourcesAsync().ConfigureAwait(false);
    }

    // 把一个音源直接移动到目标序号（供拖拽排序使用）
    public async Task MoveMusicSourceToIndexAsync(string id, int targetIndex)
    {
        var order = GetMusicSources().Select(item => item.Descriptor.Id).ToList();
        var index = order.FindIndex(item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || order.Count == 0)
            return;
        var clamped = Math.Clamp(targetIndex, 0, order.Count - 1);
        if (clamped == index)
            return;

        var item = order[index];
        order.RemoveAt(index);
        order.Insert(clamped, item);
        SettingsStore.Current.MusicSourceOrder = LegacyMusicData.MergeOrder(SettingsStore.Current.MusicSourceOrder, order).ToList();
        await ApplyMusicSourcesAsync().ConfigureAwait(false);
    }

    public async Task SetMusicSourcePolicyAsync(MusicSourcePolicy policy)
    {
        SettingsStore.Current.MusicSourcePolicy = policy switch
        {
            MusicSourcePolicy.Stability => "stability",
            MusicSourcePolicy.Quality => "quality",
            _ => "coverage"
        };
        await ApplyMusicSourcesAsync().ConfigureAwait(false);
    }

    // 改完先让聚合层按新设置生效（顺序、启停与全局策略），再落盘、通知界面
    private async Task ApplyMusicSourcesAsync()
    {
        ApplyMusicSources();
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        SettingsUpdated?.Invoke();
        NotifyUpdated();
    }

    private void ApplyMusicSources()
    {
        SettingsStore.Current.MusicSourceOrder ??= [];
        SettingsStore.Current.DisabledMusicSources ??= [];
        var sources = GetMusicSources();
        MusicBroker.ConfigureProviders(
            sources.Select(item => item.Descriptor.Id).ToArray(),
            sources.Where(item => !item.Enabled).Select(item => item.Descriptor.Id).ToArray());
        MusicBroker.SourcePolicy = SourcePolicy;
        Interlocked.Increment(ref _musicSourcesVersion);
    }

#if !TUANRADIO_PUBLIC
    private static readonly string[] DefaultMusicSourceOrder = ["kugou", "netease"];
#endif

    private int RankOf(string id)
    {
        var order = SettingsStore.Current.MusicSourceOrder;
        if (order.Count > 0)
        {
            var savedIndex = order.FindIndex(saved => string.Equals(saved, id, StringComparison.OrdinalIgnoreCase));
            return savedIndex < 0 ? int.MaxValue : savedIndex;
        }

#if TUANRADIO_PUBLIC
        return int.MaxValue;
#else
        // 兼容测试仍保留旧版排序。
        var defaultIndex = Array.FindIndex(
            DefaultMusicSourceOrder,
            item => string.Equals(item, id, StringComparison.OrdinalIgnoreCase));
        return defaultIndex < 0 ? int.MaxValue : defaultIndex;
#endif
    }
}
