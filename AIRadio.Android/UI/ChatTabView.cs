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
/// AI DJ 对话页签：顶部单行当前主播栏（点击弹出卡片式选人抽屉）、空对话欢迎引导与带像素头像的聊天气泡。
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

    private readonly Border _hostHeaderCard;
    private readonly DjAvatarView _hostAvatar = new() { Width = 40, Height = 40, CornerRadius = new CornerRadius(11) };
    private readonly TextBlock _hostNameText;
    private readonly TextBlock _hostDescText;
    private readonly Border _switchBadge;
    private readonly TextBlock _switchBadgeText;
    private readonly Button _clearChatBtn;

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
    private MobileOverlayHost? _overlay;
    private bool _isForeground = true;
    private bool _suppressSnowTextSplash;
    private string? _messagesSignature;
    private string? _renderedStyleKey;
    private int _renderedMessageCount;
    private string? _renderedFirstMessageId;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");

    public ChatTabView()
    {
        _hostNameText = new TextBlock
        {
            Text = "Lumen",
            FontSize = 14.5,
            FontWeight = FontWeight.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        _hostDescText = new TextBlock
        {
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var hostMeta = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _hostNameText, _hostDescText }
        };

        _switchBadgeText = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _labels.Register(() => _switchBadgeText.Text = AppLanguage.T("切换主播 ▾", "Switch ▾"));
        _switchBadge = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(11, 5),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _switchBadgeText
        };

        _clearChatBtn = new Button
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 5),
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        _labels.Register(() => _clearChatBtn.Content = AppLanguage.T("清空", "Clear"));
        _clearChatBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (_host is not { } host || _overlay is null)
                return;
            _overlay.ShowConfirm(
                AppLanguage.T("清空聊天记录", "Clear chat history"),
                AppLanguage.T("清空当前页面中的对话气泡（不影响已记住的长期音乐口味）。", "Clear chat bubbles on this screen? Your saved music preferences are kept."),
                AppLanguage.T("清空", "Clear"),
                () =>
                {
                    host.ClearChatMessages();
                    _overlay.ShowToast(AppLanguage.T("已清空对话", "Chat cleared"));
                });
        };

        var headerTrailing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _clearChatBtn, _switchBadge }
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 11,
            Children = { _hostAvatar, hostMeta, headerTrailing }
        };
        Grid.SetColumn(_hostAvatar, 0);
        Grid.SetColumn(hostMeta, 1);
        Grid.SetColumn(headerTrailing, 2);

        _hostHeaderCard = new Border
        {
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(12, 9),
            BorderThickness = new Thickness(1),
            Child = headerGrid
        };
        _hostHeaderCard.Tapped += (_, e) =>
        {
            if (MobileOverlayHost.IsFromButton(e))
                return;
            OpenHostPickerSheet();
        };

        _messagesPanel = new StackPanel { Spacing = 10, Margin = new Thickness(0, 4) };
        // 透明背景让没排到消息的空白处也能被点到：点那里要收起软键盘（见 ChatKeyboardDismiss）
        _messagesScroll = new ScrollViewer { Content = _messagesPanel, Background = Brushes.Transparent };

        _inputBox = new TextBox
        {
            MinHeight = 40,
            MaxHeight = 108,
            TextWrapping = TextWrapping.Wrap,
            CornerRadius = new CornerRadius(18)
        };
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
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(14, 8, 14, 12),
            // 行与行之间的缝也要能被点到（同样是为了点空白收起软键盘）
            Background = Brushes.Transparent,
            Children = { _hostHeaderCard, _messagesScroll, inputDockHost }
        };
        Grid.SetRow(_hostHeaderCard, 0);
        Grid.SetRow(_messagesScroll, 1);
        Grid.SetRow(inputDockHost, 2);

        Content = root;
        // 输入框弹出软键盘后，轻点页面其他地方就收起键盘；点输入坞里面和按钮上不算
        ChatKeyboardDismiss.Attach(root, inputDockHost);
    }

    internal void SetOverlay(MobileOverlayHost overlay) => _overlay = overlay;

    internal void ApplyLanguage()
    {
        _labels.Apply();
        Refresh();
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
        _messagesSignature = null;
        _host = null;
    }

    public void SetForegroundActive(bool active)
    {
        _isForeground = active;
        _hostAvatar.SetForegroundActive(active);
        if (!active)
            _inputSnowLine.ResetMotion();
        SyncWinterSnowLine();
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _hostHeaderCard.Background = palette.BrushGlassCard;
        _hostHeaderCard.BorderBrush = palette.BrushGlassBorder;
        _hostHeaderCard.BoxShadow = palette.GlassShadow;
        _hostNameText.Foreground = palette.BrushTextPrimary;
        _hostDescText.Foreground = palette.BrushTextMuted;
        _switchBadge.Background = palette.BrushGlassChip;
        _switchBadge.BorderBrush = palette.BrushGlassBorder;
        _switchBadgeText.Foreground = palette.BrushTextSecondary;
        _clearChatBtn.Background = palette.BrushGlassChip;
        _clearChatBtn.BorderBrush = palette.BrushGlassBorder;
        _clearChatBtn.BorderThickness = new Thickness(1);
        _clearChatBtn.Foreground = palette.BrushTextMuted;

        _inputDock.Background = palette.BrushGlassDock;
        _inputDock.BorderBrush = palette.BrushGlassBorder;
        _inputDock.BoxShadow = palette.GlassShadow;

        _sendButton.Background = palette.BrushAccentGlass;
        _sendButton.Foreground = palette.BrushAccentFg;
        _sendButton.BorderThickness = new Thickness(0);

        SyncWinterSnowLine();
        Refresh();
    }

    private void SyncWinterSnowLine()
    {
        // 浅色模式下白色积雪线在浅白底色上易呈现为孤立灰线，仅在深色冬日圣诞启用输入框积雪特效
        var isWinterDark = AndroidSpectrumStyles.IsWinterPalette(_palette.Key) && _palette.IsDark;
        var s = _host?.SettingsStore.Current;
        var motionEnabled = _isForeground && (s?.StarfieldEnabled ?? true);
        _inputSnowLine.IsVisible = isWinterDark;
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

        RefreshHostHeader(host);
        RebuildMessages(host);
        SyncWinterSnowLine();
        _sendButton.IsEnabled = !host.IsChatBusy;
        _sendButton.Content = host.IsChatBusy ? "..." : AppLanguage.T("发送", "Send");
    }

    private void RefreshHostHeader(AndroidRadioHost host)
    {
        var characters = host.GetCharacters();
        var activeId = host.CurrentCharacterId;
        var current = characters.FirstOrDefault(c => string.Equals(c.Id, activeId, StringComparison.OrdinalIgnoreCase))
            ?? characters.FirstOrDefault();

        _hostAvatar.CharacterId = activeId;
        _hostAvatar.Emotion = host.DjEmotion;
        _hostAvatar.IsSpeaking = host.IsTtsSpeaking;
        _hostNameText.Text = host.IsTtsSpeaking
            ? AppLanguage.T($"{host.Dj.DjName} · 播报中", $"{host.Dj.DjName} · On air")
            : host.Dj.DjName;
        var desc = AndroidRadioHost.GetCharacterDescription(current);
        _hostDescText.Text = string.IsNullOrWhiteSpace(desc)
            ? AppLanguage.T("点击切换电台主播", "Tap to switch AI host")
            : desc;
    }

    private void OpenHostPickerSheet()
    {
        if (_host is not { } host || _overlay is null)
            return;

        var activeId = host.CurrentCharacterId;
        var stack = new StackPanel { Spacing = 8 };
        foreach (var character in host.GetCharacters())
        {
            var captured = character;
            var capturedDescription = AndroidRadioHost.GetCharacterDescription(captured);
            var isSelected = string.Equals(captured.Id, activeId, StringComparison.OrdinalIgnoreCase);

            var avatarFrame = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(11),
                ClipToBounds = true,
                BorderBrush = isSelected ? _palette.BrushAccent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1),
                Child = new DjPixelAvatarView { CharacterId = captured.Id }
            };

            var nameBlock = new TextBlock
            {
                Text = captured.DisplayName,
                FontSize = 14,
                FontWeight = FontWeight.Bold,
                Foreground = isSelected ? _palette.BrushAccent : _palette.BrushTextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1
            };
            var descBlock = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(capturedDescription)
                    ? AppLanguage.T("自定义 AI 主播", "Custom AI host")
                    : capturedDescription,
                FontSize = 11.5,
                Foreground = _palette.BrushTextMuted,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2
            };
            var meta = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { nameBlock, descBlock }
            };

            var indicator = new TextBlock
            {
                Text = isSelected ? "●" : string.Empty,
                FontSize = 11,
                Foreground = _palette.BrushAccent,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = isSelected
            };

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 12,
                Children = { avatarFrame, meta, indicator }
            };
            Grid.SetColumn(avatarFrame, 0);
            Grid.SetColumn(meta, 1);
            Grid.SetColumn(indicator, 2);

            var card = new Border
            {
                Background = isSelected ? _palette.BrushWarningTint : _palette.BrushGlassCard,
                BorderBrush = isSelected ? _palette.BrushAccent : _palette.BrushGlassBorder,
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(12, 10),
                Child = row
            };
            card.Tapped += (_, _) =>
            {
                _overlay.CloseSheet();
                if (!isSelected)
                {
                    _ = host.SelectCharacterAsync(captured.Id);
                    _overlay.ShowToast(AppLanguage.T($"已切换主播：{captured.DisplayName}", $"Switched host to {captured.DisplayName}"));
                }
            };
            stack.Children.Add(card);
        }

        _overlay.ShowSheet(AppLanguage.T("选择 AI 主播", "Choose an AI Host"), stack);
    }

    private void RebuildMessages(AndroidRadioHost host)
    {
        var list = host.GetChatMessagesSnapshot();
        _clearChatBtn.IsVisible = list.Count > 0;
        var last = list.Count > 0 ? list[^1] : null;
        var styleKey = $"{AppLanguage.Current}|{_palette.Key}|{_palette.IsDark}";
        var signature = string.Join('\u0001',
            list.Count,
            last?.Id ?? string.Empty,
            last?.Timestamp.Ticks ?? 0,
            last?.Role ?? MessageRole.System,
            last?.Content?.Length ?? 0,
            last?.AuthorId ?? string.Empty,
            list.Count == 0 ? host.Dj.DjName : string.Empty,
            list.Count == 0 ? host.IsChatBusy.ToString() : string.Empty,
            styleKey);
        if (signature == _messagesSignature)
            return;
        _messagesSignature = signature;

        if (list.Count == 0)
        {
            _renderedMessageCount = 0;
            _renderedFirstMessageId = null;
            _renderedStyleKey = styleKey;
            _messagesPanel.Children.Clear();
            // 仅在对话为空时展示开场问候与快捷引导，聊起来后把屏幕全部还给对话内容
            var promptsWrap = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                ItemSpacing = 8,
                LineSpacing = 8,
                IsEnabled = !host.IsChatBusy
            };
            foreach (var (zh, en) in QuickPrompts)
            {
                var capturedZh = zh;
                var capturedEn = en;
                var chip = new Button
                {
                    Content = AppLanguage.T(capturedZh, capturedEn),
                    FontSize = 12,
                    CornerRadius = new CornerRadius(999),
                    Padding = new Thickness(13, 7),
                    Background = _palette.BrushGlassChip,
                    Foreground = _palette.BrushTextPrimary,
                    BorderBrush = _palette.BrushGlassBorder,
                    BorderThickness = new Thickness(1)
                };
                chip.Click += (_, _) => _ = SendTextAsync(AppLanguage.T(capturedZh, capturedEn));
                promptsWrap.Children.Add(chip);
            }

            var welcomeCard = new Border
            {
                Background = _palette.BrushGlassCard,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(22),
                BoxShadow = _palette.GlassShadow,
                Padding = new Thickness(16),
                Child = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = AppLanguage.T(
                                $"你好，我是 {host.Dj.DjName}。想听什么歌、或者聊聊此刻的心情，都可以直接告诉我。",
                                $"Hi, I'm {host.Dj.DjName}. Ask for a song or tell me how your day is going."),
                            Foreground = _palette.BrushTextPrimary,
                            FontSize = 13.5,
                            LineHeight = 20,
                            TextWrapping = TextWrapping.Wrap
                        },
                        promptsWrap
                    }
                }
            };
            _messagesPanel.Children.Add(welcomeCard);
            return;
        }

        // 若主题/语言未变且仅在尾部追加新消息，增量追加气泡避免长对话全量销毁重建像素头像
        var canAppend = _renderedStyleKey == styleKey &&
                        _renderedMessageCount > 0 &&
                        list.Count > _renderedMessageCount &&
                        string.Equals(list[0].Id, _renderedFirstMessageId, StringComparison.Ordinal);

        var startIndex = canAppend ? _renderedMessageCount : 0;
        if (!canAppend)
            _messagesPanel.Children.Clear();

        for (var i = startIndex; i < list.Count; i++)
            _messagesPanel.Children.Add(BuildMessageControl(host, list[i]));

        _renderedMessageCount = list.Count;
        _renderedFirstMessageId = list[0].Id;
        _renderedStyleKey = styleKey;
        _messagesScroll.ScrollToEnd();
    }

    private Control BuildMessageControl(AndroidRadioHost host, ChatMessage msg)
    {
        if (msg.Role == MessageRole.System)
        {
            return new Border
            {
                Background = _palette.BrushGlassSubtle,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 6),
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = 300,
                Child = new TextBlock
                {
                    Text = msg.Content,
                    FontSize = 11.5,
                    Foreground = _palette.BrushTextMuted,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                }
            };
        }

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
            FontSize = 13.5,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            Foreground = isUser ? _palette.BrushAccentFg : _palette.BrushTextPrimary
        };

        var contentStack = new StackPanel { Spacing = 3, Children = { header } };
        if (!string.IsNullOrWhiteSpace(msg.Content))
            contentStack.Children.Add(body);
        if (!isUser)
        {
            // 没改成的设置：一行一句，跟在回复下面
            foreach (var notice in msg.SettingNotices ?? [])
            {
                contentStack.Children.Add(new TextBlock
                {
                    Text = notice,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = _palette.BrushTextMuted
                });
            }
            if (msg.HasAppliedSettings)
                contentStack.Children.Add(BuildSettingGroup(host, msg.AppliedSettings!));
            if (msg.HasPendingSettings)
                contentStack.Children.Add(BuildSettingGroup(host, msg.PendingSettings!));
        }

        var bubble = new Border
        {
            Background = isUser ? _palette.BrushAccentGlass : _palette.BrushGlassCard,
            BorderBrush = isUser ? _palette.BrushAccent : _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            BoxShadow = _palette.GlassShadow,
            Padding = new Thickness(14, 10),
            MaxWidth = isUser ? 290 : 276,
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Child = contentStack
        };

        if (!isUser && !string.IsNullOrWhiteSpace(msg.Content))
        {
            var copyText = msg.Content;
            bubble.Tapped += (_, e) =>
            {
                // 回执与确认卡片上的按钮各管各的事，点了不算点气泡
                if (MobileOverlayHost.IsFromButton(e))
                    return;
                if (host.TryCopyClipboard("AI DJ", copyText))
                    _overlay?.ShowToast(AppLanguage.T("已复制 DJ 回复", "Copied DJ reply"));
            };
        }

        if (isUser)
            return bubble;

        var miniAvatar = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            BorderBrush = _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 0, 0),
            Child = new DjPixelAvatarView { CharacterId = msg.ResolvedAuthorId }
        };
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { miniAvatar, bubble }
        };
        Grid.SetColumn(miniAvatar, 0);
        Grid.SetColumn(bubble, 1);
        return row;
    }

    // DJ 改了设置后挂在回复下面的那一条：当场生效的列出改了什么、可以撤销；
    // 要确认的列出要改什么，点「确认修改」才生效
    private Control BuildSettingGroup(AndroidRadioHost host, ChatSettingActionGroup group)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = "⚙ " + group.HeaderText,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = _palette.BrushAccent
        });

        if (group.IsPendingConfirm || group.IsApplied)
        {
            var bullet = group.IsPendingConfirm ? "• " : string.Empty;
            foreach (var item in group.Items)
            {
                // 确认时已经被别处改成目标值的那几项没有改动可列
                if (group.IsApplied && !item.WasApplied)
                    continue;
                stack.Children.Add(new TextBlock
                {
                    Text = bullet + item.DisplayLine,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = _palette.BrushTextSecondary
                });
            }
        }
        else if (group.IsReverted)
        {
            foreach (var item in group.Items.Where(item => item.WasApplied))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "↩ " + item.RevertedLine,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = _palette.BrushTextMuted
                });
            }
        }

        if (group.HasError)
        {
            stack.Children.Add(new TextBlock
            {
                Text = group.ErrorMessage,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = _palette.BrushDanger
            });
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        if (group.IsPendingConfirm)
        {
            buttons.Children.Add(MakeSettingButton(group.CancelButtonText, accent: false, () =>
            {
                host.CancelDjSettingGroup(group);
                RebuildAllMessages();
                return Task.CompletedTask;
            }));
            buttons.Children.Add(MakeSettingButton(group.ConfirmButtonText, accent: true, async () =>
            {
                await host.ConfirmDjSettingGroupAsync(group);
                RebuildAllMessages();
            }));
        }
        else if (group.IsApplied)
        {
            buttons.Children.Add(MakeSettingButton(group.RevertButtonText, accent: false, async () =>
            {
                await host.RevertDjSettingGroupAsync(group);
                RebuildAllMessages();
            }));
        }
        if (buttons.Children.Count > 0)
            stack.Children.Add(buttons);

        return new Border
        {
            Margin = new Thickness(0, 4, 0, 0),
            Padding = new Thickness(10, 8),
            CornerRadius = new CornerRadius(12),
            Background = _palette.BrushGlassSubtle,
            BorderBrush = _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }

    private Button MakeSettingButton(string text, bool accent, Func<Task> action)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(12, 6),
            Background = accent ? _palette.BrushAccentGlass : _palette.BrushGlassChip,
            Foreground = accent ? _palette.BrushAccentFg : _palette.BrushTextSecondary,
            BorderBrush = _palette.BrushGlassBorder,
            BorderThickness = new Thickness(accent ? 0 : 1)
        };
        button.Click += async (_, _) => await action();
        return button;
    }

    // 回执与确认卡片的状态变了（确认、取消、撤销）：那一条气泡要重画，列表是只往后追加的，这里整份重建
    private void RebuildAllMessages()
    {
        _messagesSignature = null;
        Refresh();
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
