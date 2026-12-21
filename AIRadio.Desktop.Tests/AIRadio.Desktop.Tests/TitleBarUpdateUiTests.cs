using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IconPath = Avalonia.Controls.Shapes.Path;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 标题栏更新入口与更新详情卡片（无头界面，真实主窗口）：常态的尺寸与图标、各状态的文字与图标、
// 外层按钮只展开卡片、下载与重启只走卡片里的明确操作、两处同一份进度。
public sealed class TitleBarUpdateUiTests
{
    [AvaloniaFact]
    public void NormalState_MatchesSiblingButtons_AndClickOpensCardWithOneCheck()
    {
        using var host = TitleBarUpdateTestHost.Create();
        var button = host.UpdateButton;
        var siblings = (StackPanel)button.Parent!;
        var compactButton = siblings.Children.OfType<Button>().ElementAt(1);

        // 外层按钮没有命令：只负责展开卡片
        Assert.Null(button.Command);
        Assert.False(host.Flyout.IsOpen);
        // 常态与相邻的窗口按钮同尺寸，间距不变
        Assert.Equal(compactButton.Bounds.Width, button.Bounds.Width);
        Assert.Equal(compactButton.Bounds.Height, button.Bounds.Height);
        Assert.Equal(30d, button.Bounds.Width);

        var text = host.TitleBarControl<TextBlock>("UpdateButtonText");
        var refresh = host.TitleBarControl<IconPath>("UpdateRefreshIcon");
        var up = host.TitleBarControl<IconPath>("UpdateUpIcon");
        var down = host.TitleBarControl<IconPath>("UpdateDownIcon");
        Assert.False(text.IsVisible);
        Assert.True(refresh.IsVisible);
        Assert.False(up.IsVisible);
        Assert.False(down.IsVisible);
        Assert.DoesNotContain("has-update", button.Classes);
        // 常态与相邻按钮的图标同一个颜色
        var compactIcon = compactButton.GetVisualDescendants().OfType<IconPath>().Single();
        Assert.Equal(compactIcon.Stroke, refresh.Stroke);
        // 动态提示与读屏名称同源
        Assert.Equal("检查更新", ToolTip.GetTip(button));
        Assert.Equal("检查更新", AutomationProperties.GetName(button));

        // 还没检查过：点开卡片顺带手动检查一次
        host.Service.EnqueueCheck(_ => Task.FromResult(UpdateTestHost.UpToDate()));
        host.OpenCardByClicking();
        Assert.Equal(1, host.Service.CheckCalls);

        // 结果是最新：卡片原位给出结论，标题栏不出现提示
        Assert.Equal(UpdateNoticeState.UpToDate, host.Settings.UpdateState);
        Assert.Contains("当前已是最新版本（v1.6.0）", host.Settings.UpdateStatusText);
        Assert.Contains("当前版本 v1.6.0", host.CardTexts);
        Assert.Contains(AppLanguage.Get("S_UpdateTitle"), host.CardTexts);
        Assert.False(text.IsVisible);
        Assert.Equal(string.Empty, host.Settings.UpdateTitleText);
        Assert.True(host.PrimaryButton.IsEffectivelyEnabled);
        Assert.Equal("检查更新", host.PrimaryButton.Content);
    }

