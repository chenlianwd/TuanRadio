using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// AI DJ 对话页签：主播切换（六位内置加自定义）、快捷点歌提示与聊天气泡。
/// </summary>
public sealed class ChatTabView : UserControl
{
    private static readonly (string Zh, string En)[] QuickPrompts =
    [
        ("放首适合现在听的歌", "Play something that fits right now"),
        ("讲讲正在放的这首歌", "Tell me about this song"),
        ("推荐一首爵士音乐", "Recommend some jazz"),
        ("聊聊天吧", "Let's just chat")
    ];

    private readonly StackPanel _personaRow;
    private readonly WrapPanel _promptsWrap;
    private readonly StackPanel _messagesPanel;
    private readonly ScrollViewer _messagesScroll;
    private readonly Border _inputDock;
    private readonly SnowLineOverlay _inputSnowLine = new()
    {
        VerticalAlignment = VerticalAlignment.Top,
        Height = 32,
        Margin = new Thickness(14, -28, 14, 0),
        IsVisible = false,
    };
    private readonly TextBox _inputBox;
    private readonly Button _sendButton;
    private readonly UiLabels _labels = new();

    private AndroidRadioHost? _host;
    private bool _isForeground = true;
    private bool _suppressSnowTextSplash;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");

    public ChatTabView()
    {
        _personaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var personaScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _personaRow
        };

        // 快捷提问 chips 随界面语言重建：英文界面下发给 DJ 的也是英文
        _promptsWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        RebuildPromptChips();

