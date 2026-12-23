using System;
using System.Reactive.Concurrency;
using System.Threading;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 设置页侧边导航接线：TabIndex（VM）→ 面板 IsVisible / 导航按钮 Classes.active（View）
// 的绑定链端到端锚定。弹层保持隐藏（IsSettingsOpen=false）——绑定激活在逻辑树 attach、
// 与 IsVisible 无关，且隐藏子树不布局可规避 headless 无主题时 ToggleSwitch 的布局异常
// （同 InputFocusReleaseTests 手法）。断言的是绑定求值结果（属性值），非真实可见性。
public class SettingsNavTests
{
    [AvaloniaFact]
    public void TabIndex_FlipsPageVisibilityAndNavActiveClass()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            Assert.False(vm.IsSettingsOpen);

            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            string[] pageNames = { "PageAi", "PageMusic", "PageHost", "PageAppearance", "PageProfile" };
            string[] navNames = { "NavAi", "NavMusic", "NavHost", "NavAppearance", "NavProfile" };
            var pages = new StackPanel[pageNames.Length];
            var navs = new Button[navNames.Length];
            for (var i = 0; i < pageNames.Length; i++)
            {
                pages[i] = view.FindControl<StackPanel>(pageNames[i])
                    ?? throw new InvalidOperationException($"{pageNames[i]} not found");
                navs[i] = view.FindControl<Button>(navNames[i])
                    ?? throw new InvalidOperationException($"{navNames[i]} not found");
            }

            void AssertOnly(int index)
            {
                Assert.Equal(index, vm.SettingsVM.TabIndex);
                for (var i = 0; i < pages.Length; i++)
                {
                    Assert.Equal(i == index, pages[i].IsVisible);
                    Assert.Equal(i == index, navs[i].Classes.Contains("active"));
                }
            }

            // 默认 AI 服务页
            AssertOnly(0);

            // VM 直改 → 视图绑定跟随
            vm.SettingsVM.TabIndex = 2;
            AssertOnly(2);

            // 命令 → TabIndex → 绑定链端到端
            vm.SettingsVM.ShowProfileTabCommand.Execute().Subscribe();
            AssertOnly(4);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void ProfileCard_NullServiceHidesCard_AndDirectPropertyDrivesVisibility()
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
            var card = view.FindControl<Border>("ProfileCard")
                ?? throw new InvalidOperationException("ProfileCard not found");
            var digest = view.FindControl<TextBlock>("ProfileCardDigest")
                ?? throw new InvalidOperationException("ProfileCardDigest not found");

            // CreateViewModel 不注入画像服务（null）：切页命令可执行不抛，卡片保持隐藏
            vm.SettingsVM.ShowProfileTabCommand.Execute().Subscribe();
            Assert.False(vm.SettingsVM.ProfileHasCard);
            Assert.False(card.IsVisible);