    [AvaloniaFact]
    public void Checking_ShowsSpinningIconAndWaitingCard_ReopeningDoesNotRequestAgain()
    {
        using var host = TitleBarUpdateTestHost.Create();
        var reply = new TaskCompletionSource<AppUpdateCheckResult>();
        host.Service.EnqueueCheck(_ => reply.Task);

        host.OpenCardByClicking();
        Assert.Equal(UpdateNoticeState.Checking, host.Settings.UpdateState);
        var refresh = host.TitleBarControl<IconPath>("UpdateRefreshIcon");
        Assert.Contains("spinning", refresh.Classes);
        Assert.Equal("正在检查更新…", ToolTip.GetTip(host.UpdateButton));
        Assert.Contains(AppLanguage.Get("S_UpdateCheckingCard"), host.CardTexts);
        // 原位等结果：此时既不能再发起检查，也没有别的主操作可用
        Assert.False(host.PrimaryButton.IsEffectivelyEnabled);
        Assert.False(host.RecheckButton.IsVisible);

        // 收起再展开：只是接着看这一次的结果
        host.ClickCardButton(host.LaterButton);
        Assert.False(host.Flyout.IsOpen);
        host.OpenCardByClicking();
        Assert.Equal(1, host.Service.CheckCalls);

        reply.SetResult(UpdateTestHost.Installed("1.7.0"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(UpdateNoticeState.UpdateAvailable, host.Settings.UpdateState);
        Assert.DoesNotContain("spinning", refresh.Classes);
        Assert.Equal("更新", host.Settings.UpdateTitleText);
    }

    [AvaloniaFact]
    public void UpdateAvailable_TitleClickOnlyExpands_CardDrivesDownloadAndRestart()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.Service.EnqueueInstalledUpdate("1.7.0");
        host.Notes.Scripts["1.7.0"] = () => Task.FromResult<ReleaseNotes?>(
            new ReleaseNotes(new[] { "简洁模式：新的进度条样式", "多源搜索：并行查询已启用的音源" }));

        var card = host.OpenCardByClicking();
        Assert.Equal(UpdateNoticeState.UpdateAvailable, host.Settings.UpdateState);

        // 标题栏：强调色的「↑」加文字「更新」，不靠颜色单独传达
        var button = host.UpdateButton;
        var text = host.TitleBarControl<TextBlock>("UpdateButtonText");
        var refresh = host.TitleBarControl<IconPath>("UpdateRefreshIcon");
        var up = host.TitleBarControl<IconPath>("UpdateUpIcon");
        var down = host.TitleBarControl<IconPath>("UpdateDownIcon");
        Assert.Contains("has-update", button.Classes);
        Assert.True(text.IsVisible);
        Assert.Equal("更新", text.Text);
        Assert.True(up.IsVisible);
        Assert.False(refresh.IsVisible);
        Assert.False(down.IsVisible);
        Assert.Equal(host.AccentColor, Assert.IsAssignableFrom<ISolidColorBrush>(up.Stroke).Color);
        Assert.Equal(host.AccentColor, Assert.IsAssignableFrom<ISolidColorBrush>(text.Foreground).Color);
        Assert.Equal("发现新版本 v1.7.0，点击查看", ToolTip.GetTip(button));
        Assert.Equal("发现新版本 v1.7.0，点击查看", AutomationProperties.GetName(button));

        // 卡片：当前 → 目标、摘要（只读一次）、主操作是下载
        Assert.Contains("v1.6.0 → v1.7.0", host.CardTexts);
        Assert.Equal(
            "· 简洁模式：新的进度条样式\n· 多源搜索：并行查询已启用的音源",
            host.Settings.UpdateSummaryText);
        Assert.Equal(new[] { "1.7.0" }, host.Notes.Requested);
        Assert.Contains(AppLanguage.Get("S_UpdateFullChangelog"), host.CardTexts);
        Assert.Contains(AppLanguage.Get("S_UpdateLater"), host.CardTexts);
        // 摘要是纯文本：卡片里没有任何图片控件
        Assert.Empty(card.GetVisualDescendants().OfType<Image>());
        var primary = host.PrimaryButton;
        Assert.Equal("下载并更新", primary.Content);
        Assert.True(ReferenceEquals(primary.Command, host.Settings.DownloadUpdateCommand));
        Assert.Equal("1.7.0", primary.CommandParameter);
        Assert.True(host.RecheckButton.IsEffectivelyEnabled);

        // 收起再展开：不重新检查，摘要也不再读第二次
        host.ClickCardButton(host.LaterButton);
        host.OpenCardByClicking();
        Assert.Equal(1, host.Service.CheckCalls);
        Assert.Single(host.Notes.Requested);

        // 下载：只有点卡片里的「下载并更新」才开始
        var downloadReply = new TaskCompletionSource();
        Action<int>? report = null;
        host.Service.OnDownload = (_, progress) =>
        {
            report = progress;
            return downloadReply.Task;
        };
        host.ClickCardButton(host.PrimaryButton);
        Assert.Equal(1, host.Service.DownloadCalls);
        Assert.Equal(0, host.Service.ApplyCalls);
        Assert.Equal(UpdateNoticeState.Downloading, host.Settings.UpdateState);
        Assert.Equal("0%", text.Text);
        Assert.True(down.IsVisible);
        Assert.False(up.IsVisible);
        Assert.Equal(host.AccentColor, Assert.IsAssignableFrom<ISolidColorBrush>(down.Stroke).Color);
        Assert.Equal("正在下载更新 0%", ToolTip.GetTip(button));
        Assert.Equal(0d, host.CardProgressBar.Value);
        Assert.Equal("正在下载 0%", host.PrimaryButton.Content);
        Assert.False(host.PrimaryButton.IsEffectivelyEnabled);
        // 下载中「重新检查」与「稍后再说」同时在，前者禁用
        Assert.True(host.RecheckButton.IsVisible);
        Assert.False(host.RecheckButton.IsEffectivelyEnabled);
        Assert.Contains(AppLanguage.Get("S_UpdateDownloadingHint"), host.CardTexts);

        report!(42);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("42%", text.Text);
        Assert.Equal(42d, host.CardProgressBar.Value);

        // 「稍后再说」只是收起：下载继续，提示保留
        host.ClickCardButton(host.LaterButton);
        Assert.False(host.Flyout.IsOpen);
        report(60);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(UpdateNoticeState.Downloading, host.Settings.UpdateState);
        Assert.Equal("60%", text.Text);
        Assert.Contains("has-update", button.Classes);

        // 设置页同一份进度
        host.ShowSettings();
        var settingsView = host.Window.GetVisualDescendants().OfType<SettingsView>().Single();
        Assert.Equal("正在下载 60%…", settingsView.FindControl<TextBlock>("UpdateActionButtonTextBlock")!.Text);
        Assert.Equal(60d, settingsView.FindControl<ProgressBar>("UpdateDownloadProgressBar")!.Value);
        host.Vm.IsSettingsOpen = false;
        Dispatcher.UIThread.RunJobs();

        // 再展开：接着看同一次下载，没有第二次下载
        host.OpenCardByClicking();
        Assert.Equal(1, host.Service.DownloadCalls);
        Assert.Equal(60d, host.CardProgressBar.Value);

        // 下载完成：标题栏变成「重启更新」，卡片写明重启会中断播放
        downloadReply.SetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(UpdateNoticeState.ReadyToRestart, host.Settings.UpdateState);
        Assert.Equal("重启更新", text.Text);
        Assert.True(refresh.IsVisible);
        Assert.False(down.IsVisible);
        Assert.Equal("更新已下载，点击查看详情", ToolTip.GetTip(button));
        Assert.Contains(AppLanguage.Get("S_UpdateRestartWarning"), host.CardTexts);
        Assert.Equal("立即重启并更新", host.PrimaryButton.Content);
        Assert.True(ReferenceEquals(host.PrimaryButton.Command, host.Settings.RestartToUpdateCommand));
        Assert.False(host.RecheckButton.IsEffectivelyEnabled);

        // 收起后点标题栏：仍然只是展开，不会重启
        host.ClickCardButton(host.LaterButton);
        host.OpenCardByClicking();
        Assert.Equal(0, host.Service.ApplyCalls);

        // 只有点卡片里的主操作才重启
        host.ClickCardButton(host.PrimaryButton);
        Assert.Equal(1, host.Service.ApplyCalls);
        Assert.Equal("1.7.0", host.Service.LastApplied?.LatestVersion);
    }

    [AvaloniaFact]
    public void DownloadFailed_KeepsHintWithReason_AndRetriesFromTheCard()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.Service.EnqueueInstalledUpdate("1.7.0");
        host.Service.OnDownload = (_, _) => throw new HttpRequestException(
            HttpRequestError.HttpProtocolError, "busy", null, HttpStatusCode.ServiceUnavailable);
        host.OpenCardByClicking();
        host.ClickCardButton(host.PrimaryButton);

        Assert.Equal(UpdateNoticeState.DownloadFailed, host.Settings.UpdateState);
        Assert.Contains("has-update", host.UpdateButton.Classes);
        Assert.Equal("更新", host.TitleBarControl<TextBlock>("UpdateButtonText").Text);
        Assert.Equal("更新下载失败，点击查看详情", ToolTip.GetTip(host.UpdateButton));
        Assert.Contains("更新包下载失败：HTTP 503", host.Settings.UpdateStatusText);
        Assert.Equal("重试下载", host.PrimaryButton.Content);
        Assert.True(host.PrimaryButton.IsEffectivelyEnabled);

        host.Service.OnDownload = (_, _) => Task.CompletedTask;
        host.ClickCardButton(host.PrimaryButton);
        Assert.Equal(2, host.Service.DownloadCalls);
        Assert.Equal(UpdateNoticeState.ReadyToRestart, host.Settings.UpdateState);
    }

