using System;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class DjConversationalSettingsUiTests
{
    private static DjSettingChangeRequest MakeReq(string key, string jsonValue)
    {
        using var doc = JsonDocument.Parse(jsonValue);
        return new DjSettingChangeRequest(key, doc.RootElement.Clone());
    }

    [AvaloniaFact]
    public async Task ChatArea_RendersAppliedReceiptWithUndo_AndPendingConfirmCard()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        var originalLang = AppLanguage.Current;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        AppLanguage.Apply("zh");
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, Width = 943, Height = 893, IsExplicitExit = true };
            window.Show();
            await vm.LoadLocalStateAsync();
            Dispatcher.UIThread.RunJobs();

            // 1. 低风险：立即生效 + 气泡回执条 + 撤销按钮
            var lowOutcome = await vm.SettingController.ProcessRequestsAsync(new[]
            {
                MakeReq("curated_set_size", "8")
            });
            Assert.NotNull(lowOutcome.AppliedGroup);
            Assert.Equal(8, vm.SettingsVM.CuratedSetSize);

            // 2. 中风险：待确认卡片
            var confirmOutcome = await vm.SettingController.ProcessRequestsAsync(new[]
            {
                MakeReq("close_action", "\"exit\"")
            });
            Assert.NotNull(confirmOutcome.PendingConfirmGroup);
            Assert.Equal("tray", vm.SettingsVM.CloseAction);

            vm.ChatVM.Messages.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = "已帮你调好编排数量，另外请确认关闭窗口行为。",
                AppliedSettings = lowOutcome.AppliedGroup,
                PendingSettings = confirmOutcome.PendingConfirmGroup
            });
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var chatArea = window.FindDescendantOfType<ChatArea>()
                ?? throw new InvalidOperationException("ChatArea not found");
            var buttons = chatArea.GetVisualDescendants().OfType<Button>().ToList();

            var undoBtn = buttons.FirstOrDefault(b => Equals(b.Content, "撤销") && b.IsVisible);
            var confirmBtn = buttons.FirstOrDefault(b => Equals(b.Content, "确认修改") && b.IsVisible);
            var cancelBtn = buttons.FirstOrDefault(b => Equals(b.Content, "取消") && b.IsVisible);

            Assert.NotNull(undoBtn);
            Assert.NotNull(confirmBtn);
            Assert.NotNull(cancelBtn);

            // 通过按钮真实绑定的 Command + CommandParameter 触发撤销：验证 XAML 绑定链完整贯通
            Assert.NotNull(undoBtn!.Command);
            Assert.Same(lowOutcome.AppliedGroup, undoBtn.CommandParameter);
            undoBtn.Command!.Execute(undoBtn.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(5, vm.SettingsVM.CuratedSetSize);
            Assert.Equal(ChatSettingGroupState.Reverted, lowOutcome.AppliedGroup!.State);

            // 通过按钮真实绑定的 Command + CommandParameter 触发确认：应用 exit 并切为 Applied（可撤销）
            Assert.NotNull(confirmBtn!.Command);
            Assert.Same(confirmOutcome.PendingConfirmGroup, confirmBtn.CommandParameter);
            confirmBtn.Command!.Execute(confirmBtn.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("exit", vm.SettingsVM.CloseAction);
            Assert.Equal(ChatSettingGroupState.Applied, confirmOutcome.PendingConfirmGroup!.State);

            // 语言切换重译卡片文案
            AppLanguage.Apply("en");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Undo", confirmOutcome.PendingConfirmGroup.RevertButtonText);
            Assert.Equal("Setting updated", confirmOutcome.PendingConfirmGroup.HeaderText);
            Assert.DoesNotContain("：", confirmOutcome.PendingConfirmGroup.Items[0].DisplayLine);

            // 中风险确认后也可撤销，且 UI 切为恢复态文案
            await vm.ChatVM.RevertSettingGroupCommand.Execute(confirmOutcome.PendingConfirmGroup).FirstAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("tray", vm.SettingsVM.CloseAction);
            Assert.Equal(ChatSettingGroupState.Reverted, confirmOutcome.PendingConfirmGroup.State);
            Assert.False(confirmOutcome.PendingConfirmGroup.IsActiveDisplay);
            Assert.True(confirmOutcome.PendingConfirmGroup.IsReverted);
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            AppLanguage.Apply(originalLang);
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    // 「确认修改」主按钮的底要跟着配色取强调色：对比度门禁算的是强调色上的近黑字，
    // 样式里要是写死成某个具体颜色（最早的写法，浅色档下只有 4.32），门禁就管不到
    [AvaloniaFact]
    public async Task ConfirmCardPrimaryButton_FollowsTheAccentPalette()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        var originalLang = AppLanguage.Current;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        AppLanguage.Apply("zh");
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        // 无头测试里基础色表不会自动挂到应用上（配色门禁那组用例也是自己挂的）：不挂，样式里的 DynamicResource 解析不出来
        var baseColors = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://AIRadio/Themes/Colors.axaml"));
        app.Resources.MergedDictionaries.Add(baseColors);
        try
        {
            window = new MainWindow { DataContext = vm, Width = 943, Height = 893, RequestedThemeVariant = ThemeVariant.Dark, IsExplicitExit = true };
            window.Show();
            await vm.LoadLocalStateAsync();
            vm.ChatVM.Messages.Add(new ChatMessage
            {
                Role = MessageRole.Assistant,
                Content = "请确认。",
                PendingSettings = new ChatSettingActionGroup(
                    [new ChatSettingActionItem("close_action", DjSettingRiskTier.Confirm, () => "关闭窗口行为", value => value?.ToString() ?? string.Empty, "tray", "exit")],
                    ChatSettingGroupState.PendingConfirm)
            });
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var chatArea = window.FindDescendantOfType<ChatArea>()
                ?? throw new InvalidOperationException("ChatArea not found");
            var confirmBtn = chatArea.GetVisualDescendants().OfType<Button>()
                .First(b => Equals(b.Content, "确认修改") && b.IsVisible);

            AccentPalettes.Apply(app, AccentPalettes.AmberId);
            Dispatcher.UIThread.RunJobs();

            // 琥珀配色的深色档：底是琥珀强调色，字是与向导主按钮相同的近黑
            Assert.Equal(Color.Parse("#FFFFC978"), Assert.IsAssignableFrom<ISolidColorBrush>(confirmBtn.Background).Color);
            Assert.Equal(Color.Parse("#FF07070B"), Assert.IsAssignableFrom<ISolidColorBrush>(confirmBtn.Foreground).Color);
        }
        finally
        {
            window?.Close();
            AccentPalettes.Apply(app, AccentPalettes.MintId);
            app.Styles.Remove(theme);
            app.Resources.MergedDictionaries.Remove(baseColors);
            vm.Dispose();
            AppLanguage.Apply(originalLang);
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public async Task SettingsView_ExposesCuratedSetSizeAndTransitionIntervalCombos()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, IsExplicitExit = true };
            window.Show();
            await vm.LoadLocalStateAsync();
            Dispatcher.UIThread.RunJobs();

            var settingsView = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var setSizeCombo = settingsView.FindControl<ComboBox>("CuratedSetSizeCombo")
                ?? throw new InvalidOperationException("CuratedSetSizeCombo not found");
            var intervalCombo = settingsView.FindControl<ComboBox>("DjTransitionIntervalCombo")
                ?? throw new InvalidOperationException("DjTransitionIntervalCombo not found");

            Assert.Equal("5", setSizeCombo.SelectedValue);
            Assert.Equal("4", intervalCombo.SelectedValue);

            vm.SettingsVM.CuratedSetSize = 9;
            vm.SettingsVM.DjTransitionInterval = 2;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("9", setSizeCombo.SelectedValue);
            Assert.Equal("2", intervalCombo.SelectedValue);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
