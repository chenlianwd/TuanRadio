using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页的后台播放卡片：这台手机的省电限制现在是什么状况、去哪里处理，以及要不要在电台页提醒。
/// </summary>
public sealed partial class SettingsTabView
{
    private readonly Border _playbackCard;
    private readonly TextBlock _playbackStatusText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _playbackHintText = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private Button _batteryOptimizeBtn = null!;
    private Button _autostartBtn = null!;
    private Button _appInfoBtn = null!;
    private Button _noticeBtn = null!;
    private BackgroundPlaybackVerdict _playbackVerdictShown = BackgroundPlaybackVerdict.Unrestricted;

    private Border BuildPlaybackCard()
    {
        _batteryOptimizeBtn = MakeButton(
            () => AppLanguage.T("电池优化白名单", "Battery optimization"),
            () => OpenPlaybackPage(BackgroundPlaybackPage.BatteryOptimizationRequest));
        _autostartBtn = MakeButton(
            () => AppLanguage.T("自启动管理", "Auto-start management"),
            () => OpenPlaybackPage(BackgroundPlaybackPage.Autostart));
        _appInfoBtn = MakeButton(
            () => AppLanguage.T("应用信息", "App info"),
            () => OpenPlaybackPage(BackgroundPlaybackPage.AppDetails));
        _noticeBtn = MakeButton(() => string.Empty, TogglePlaybackNotice);
        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
            Children = { _batteryOptimizeBtn, _autostartBtn, _appInfoBtn, _noticeBtn }
        };
        return WrapCard(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                MakeSectionTitle(() => AppLanguage.T("后台播放与省电", "Background playback and battery")),
                _playbackStatusText,
                actions,
                _playbackHintText,
                MakeNote(() => AppLanguage.T(
                    "电台页只在这台手机确实会被省电设置打断时才提醒；这里随时可以查看和处理。",
                    "The Radio tab only reminds you when this phone's battery settings would actually interrupt playback. You can check and fix things here any time."))
            }
        });
    }

    // 状态行按宿主最近一次对出来的结论写；结论换了，上一次「打不开」的提示就不再留着
    private void RefreshPlayback(AndroidRadioHost host)
    {
        if (host.BackgroundPlaybackVerdict != _playbackVerdictShown)
        {
            _playbackVerdictShown = host.BackgroundPlaybackVerdict;
            _playbackHintText.Text = string.Empty;
        }

        _playbackStatusText.Text = host.BackgroundPlaybackVerdict switch
        {
            BackgroundPlaybackVerdict.PowerSave => AppLanguage.T(
                "省电模式开着，系统会限制后台应用；锁屏一段时间后播放可能被打断。关掉省电模式，或把 TuanRadio 放进电池优化白名单。",
                "Battery saver is on, so the system restricts background apps. Playback may stop after a while with the screen off. Turn battery saver off, or exempt TuanRadio from battery optimization."),
            BackgroundPlaybackVerdict.VendorRestriction => AppLanguage.T(
                "这台手机的系统默认会清理后台应用；锁屏一段时间后播放可能被打断。把 TuanRadio 设为「不受限制」并允许自启动可以避免。",
                "This phone's system clears background apps by default, so playback may stop after a while with the screen off. Set TuanRadio as unrestricted and allow it to auto-start to prevent that."),
            _ => AppLanguage.T(
                "没有发现会打断后台播放的省电限制。",
                "No battery setting was found that would interrupt background playback.")
        };

        // 这家厂商有已知的自启动管理页时才给这个按钮；没被限制就没有提醒可关
        _autostartBtn.IsVisible = host.HasAutostartPage;
        var restricted = host.BackgroundPlaybackVerdict != BackgroundPlaybackVerdict.Unrestricted;
        _noticeBtn.IsVisible = restricted;
        _noticeBtn.Content = !restricted
            ? string.Empty
            : host.SettingsStore.Current.BackgroundPlaybackNoticeDismissed
                ? AppLanguage.T("恢复电台页提醒", "Show reminders on Radio")
                : AppLanguage.T("不再提醒", "Don't remind me");
    }

    private void TogglePlaybackNotice()
    {
        if (_host is not { } host)
            return;
        if (host.SettingsStore.Current.BackgroundPlaybackNoticeDismissed)
            _ = host.RestoreBackgroundPlaybackNoticeAsync();
        else
            _ = host.DismissBackgroundPlaybackNoticeAsync();
    }

    // 哪一页都打不开时把手动路径写出来，免得点了没反应
    private void OpenPlaybackPage(BackgroundPlaybackPage page)
    {
        if (_host is not { } host)
            return;
        _playbackHintText.Text = host.TryOpenBackgroundPlaybackPage(page)
            ? string.Empty
            : AppLanguage.T(
                "打不开这一页。请手动打开系统设置 → 应用 → TuanRadio，在「电池」里改为「不受限制」，再看有没有自启动或后台运行的开关。",
                "Couldn't open that page. Open system Settings → Apps → TuanRadio, set Battery to Unrestricted, and look for an auto-start or background running switch.");
    }

    private void ApplyPlaybackTheme(AndroidThemePalette palette)
    {
        _playbackStatusText.Foreground = palette.BrushTextPrimary;
        _playbackHintText.Foreground = palette.BrushAccent;
        StyleSecondary(_batteryOptimizeBtn, palette);
        StyleSecondary(_autostartBtn, palette);
        StyleSecondary(_appInfoBtn, palette);
        StyleSecondary(_noticeBtn, palette);
    }
}