            // 直赋 VM 属性驱动卡片可见与 digest 文本绑定（绑定激活在逻辑树 attach，与 IsVisible 无关）
            vm.SettingsVM.ProfileHasCard = true;
            vm.SettingsVM.ProfileHasDigest = true;
            vm.SettingsVM.ProfileDigestText = "测试归纳";
            Assert.True(card.IsVisible);
            Assert.Equal("测试归纳", digest.Text);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void BaseUrlTextBox_WatermarkBindsToViewModelProperty()
    {
        // Base URL 水印接线端到端：词条 S_BaseUrlWatermark 已删，绑定若回退成
        // DynamicResource 旧写法会静默显空水印（资源解析不到不抛异常）——在绑定
        // 末端锚定 VM 属性传播（隐藏弹层不布局，逻辑树 attach 即激活绑定）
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
            var baseUrlBox = view.FindControl<TextBox>("BaseUrlInput")
                ?? throw new InvalidOperationException("BaseUrlInput not found");

            var initial = baseUrlBox.Watermark as string ?? string.Empty;
            Assert.Contains("https://api.openai.com/v1", initial);

            // 切服务 → 绑定随 VM 属性重求值（防一次性/静态值伪装成绑定）
            vm.SettingsVM.SelectedProvider = "local";
            var switched = baseUrlBox.Watermark as string ?? string.Empty;
            Assert.Contains("http://localhost:11434/v1", switched);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void ProfileCard_StyleTagAndImpressionControls_BindToListProperties()
    {
        // 印象优先重排的新分区：风格标签/性格印象控件经 ItemsSource/文本绑定直连 VM——
        // 直赋属性断言绑定末端（隐藏弹层不布局，逻辑树 attach 即激活绑定）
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
            var styleTags = view.FindControl<ItemsControl>("ProfileStyleTags")
                ?? throw new InvalidOperationException("ProfileStyleTags not found");
            var impression = view.FindControl<TextBlock>("ProfileCardImpression")
                ?? throw new InvalidOperationException("ProfileCardImpression not found");
            var personaTraits = view.FindControl<ItemsControl>("ProfilePersonaTraits")
                ?? throw new InvalidOperationException("ProfilePersonaTraits not found");
            var impressionTraits = view.FindControl<ItemsControl>("ProfileImpressionTraits")
                ?? throw new InvalidOperationException("ProfileImpressionTraits not found");
            var topArtists = view.FindControl<TextBlock>("ProfileTopArtistsText")
                ?? throw new InvalidOperationException("ProfileTopArtistsText not found");

            vm.SettingsVM.ProfileHasCard = true;
            vm.SettingsVM.ProfileHasStyleTags = true;
            vm.SettingsVM.ProfileStyleTagItems = new List<string> { "华语流行", "深夜" };
            vm.SettingsVM.ProfileHasImpression = true;
            vm.SettingsVM.ProfileImpressionText = "直接爽快";
            vm.SettingsVM.ProfileHasPersonaTraits = true;
            vm.SettingsVM.ProfilePersonaTraitItems = new List<string> { "爱完整听完" };
            vm.SettingsVM.ProfileHasImpressionTraits = true;
            vm.SettingsVM.ProfileImpressionTraitItems = new List<string> { "直接" };
            vm.SettingsVM.ProfileTopArtistsDetail = "周杰伦 ×32";

            Assert.True(styleTags.IsVisible);
            Assert.Equal(2, styleTags.Items.Count());
            Assert.True(impression.IsVisible);
            Assert.Equal("直接爽快", impression.Text);
            Assert.True(personaTraits.IsVisible);
            var trait = Assert.Single(personaTraits.Items);
            Assert.Equal("爱完整听完", trait);
            // 印象特质芯片与歌手次数 Tooltip（本批唯一 ToolTip.Tip 新用法）同构锚定
            Assert.True(impressionTraits.IsVisible);
            Assert.Equal("直接", Assert.Single(impressionTraits.Items));
            Assert.Equal("周杰伦 ×32", ToolTip.GetTip(topArtists));
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 天气城市交互接线端到端：输入框双向、候选列表 ItemsSource、定位按钮命令、
    // 回显行经 $parent[Window] 跨绑到 WeatherVM.WeatherSummary（隐藏弹层不布局，
    // 逻辑树 attach 即激活绑定；fake 服务全部返回已完成 Task，链路同步走完）
    [AvaloniaFact]
    public void WeatherCityControls_BindEndToEnd()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var weather = new Mock<IWeatherService>();
        weather.Setup(x => x.GetWeatherAsync("成都", 30.67, 104.07, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WeatherInfo(WeatherKind.Sunny, 25, "成都"));
        weather.Setup(x => x.SearchPlacesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeoPlace[] { new("成都", "四川", "中国", 30.67, 104.07) });
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _, weather.Object);
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();

            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var input = view.FindControl<TextBox>("WeatherCityInput")
                ?? throw new InvalidOperationException("WeatherCityInput not found");
            var locateButton = view.FindControl<Button>("WeatherLocateButton")
                ?? throw new InvalidOperationException("WeatherLocateButton not found");
            var suggestions = view.FindControl<ItemsControl>("WeatherCitySuggestionList")
                ?? throw new InvalidOperationException("WeatherCitySuggestionList not found");
            var summary = view.FindControl<TextBlock>("WeatherSummaryText")
                ?? throw new InvalidOperationException("WeatherSummaryText not found");

            // 输入框 TwoWay 双向：VM → 控件
            vm.SettingsVM.WeatherCity = "成都";
            Assert.Equal("成都", input.Text);
            // 控件 → VM（程序改 TextBox.Text 经 TwoWay 绑定写回，锚定方向完整性）
            input.Text = "重庆";
            Assert.Equal("重庆", vm.SettingsVM.WeatherCity);

            // 定位按钮命令直连 SettingsVM
            Assert.Same(vm.SettingsVM.LocateWeatherCityCommand, locateButton.Command);

            // 手输搜索（fake 已完成 Task，同步走完）→ 候选项落到 ItemsControl
            _ = vm.SettingsVM.HandleWeatherCityTypedAsync("成都");
            Assert.Single(suggestions.Items);

            // 回显行：坐标直取 → WeatherSummary → $parent[Window] 绑定末端
            _ = vm.WeatherVM.RefreshWeatherAsync("成都", 30.67, 104.07);
            Assert.Contains("成都", summary.Text);
            Assert.Contains("晴", summary.Text);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 可选音源配置区块（私有曲库/Audius/YouTube）收纳（永远默认折叠）的行为锚：默认态折叠、
    // 设置弹层每次"打开沿"重置折叠、会话内属性自由（重置只发生在打开瞬间，不在弹层开着时持续压制）。
    // 三块折叠件行为同构，循环断言——任一属性/重置行缺失即红。纯 VM 级
    // （重置挂 MainWindowViewModel._settingsOpenSub，与画像卡刷新同点）。
    [Fact]
    public void OptionalSourceExpanders_AlwaysResetWhenSettingsOpens()
    {
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        try
        {
            var specs = new (Func<MainWindowViewModel, bool> Get, Action<MainWindowViewModel, bool> Set)[]
            {
                (v => v.SettingsVM.IsOpenSubsonicExpanded, (v, x) => v.SettingsVM.IsOpenSubsonicExpanded = x),
                (v => v.SettingsVM.IsAudiusExpanded, (v, x) => v.SettingsVM.IsAudiusExpanded = x),
                (v => v.SettingsVM.IsJamendoExpanded, (v, x) => v.SettingsVM.IsJamendoExpanded = x),
                (v => v.SettingsVM.IsSoundCloudExpanded, (v, x) => v.SettingsVM.IsSoundCloudExpanded = x),
                (v => v.SettingsVM.IsYtdlpExpanded, (v, x) => v.SettingsVM.IsYtdlpExpanded = x),
            };

            // 永远默认折叠（无论是否配置过）
            foreach (var (get, _) in specs)
                Assert.False(get(vm));

            // 模拟用户点开（Expander TwoWay 回写）→ 开弹层 → 全部回到折叠
            foreach (var (_, set) in specs)
                set(vm, true);
            vm.IsSettingsOpen = true;
            Assert.True(vm.IsSettingsOpen);
            foreach (var (get, _) in specs)
                Assert.False(get(vm));

            // 弹层开着时属性自由：重置只在打开沿触发一次
            foreach (var (_, set) in specs)
                set(vm, true);
            foreach (var (get, _) in specs)
                Assert.True(get(vm));

            // 关闭 → 再开 → 又回折叠
            vm.IsSettingsOpen = false;
            foreach (var (_, set) in specs)
                set(vm, true);
            vm.IsSettingsOpen = true;
            foreach (var (get, _) in specs)
                Assert.False(get(vm));
        }
        finally
        {
            vm.Dispose();
        }
    }

    // Expander 接线端到端：三个可选源区块 VM→View IsExpanded 绑定链 + View→VM 回写腿。
    // 绑定若被删/路径写错，纯 VM 测试抓不到（属性仍存在）；回写腿是重置机制的功能前提
    // （回写丢失时重置写 false 值未变化不发 INPC，View 不被推回折叠——盲审变异实证漏网点）。
    [AvaloniaFact]
    public void OptionalSourceExpanders_IsExpandedFollowsViewModelTwoWay()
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
            var specs = new (Func<MainWindowViewModel, bool> Get, Action<MainWindowViewModel, bool> Set, Expander Expander)[]
            {
                (v => v.SettingsVM.IsOpenSubsonicExpanded, (v, x) => v.SettingsVM.IsOpenSubsonicExpanded = x,
                    view.FindControl<Expander>("OpenSubsonicExpander") ?? throw new InvalidOperationException("OpenSubsonicExpander not found")),
                (v => v.SettingsVM.IsAudiusExpanded, (v, x) => v.SettingsVM.IsAudiusExpanded = x,
                    view.FindControl<Expander>("AudiusExpander") ?? throw new InvalidOperationException("AudiusExpander not found")),
                (v => v.SettingsVM.IsJamendoExpanded, (v, x) => v.SettingsVM.IsJamendoExpanded = x,
                    view.FindControl<Expander>("JamendoExpander") ?? throw new InvalidOperationException("JamendoExpander not found")),
                (v => v.SettingsVM.IsSoundCloudExpanded, (v, x) => v.SettingsVM.IsSoundCloudExpanded = x,
                    view.FindControl<Expander>("SoundCloudExpander") ?? throw new InvalidOperationException("SoundCloudExpander not found")),
                (v => v.SettingsVM.IsYtdlpExpanded, (v, x) => v.SettingsVM.IsYtdlpExpanded = x,
                    view.FindControl<Expander>("YtdlpExpander") ?? throw new InvalidOperationException("YtdlpExpander not found")),
            };

            // 可见性锚：YouTube 区块的实验源可见性（HasExperimentalProviders）随收纳挪到 Expander 上，搬移不丢
            Assert.Equal(vm.SettingsVM.HasExperimentalProviders, specs[4].Expander.IsVisible);

            foreach (var (get, set, expander) in specs)
            {
                Assert.False(expander.IsExpanded);

                // VM → View
                set(vm, true);
                Assert.True(expander.IsExpanded);
                set(vm, false);
                Assert.False(expander.IsExpanded);

                // View → VM（TwoWay 回写腿）
                expander.IsExpanded = true;
                Assert.True(get(vm));
                expander.IsExpanded = false;
                Assert.False(get(vm));
            }
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void LlmPresetItems_BindsToViewModel_AndHasPresetButtons()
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
            var itemsControl = view.FindControl<ItemsControl>("LlmPresetItems")
                ?? throw new InvalidOperationException("LlmPresetItems not found");
            var endpointCombo = view.FindControl<ComboBox>("EndpointComboBox")
                ?? throw new InvalidOperationException("EndpointComboBox not found");
            var providerCombo = view.FindControl<ComboBox>("ProviderComboBox")
                ?? throw new InvalidOperationException("ProviderComboBox not found");
            var modelBox = view.FindControl<AutoCompleteBox>("ModelInputBox")
                ?? throw new InvalidOperationException("ModelInputBox not found");
            var pickerButton = view.FindControl<Button>("ModelPickerButton")
                ?? throw new InvalidOperationException("ModelPickerButton not found");
            var refreshButton = view.FindControl<Button>("RefreshModelsButton")
                ?? throw new InvalidOperationException("RefreshModelsButton not found");
            var quickChips = view.FindControl<ItemsControl>("QuickModelChips")
                ?? throw new InvalidOperationException("QuickModelChips not found");

            Assert.NotNull(itemsControl.ItemsSource);
            Assert.Equal(LlmProviderCatalog.All.Count, vm.SettingsVM.LlmPresets.Count);
            Assert.NotNull(providerCombo.ItemsSource);
            Assert.Same(vm.SettingsVM.RefreshModelsCommand, refreshButton.Command);

            // 切换到多端点服务商：端点下拉、可用模型绑定与推荐芯片全部联动就绪
            vm.SettingsVM.ApplyLlmPresetCommand.Execute("qwen").Subscribe();
            vm.SettingsVM.SelectedEndpointId = "coding-anthropic";
            Assert.True(vm.SettingsVM.HasMultiplePresetEndpoints);
            Assert.NotNull(endpointCombo.ItemsSource);
            Assert.Equal("coding-anthropic", endpointCombo.SelectedValue);
            Assert.Equal("anthropic", providerCombo.SelectedValue);
            Assert.True(pickerButton.IsEnabled);
            Assert.True(quickChips.IsVisible);
            Assert.Same(vm.SettingsVM.AvailableModels, modelBox.ItemsSource);

            // 语言切换替换 ItemsSource 后，EndpointComboBox 与 ProviderComboBox 的 SelectedValue 保持不丢失
            var originalLang = AppLanguage.Current;
            try
            {
                AppLanguage.Apply("en");
                Assert.Equal("coding-anthropic", endpointCombo.SelectedValue);
                Assert.Equal("anthropic", providerCombo.SelectedValue);
                AppLanguage.Apply("zh");
                Assert.Equal("coding-anthropic", endpointCombo.SelectedValue);
                Assert.Equal("anthropic", providerCombo.SelectedValue);
            }
            finally
            {
                AppLanguage.Apply(originalLang);
            }

            // 切换到 custom 预设：隐藏多端点下拉并清空预设推荐芯片
            vm.SettingsVM.ApplyLlmPresetCommand.Execute("custom").Subscribe();
            Assert.False(vm.SettingsVM.HasMultiplePresetEndpoints);
            Assert.False(quickChips.IsVisible);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
