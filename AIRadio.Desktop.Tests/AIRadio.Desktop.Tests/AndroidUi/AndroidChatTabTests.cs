using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Android.UI;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

/// <summary>
/// 安卓对话页签。它只认一小片宿主接口（不认具体的安卓宿主），所以能带着替身宿主做无头界面测试：
/// 挂上宿主后的空状态（主播名与简介、开场问候、快捷提问、发送键）、快捷提问经宿主发出去、
/// 主播在播报与忙着回复时页签跟着变、摘下宿主后再刷新不出事。
/// </summary>
public sealed class AndroidChatTabTests
{
    private const string HostName = "Lumen";

    // 页签读到、调用的就这几样；用不到的那些要么返回空、要么什么都不做
    private sealed class FakeHost : IChatTabHost
    {
        public bool IsTtsSpeaking { get; set; }
        public bool IsChatBusy { get; set; }
        public List<string> Sent { get; } = new();

        public string DjName => HostName;
        public string CurrentCharacterId => CharacterProfile.Presets[0].Id;
        public string DjEmotion => "neutral";
        public bool StarfieldEnabled => true;

        public IReadOnlyList<CharacterProfile> GetCharacters() => CharacterProfile.Presets;

        public string DescribeCharacter(CharacterProfile? character)
            => character is null ? string.Empty : AppLanguage.T(character.DescriptionZh, character.DescriptionEn);

        public Task SelectCharacterAsync(string characterId) => Task.CompletedTask;
        public IReadOnlyList<ChatMessage> GetChatMessagesSnapshot() => [];
        public void ClearChatMessages() { }

        public Task<string> SendChatAsync(string userText, CancellationToken cancellationToken = default)
        {
            Sent.Add(userText);
            return Task.FromResult(string.Empty);
        }

        public Task ConfirmDjSettingGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void CancelDjSettingGroup(ChatSettingActionGroup group) { }

        public Task RevertDjSettingGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public bool TryCopyClipboard(string label, string text) => true;
    }

    private sealed class Fixture : IDisposable
    {
        public readonly ChatTabView Tab = new();
        public readonly FakeHost Host = new();
        public readonly Window Window;
        private readonly string _language = AppLanguage.Current;

        public Fixture()
        {
            AppLanguage.Apply("zh");
            Tab.ApplyTheme(AndroidThemePalette.Resolve(true, "blue"));
            Window = new Window { Content = Tab, Width = 400, Height = 800 };
            Window.Show();
            Tab.Attach(Host);
            Dispatcher.UIThread.RunJobs();
        }

        private IEnumerable<TextBlock> Texts => Tab.GetVisualDescendants().OfType<TextBlock>();

        public string SpeakingHeader => AppLanguage.T($"{HostName} · 播报中", $"{HostName} · On air");

        // 顶栏的主播名：没在播报时就是主播名本身，播报中是「主播名 · 播报中」
        public TextBlock HeaderName => Texts.Single(t => t.Text == HostName || t.Text == SpeakingHeader);

        // 顶栏里紧挨着主播名的那行小字
        public TextBlock HeaderDescription => (TextBlock)((StackPanel)HeaderName.Parent!).Children[1];

        // 空状态下：顶栏的主播名、开场问候里各出现一次
        public int TextsMentioningTheHost => Texts.Count(t => t.Text?.Contains(HostName) == true);

        public WrapPanel QuickPrompts => Tab.GetVisualDescendants().OfType<WrapPanel>().Single();

        public Button ClearButton => Tab.GetVisualDescendants().OfType<Button>()
            .Single(b => Equals(b.Content, AppLanguage.T("清空", "Clear")));

        public Button SendButton => Tab.GetVisualDescendants().OfType<Button>()
            .Single(b => Equals(b.Content, AppLanguage.T("发送", "Send")) || Equals(b.Content, "..."));

        public TextBox Input => Tab.GetVisualDescendants().OfType<TextBox>().Single();

        public void Click(Button button)
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            AppLanguage.Apply(_language);
        }
    }

    [AvaloniaFact]
    public void AttachingAHost_ShowsTheEmptyState_AndAQuickPromptGoesOutThroughTheHost()
    {
        using var f = new Fixture();

        var active = CharacterProfile.Presets[0];
        Assert.Equal(HostName, f.HeaderName.Text);
        Assert.Equal(AppLanguage.T(active.DescriptionZh, active.DescriptionEn), f.HeaderDescription.Text);
        Assert.Equal(2, f.TextsMentioningTheHost);

        // 四个快捷提问，都是带字的可点按钮
        var chips = f.QuickPrompts.Children.OfType<Button>().ToList();
        Assert.Equal(4, chips.Count);
        Assert.All(chips, chip => Assert.False(string.IsNullOrWhiteSpace(chip.Content as string)));

        // 没有对话可清，清空键不露面；发送键可用
        Assert.False(f.ClearButton.IsVisible);
        Assert.True(f.SendButton.IsEnabled);
        Assert.Equal(AppLanguage.T("发送", "Send"), f.SendButton.Content);
        Assert.Equal(AppLanguage.T("和 AI DJ 聊天或点歌...", "Chat with the AI DJ or request a song..."), f.Input.Watermark);

        f.Click(chips[0]);

        Assert.Equal(new[] { (string)chips[0].Content! }, f.Host.Sent);
    }

    [AvaloniaFact]
    public void SpeakingAndBusyFollowTheHost_WhileBusyTheSendButtonCollapses()
    {
        using var f = new Fixture();
        var sendButton = f.SendButton;

        f.Host.IsTtsSpeaking = true;
        f.Tab.Refresh();

        Assert.Equal(f.SpeakingHeader, f.HeaderName.Text);
        Assert.True(f.SendButton.IsEnabled);

        f.Host.IsChatBusy = true;
        f.Tab.Refresh();

        Assert.False(sendButton.IsEffectivelyEnabled);
        Assert.Equal("...", sendButton.Content);
        Assert.All(f.QuickPrompts.Children, chip => Assert.False(chip.IsEffectivelyEnabled));

        f.Host.IsChatBusy = false;
        f.Host.IsTtsSpeaking = false;
        f.Tab.Refresh();

        Assert.True(sendButton.IsEnabled);
        Assert.Equal(AppLanguage.T("发送", "Send"), sendButton.Content);
        Assert.Equal(HostName, f.HeaderName.Text);
        Assert.All(f.QuickPrompts.Children, chip => Assert.True(chip.IsEffectivelyEnabled));
    }

    [AvaloniaFact]
    public void Detaching_ThenRefreshingOrReattaching_DoesNotThrow_AndTheHostShowsAgain()
    {
        using var f = new Fixture();

        f.Tab.Detach();
        f.Tab.Refresh();
        f.Tab.ApplyLanguage();
        Dispatcher.UIThread.RunJobs();

        // 摘下宿主后页签不再重画：主播名还留在顶栏，刷新不抛
        Assert.Equal(HostName, f.HeaderName.Text);

        f.Tab.Attach(f.Host);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(HostName, f.HeaderName.Text);
        Assert.Equal(2, f.TextsMentioningTheHost);
        Assert.True(f.SendButton.IsEnabled);
    }
}