    [AvaloniaFact]
    public void CheckFailed_TitleClickRetries_AndKeepsTheCardForTheResult()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.Service.EnqueueCheck(_ => throw new HttpRequestException(
            HttpRequestError.HttpProtocolError, "offline", null, HttpStatusCode.Forbidden));

        host.OpenCardByClicking();
        Assert.Equal(UpdateNoticeState.CheckFailed, host.Settings.UpdateState);
        Assert.Contains("检查更新失败：HTTP 403", host.Settings.UpdateStatusText);
        // 没有可用的旧结果：标题栏不出提示，只留图标；提示里说明可以重试
        Assert.False(host.TitleBarControl<TextBlock>("UpdateButtonText").IsVisible);
        Assert.Equal("检查更新失败，点击重试", ToolTip.GetTip(host.UpdateButton));
        Assert.Equal("检查更新", host.PrimaryButton.Content);
        Assert.True(host.PrimaryButton.IsEffectivelyEnabled);

        // 点卡片里的「检查更新」重试：卡片不收起，原位换成结果
        host.Service.EnqueueInstalledUpdate("1.7.0");
        host.ClickCardButton(host.PrimaryButton);
        Assert.Equal(2, host.Service.CheckCalls);
        Assert.True(host.Flyout.IsOpen);
        Assert.Equal(UpdateNoticeState.UpdateAvailable, host.Settings.UpdateState);
        Assert.Equal("更新", host.TitleBarControl<TextBlock>("UpdateButtonText").Text);