        _messagesPanel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4) };
        _messagesScroll = new ScrollViewer { Content = _messagesPanel };

        _inputBox = new TextBox { MinHeight = 40, CornerRadius = new CornerRadius(18) };
        _labels.Register(() => _inputBox.Watermark = AppLanguage.T("和 AI DJ 聊天或点歌...", "Chat with the AI DJ or request a song..."));
        _inputBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = SendCurrentInputAsync();
            }
        };
        // 同时监听物理键盘击键与移动端软键盘/IME 文本变更，确保手机打字也能实时溅雪（内部带 35ms 节流防重）
        _inputBox.AddHandler(InputElement.KeyDownEvent, OnInputSnowKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        _inputBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_suppressSnowTextSplash && _inputBox.IsFocused)
                TriggerInputSnowSplash();
        };

        _sendButton = new Button
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(18, 9),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        };
        _sendButton.Click += (_, _) => _ = SendCurrentInputAsync();

        var inputGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { _inputBox, _sendButton }
        };
        Grid.SetColumn(_inputBox, 0);
        Grid.SetColumn(_sendButton, 1);

        _inputDock = new Border
        {
            CornerRadius = new CornerRadius(24),
            Padding = new Thickness(8),
            BorderThickness = new Thickness(1),
            Child = inputGrid
        };

        var inputDockHost = new Panel
        {
            ClipToBounds = false,
            Children = { _inputDock, _inputSnowLine }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(14, 10, 14, 12),
            Children = { personaScroller, _promptsWrap, _messagesScroll, inputDockHost }
        };
        Grid.SetRow(personaScroller, 0);
        Grid.SetRow(_promptsWrap, 1);
        Grid.SetRow(_messagesScroll, 2);
        Grid.SetRow(inputDockHost, 3);

        Content = root;
    }

    internal void ApplyLanguage()
    {
        _labels.Apply();
        RebuildPromptChips();
        Refresh();
    }

    private void RebuildPromptChips()
    {
        _promptsWrap.Children.Clear();
        foreach (var (zh, en) in QuickPrompts)
        {
            var chip = new Button
            {
                Content = AppLanguage.T(zh, en),
                FontSize = 11,
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(11, 5),
                Background = _palette.BrushGlassChip,
                Foreground = _palette.BrushTextSecondary,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            chip.Click += (_, _) => _ = SendTextAsync(AppLanguage.T(zh, en));
            _promptsWrap.Children.Add(chip);
        }
    }

    internal void ScrollToLatest() => _messagesScroll.ScrollToEnd();

    public void Attach(AndroidRadioHost host)
    {
        _host = host;
        Refresh();
    }

    public void Detach()
    {
        _inputSnowLine.ResetMotion();
        _host = null;
    }

    public void SetForegroundActive(bool active)
    {
        _isForeground = active;
        if (!active)
            _inputSnowLine.ResetMotion();
        SyncWinterSnowLine();
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _inputDock.Background = palette.BrushGlassDock;
        _inputDock.BorderBrush = palette.BrushGlassBorder;
        _inputDock.BoxShadow = palette.GlassShadow;

        _sendButton.Background = palette.BrushAccentGlass;
        _sendButton.Foreground = palette.BrushAccentFg;
        _sendButton.BorderThickness = new Thickness(0);

        SyncWinterSnowLine();

        RebuildPromptChips();
        Refresh();
    }

    private void SyncWinterSnowLine()
    {
        var isWinter = AndroidSpectrumStyles.IsWinterPalette(_palette.Key);
        var s = _host?.SettingsStore.Current;
        var motionEnabled = _isForeground && (s?.StarfieldEnabled ?? true);
        _inputSnowLine.IsVisible = isWinter;
        _inputSnowLine.IsMotionEnabled = motionEnabled;
    }

    private void OnInputSnowKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_inputSnowLine.IsVisible || !_inputSnowLine.IsMotionEnabled)
            return;
        if (!SnowLineOverlay.ShouldTriggerTypingSplash(e.Key, e.KeyModifiers))
            return;
        TriggerInputSnowSplash();
    }

    private void TriggerInputSnowSplash()
    {
        if (!_inputSnowLine.IsVisible || !_inputSnowLine.IsMotionEnabled)
            return;
        var width = _inputSnowLine.Bounds.Width > 24 ? _inputSnowLine.Bounds.Width : _inputBox.Bounds.Width;
        var caretX = SnowLineOverlay.EstimateCaretX(_inputBox.Text, _inputBox.CaretIndex, width);
        _inputSnowLine.TriggerTypingSplash(caretX);
    }

    public void Refresh()
    {
        if (_host is not { } host)
            return;

        RebuildPersonaChips(host);
        RebuildMessages(host);
        SyncWinterSnowLine();
        _sendButton.IsEnabled = !host.IsChatBusy;
        _promptsWrap.IsEnabled = !host.IsChatBusy;
        _sendButton.Content = host.IsChatBusy ? "..." : AppLanguage.T("发送", "Send");
    }

    private void RebuildPersonaChips(AndroidRadioHost host)
    {
        _personaRow.Children.Clear();
        var activeId = host.CurrentCharacterId;
        foreach (var character in host.GetCharacters())
        {
            var isSelected = string.Equals(character.Id, activeId, StringComparison.OrdinalIgnoreCase);
            var capturedId = character.Id;
            var btn = new Button
            {
                Content = isSelected ? $"● {character.DisplayName}" : character.DisplayName,
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(13, 6),
                FontSize = 12,
                Background = isSelected ? _palette.BrushAccentGlass : _palette.BrushGlassChip,
                Foreground = isSelected ? _palette.BrushAccentFg : _palette.BrushTextPrimary,
                BorderBrush = isSelected ? _palette.BrushAccent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            btn.Click += (_, _) => _ = host.SelectCharacterAsync(capturedId);
            _personaRow.Children.Add(btn);
        }
    }

    private void RebuildMessages(AndroidRadioHost host)
    {
        _messagesPanel.Children.Clear();
        var list = host.GetChatMessagesSnapshot();
        if (list.Count == 0)
        {
            _messagesPanel.Children.Add(new Border
            {
                Background = _palette.BrushGlassCard,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(20),
                BoxShadow = _palette.GlassShadow,
                Padding = new Thickness(16),
                Child = new TextBlock
                {
                    Text = AppLanguage.T(
                        $"你好，我是 {host.Dj.DjName}。你可以输入想听的歌，或聊聊心情。",
                        $"Hi, I'm {host.Dj.DjName}. Type a song you'd like to hear, or just talk about how you feel."),
                    Foreground = _palette.BrushTextSecondary,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap
                }
            });
            return;
        }

        foreach (var msg in list)
        {
            var isUser = msg.Role == MessageRole.User;
            var header = new TextBlock
            {
                Text = msg.HeaderText,
                FontSize = 10,
                Foreground = isUser ? _palette.BrushAccentFg : _palette.BrushTextMuted
            };
            var body = new TextBlock
            {
                Text = msg.Content,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = isUser ? _palette.BrushAccentFg : _palette.BrushTextPrimary
            };

            var bubble = new Border
            {
                Background = isUser ? _palette.BrushAccentGlass : _palette.BrushGlassCard,
                BorderBrush = isUser ? _palette.BrushAccent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(20),
                BoxShadow = _palette.GlassShadow,
                Padding = new Thickness(14, 10),
                MaxWidth = 310,
                HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Child = new StackPanel { Spacing = 3, Children = { header, body } }
            };
            _messagesPanel.Children.Add(bubble);
        }

        _messagesScroll.ScrollToEnd();
    }

    private async Task SendCurrentInputAsync()
    {
        if (_host is not { IsChatBusy: false })
            return;
        var text = _inputBox.Text;
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (_inputSnowLine.IsVisible && _inputSnowLine.IsMotionEnabled)
            _inputSnowLine.TriggerSendBurst();
        _suppressSnowTextSplash = true;
        try
        {
            _inputBox.Text = string.Empty;
        }
        finally
        {
            _suppressSnowTextSplash = false;
        }
        await SendTextAsync(text);
    }

    private async Task SendTextAsync(string text)
    {
        if (_host is not { } host)
            return;
        await host.SendChatAsync(text);
        Dispatcher.UIThread.Post(Refresh);
    }
}
