using AIRadio.Android.Platform;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    /// <summary>读系统现在的状态（省电模式、电池优化白名单、厂商）。真实宿主在构造时接上，测试里由用例接。</summary>
    internal Func<BackgroundPlaybackState>? BackgroundPlaybackProbe { get; set; }

    /// <summary>打开引导里的设置页，成不成功回给界面。真实宿主在构造时接上，测试里由用例接。</summary>
    internal Func<BackgroundPlaybackPage, bool>? BackgroundPlaybackOpener { get; set; }

    /// <summary>最近一次对出来的结论。没接探针时一直是「没发现限制」。</summary>
    public BackgroundPlaybackVerdict BackgroundPlaybackVerdict { get; private set; }

    /// <summary>系统报的厂商名，用来决定给不给「自启动管理」这个入口。</summary>
    public string BackgroundPlaybackManufacturer { get; private set; } = string.Empty;

    // 电台页的横幅：被判为会受限、而且提醒没被关掉时才亮
    public bool ShowBackgroundPlaybackBanner
        => BackgroundPlaybackVerdict != BackgroundPlaybackVerdict.Unrestricted
           && !SettingsStore.Current.BackgroundPlaybackNoticeDismissed;

    // 这家厂商有已知的自启动管理页入口时才给这个按钮
    public bool HasAutostartPage => BackgroundPlaybackRules.AutostartComponentsFor(BackgroundPlaybackManufacturer).Count > 0;

    // 启动后、回到前台时各对一次：用户从系统设置页回来，白名单与省电模式的状况会变。
    // 结论没变就不惊动界面
    public void RefreshBackgroundPlaybackState()
    {
        var probe = BackgroundPlaybackProbe;
        if (probe is null || Volatile.Read(ref _disposed) != 0)
            return;

        BackgroundPlaybackState state;
        BackgroundPlaybackVerdict verdict;
        try
        {
            state = probe();
            verdict = BackgroundPlaybackRules.Evaluate(state);
        }
        catch (Exception)
        {
            // 读不到系统状态就维持上一次的结论
            return;
        }

        BackgroundPlaybackManufacturer = state.Manufacturer ?? string.Empty;
        if (verdict == BackgroundPlaybackVerdict)
            return;

        BackgroundPlaybackVerdict = verdict;
        NotifyUpdated();
    }

    // 关掉提醒：这台手机不再为这一项亮横幅，设置页里照样能去看、去处理
    public Task DismissBackgroundPlaybackNoticeAsync() => SetBackgroundPlaybackNoticeDismissedAsync(true);

    public Task RestoreBackgroundPlaybackNoticeAsync() => SetBackgroundPlaybackNoticeDismissedAsync(false);

    private async Task SetBackgroundPlaybackNoticeDismissedAsync(bool dismissed)
    {
        SettingsStore.Current.BackgroundPlaybackNoticeDismissed = dismissed;
        await SettingsStore.SaveAsync().ConfigureAwait(false);
        NotifyUpdated();
    }

    public bool TryOpenBackgroundPlaybackPage(BackgroundPlaybackPage page)
        => BackgroundPlaybackOpener?.Invoke(page) ?? false;
}