        // 收起后再点标题栏：只是展开，不再检查
        host.ClickCardButton(host.LaterButton);
        host.OpenCardByClicking();
        Assert.Equal(2, host.Service.CheckCalls);
    }

    [AvaloniaFact]
    public void PortableBuild_CardOnlyOffersTheReleasePage()
    {
        using var host = TitleBarUpdateTestHost.Create();
        host.Service.EnqueueCheck(_ => Task.FromResult(UpdateTestHost.Portable("1.7.0")));

        host.OpenCardByClicking();
        Assert.Equal(UpdateActionPhase.OpenReleasePage, host.Settings.UpdatePhase);
        Assert.Equal("发现新版本 v1.7.0，点击查看", ToolTip.GetTip(host.UpdateButton));
        Assert.Contains(AppLanguage.Get("S_UpdatePortableHint"), host.CardTexts);
        Assert.Contains("v1.6.0 → v1.7.0", host.CardTexts);
        var primary = host.PrimaryButton;
        Assert.Equal("前往下载页", primary.Content);
        Assert.True(ReferenceEquals(primary.Command, host.Settings.OpenUpdateReleasePageCommand));
        // 没有「下载并更新」这个主操作
        Assert.DoesNotContain(
            host.Card.GetVisualDescendants().OfType<Button>(),
            b => b.IsVisible && ReferenceEquals(b.Command, host.Settings.DownloadUpdateCommand));

        host.ClickCardButton(primary);
        Assert.Equal(
            new[] { "https://github.com/chenlianwd/TuanRadio/releases/tag/v1.7.0" },
            host.Opened);
        Assert.Equal(0, host.Service.DownloadCalls);
        Assert.Equal(0, host.Service.ApplyCalls);
    }
}
