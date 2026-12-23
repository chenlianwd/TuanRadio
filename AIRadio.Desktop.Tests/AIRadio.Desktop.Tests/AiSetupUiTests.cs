using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 「免费开启 AI DJ」向导的界面接线：AI 服务页顶部卡片的显隐、服务商芯片上的「免费」角标、
// 状态栏引导横幅。弹层保持隐藏时断言的是绑定求值结果（同 SettingsNavTests 手法）；
// 角标测试需要物化芯片容器，故挂 Fluent 主题并真实布局（同 SettingsExpanderStretchTests 手法）。
public class AiSetupUiTests
{
    [AvaloniaFact]
    public async Task AiSetupCard_SitsAtTopOfAiPage_AndFollowsConfigurationState()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var page = view.FindControl<StackPanel>("PageAi")
                ?? throw new InvalidOperationException("PageAi not found");
            var card = view.FindControl<Border>("AiSetupCard")
                ?? throw new InvalidOperationException("AiSetupCard not found");

            // 向导卡片是 AI 服务页的第一个子元素（页面顶部，服务商预设之上）
            Assert.Same(card, page.Children[0]);
            Assert.True(vm.SettingsVM.IsAiConfigured);
            Assert.False(card.IsVisible);

            await vm.SettingsVM.LoadAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(card.IsVisible);
            // 空闲态只露出两个入口（云端、本机），两条路线的进行中面板都不显示。
            // 本机入口依赖宿主接线的本地部署服务：没接线时不出现
            Assert.True(vm.SettingsVM.IsCloudSetupIdle);
            Assert.True(vm.SettingsVM.IsAiSetupIdle);
            Assert.True(view.FindControl<StackPanel>("AiSetupEntryRow")!.IsVisible);
            Assert.False(view.FindControl<Button>("LocalSetupStartButton")!.IsVisible);
            var panel = view.FindControl<StackPanel>("CloudSetupPanel")
                ?? throw new InvalidOperationException("CloudSetupPanel not found");
            Assert.False(panel.IsVisible);
            Assert.False(view.FindControl<StackPanel>("LocalSetupPanel")!.IsVisible);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public async Task AiSetupCard_EnterWaiting_ShowsPastePanel_ThenHidesAfterEnabled()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var card = view.FindControl<Border>("AiSetupCard")!;
            var panel = view.FindControl<StackPanel>("CloudSetupPanel")!;
            var readClipboard = view.FindControl<Button>("CloudSetupReadClipboardButton")
                                ?? throw new InvalidOperationException("CloudSetupReadClipboardButton not found");

            // 主窗口内部创建的设置页默认会调系统浏览器：换成替身，界面用例不能真的弹出页面
            var openedUrls = new List<string>();
            vm.SettingsVM.OpenExternalUrl = openedUrls.Add;

            await vm.SettingsVM.LoadAsync();
            await vm.SettingsVM.StartCloudSetupCommand.Execute().FirstAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(new[] { SettingsViewModel.FreeCloudKeyPageUrl }, openedUrls);
            Assert.True(card.IsVisible);
            Assert.True(panel.IsVisible);
            Assert.True(readClipboard.IsVisible);

            // 验证通过后配置生效，卡片整体隐藏
            vm.SettingsVM.SelectedProvider = "local";
            vm.SettingsVM.Model = "llama3";
            await vm.SettingsVM.SaveCommand.Execute().FirstAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.False(card.IsVisible);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void ZhipuPresetChip_ShowsFreeBadge_OtherPresetChipsDoNot()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, Width = 943, Height = 893, IsExplicitExit = true };
            window.Show();
            vm.IsSettingsOpen = true;
            vm.SettingsVM.TabIndex = 0;
            Dispatcher.UIThread.RunJobs();

            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var chips = view.FindControl<ItemsControl>("LlmPresetItems")
                ?? throw new InvalidOperationException("LlmPresetItems not found");

            var zhipuOption = vm.SettingsVM.LlmPresets.Single(p => p.Id == "zhipu");
            var deepseekOption = vm.SettingsVM.LlmPresets.Single(p => p.Id == "deepseek");
            var zhipuChip = chips.ContainerFromItem(zhipuOption)
                ?? throw new InvalidOperationException("zhipu chip not realized");
            var deepseekChip = chips.ContainerFromItem(deepseekOption)
                ?? throw new InvalidOperationException("deepseek chip not realized");

            // 模板对每个芯片都物化了角标，显隐由 HasFreeModel 驱动
            var zhipuBadge = zhipuChip.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("free-badge"));
            Assert.True(zhipuBadge.IsVisible);
            var zhipuBadgeText = zhipuBadge.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal("含免费", zhipuBadgeText.Text);
            var deepseekBadge = deepseekChip.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("free-badge"));
            Assert.False(deepseekBadge.IsVisible);

            // 芯片内容从字符串换成了面板：自动化名称必须仍是可读的名字。
            // 不显式指定时会退化成类型名（实测为 "Avalonia.Controls.StackPanel"），读屏与按名称定位都靠它
            Assert.Equal(zhipuOption.DisplayName, ChipAutomationName(zhipuChip));
            Assert.Equal(deepseekOption.DisplayName, ChipAutomationName(deepseekChip));

            // 选中智谱通用端点后，两款免费模型芯片均标「免费」，服务商芯片标「含免费」并带免费模型悬停说明
            Assert.NotNull(zhipuOption.FreeBadgeTooltip);
            Assert.Contains("glm-4-flash", zhipuOption.FreeBadgeTooltip);
            Assert.Contains("glm-4.7-flash", zhipuOption.FreeBadgeTooltip);
            Assert.Null(deepseekOption.FreeBadgeTooltip);

            var openedUrls = new List<string>();
            vm.SettingsVM.OpenExternalUrl = openedUrls.Add;
            vm.SettingsVM.ApplyLlmPresetCommand.Execute("zhipu").Subscribe();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("免费", vm.SettingsVM.QuickModelOptions.Single(m => m.ModelId == "glm-4-flash").FreeBadgeText);
            Assert.Equal("免费", vm.SettingsVM.QuickModelOptions.Single(m => m.ModelId == "glm-4.7-flash").FreeBadgeText);

            var openKeyPageBtn = view.FindControl<Button>("OpenKeyPageButton")
                ?? throw new InvalidOperationException("OpenKeyPageButton not found");
            Assert.True(openKeyPageBtn.IsVisible);
            Assert.Contains("免费获取", vm.SettingsVM.KeyPageLinkText);
            vm.SettingsVM.OpenActiveKeyPageCommand.Execute().Subscribe();
            Assert.Equal(new[] { AIRadio.Desktop.Services.LlmProviderCatalog.FreeCloudKeyPageUrl }, openedUrls);

            // 切到 Anthropic 兼容端点时，提示文案仍指明免费模型位置且获取 Key 链接切换为通用文案
            vm.SettingsVM.SelectedEndpointId = "anthropic";
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("glm-4-flash", vm.SettingsVM.EndpointHint);
            Assert.Contains("glm-4.7-flash", vm.SettingsVM.EndpointHint);
            Assert.True(openKeyPageBtn.IsVisible);
            Assert.Contains("前往获取", vm.SettingsVM.KeyPageLinkText);

            // 切到 DeepSeek 时（未配置 Key 页快捷入口）链接隐藏
            vm.SettingsVM.ApplyLlmPresetCommand.Execute("deepseek").Subscribe();
            Dispatcher.UIThread.RunJobs();
            Assert.False(openKeyPageBtn.IsVisible);

            // 切回智谱并切换英文后服务商角标、悬停提示与链接文案同步切换
            vm.SettingsVM.ApplyLlmPresetCommand.Execute("zhipu").Subscribe();
            vm.SettingsVM.SelectedEndpointId = "openai";
            Dispatcher.UIThread.RunJobs();
            var originalLang = AIRadio.Desktop.Services.AppLanguage.Current;
            try
            {
                AIRadio.Desktop.Services.AppLanguage.Apply("en");
                Dispatcher.UIThread.RunJobs();
                var enZhipu = vm.SettingsVM.LlmPresets.Single(p => p.Id == "zhipu");
                Assert.Equal("Free tier", enZhipu.FreeBadgeText);
                Assert.Contains("glm-4-flash", enZhipu.FreeBadgeTooltip);
                Assert.Contains("glm-4.7-flash", enZhipu.FreeBadgeTooltip);
                Assert.Equal("Free", vm.SettingsVM.QuickModelOptions.Single(m => m.ModelId == "glm-4-flash").FreeBadgeText);
                Assert.Equal("Free", vm.SettingsVM.QuickModelOptions.Single(m => m.ModelId == "glm-4.7-flash").FreeBadgeText);
                Assert.Contains("Get free API key", vm.SettingsVM.KeyPageLinkText);
            }
            finally
            {
                AIRadio.Desktop.Services.AppLanguage.Apply(originalLang);
            }
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    private static string? ChipAutomationName(Control container)
        => ControlAutomationPeer.CreatePeerForElement(
               container.GetVisualDescendants().OfType<Button>().First())?.GetName();

    // 悬停与按下时强调底必须锁住：窗口级悬停样式会把内容呈现器的底改成中性色，
    // 主按钮的字（深色主题近黑、浅色主题纯白）压上去不可读。
    // 直接置伪类来验证样式规则：弹层内的合成指针命中受顶层遮罩层状态影响，不适合作为锚点
    [AvaloniaFact]
    public async Task WizardPrimaryButton_KeepsAccentBackgroundOnHoverAndPress()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        var theme = new FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, Width = 943, Height = 893, RequestedThemeVariant = ThemeVariant.Dark, IsExplicitExit = true };
            window.Resources.MergedDictionaries.Add((ResourceDictionary)AvaloniaXamlLoader.Load(
                new Uri("avares://AIRadio/Themes/Colors.axaml")));
            window.Show();
            vm.IsSettingsOpen = true;
            vm.SettingsVM.TabIndex = 0;
            await vm.SettingsVM.LoadAsync();
            Dispatcher.UIThread.RunJobs();

            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var button = view.FindControl<Button>("CloudSetupStartButton")
                ?? throw new InvalidOperationException("CloudSetupStartButton not found");
            var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                .First(p => p.Name == "PART_ContentPresenter");

            // 静止态是强调底：先锚住，避免「两边都解析不到资源」的恒等比较
            var accent = Color.Parse("#56F5C4");
            Color? Background() => (presenter.Background as ISolidColorBrush)?.Color;
            Assert.Equal(accent, Background());

            var states = (IPseudoClasses)button.Classes;

            states.Add(":pointerover");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(accent, Background());
            // 悬停反馈改由整钮轻微降不透明度承担
            Assert.Equal(0.88, button.Opacity);

            states.Add(":pressed");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(accent, Background());
            Assert.Equal(0.78, button.Opacity);

            states.Remove(":pointerover");
            states.Remove(":pressed");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(accent, Background());
            Assert.Equal(1.0, button.Opacity);
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public async Task StatusBar_AiSetupPromptBar_FollowsBannerFlag_IndependentOfKugouBar()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            var statusBar = window.FindDescendantOfType<StatusBar>()
                ?? throw new InvalidOperationException("StatusBar not found");
            var bar = statusBar.FindControl<Grid>("AiSetupPromptBar")
                ?? throw new InvalidOperationException("AiSetupPromptBar not found");
            var kugouBar = statusBar.FindControl<Grid>("KugouLoginPromptBar")
                ?? throw new InvalidOperationException("KugouLoginPromptBar not found");

            Assert.False(bar.IsVisible);

            await vm.SettingsVM.LoadAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(bar.IsVisible);
            // 酷狗横幅的显隐语义不变
            Assert.False(kugouBar.IsVisible);
            Assert.Equal(vm.ShowKugouLoginPrompt, kugouBar.IsVisible);

            await vm.DismissAiSetupPromptCommand.Execute().FirstAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.False(bar.IsVisible);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
