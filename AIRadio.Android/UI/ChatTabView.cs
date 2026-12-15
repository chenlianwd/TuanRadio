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
/// AI DJ 对话页签：主播切换（六位内置加自定义）、快捷点歌提示、聊天气泡与原生 AudioRecord 按住说话录音。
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
    private readonly TextBlock _voiceStatusText;
    private readonly Border _inputDock;
    private readonly SnowLineOverlay _inputSnowLine = new()
    {
        VerticalAlignment = VerticalAlignment.Top,
        Height = 32,
        Margin = new Thickness(14, -28, 14, 0),
        IsVisible = false,
    };
    private readonly TextBox _inputBox;
    private readonly Button _holdToTalkButton;
    private readonly Button _sendButton;
    private readonly DispatcherTimer _peakTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly UiLabels _labels = new();

    private AndroidRadioHost? _host;
    private IPointer? _voicePointer;
    private CancellationTokenSource? _voiceHold;
    private bool _voiceStarting;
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

        _voiceStatusText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 0)
        };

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
        _holdToTalkButton = new Button
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(12, 9),
            FontSize = 12
        };
        _labels.Register(() => _holdToTalkButton.Content = AppLanguage.T("🎙 按住", "🎙 Hold"));
        _holdToTalkButton.AddHandler(InputElement.PointerPressedEvent, OnVoicePointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _holdToTalkButton.AddHandler(InputElement.PointerReleasedEvent, (_, e) => EndVoiceHold(e.Pointer),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        _holdToTalkButton.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(_voicePointer, e.Pointer))
                CancelVoiceHold();
        };

        _sendButton = new Button
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(16, 9),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        };
        _sendButton.Click += (_, _) => _ = SendCurrentInputAsync();

        var inputGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8,
            Children = { _holdToTalkButton, _inputBox, _sendButton }
        };
        Grid.SetColumn(_holdToTalkButton, 0);
        Grid.SetColumn(_inputBox, 1);
        Grid.SetColumn(_sendButton, 2);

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

        _peakTimer.Tick += (_, _) =>
        {
            if (_host is { IsRecordingVoice: true } host)
            {
                var peakPct = Math.Clamp((int)(host.GetCurrentVoicePeakAmplitude() / 327.67), 0, 100);
                _voiceStatusText.Text = AppLanguage.T(
                    $"🎙 录音中... 音量峰值 {peakPct}%（松开结束）",
                    $"🎙 Recording... peak level {peakPct}% (release to finish)");
            }
            else
            {
                _peakTimer.Stop();
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(14, 10, 14, 12),
            Children = { personaScroller, _promptsWrap, _messagesScroll, _voiceStatusText, inputDockHost }
        };
        Grid.SetRow(personaScroller, 0);
        Grid.SetRow(_promptsWrap, 1);
        Grid.SetRow(_messagesScroll, 2);
        Grid.SetRow(_voiceStatusText, 3);
        Grid.SetRow(inputDockHost, 4);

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
        CancelVoiceHold();
        _peakTimer.Stop();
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

        _holdToTalkButton.Background = palette.BrushGlassChip;
        _holdToTalkButton.Foreground = palette.BrushTextPrimary;
        _holdToTalkButton.BorderBrush = palette.BrushGlassBorder;
        _holdToTalkButton.BorderThickness = new Thickness(1);
        _voiceStatusText.Foreground = palette.BrushAccent;
        SyncWinterSnowLine();

        RebuildPromptChips();
        Refresh();
    }

    private void SyncWinterSnowLine()
    {
        var isWinter = AndroidSpectrumStyles.IsWinterPalette(_palette.Key);
        var s = _host?.SettingsStore.Current;
        var motionEnabled = _isForeground && (s?.StarfieldEnabled ?? true) && (s?.VisualPerformanceTier ?? 0) != 3;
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

    private void OnVoicePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_host is not { } host || _voiceHold is not null || !e.GetCurrentPoint(_holdToTalkButton).Properties.IsLeftButtonPressed)
            return;

        _voiceStatusText.IsVisible = true;
        if (host.VoiceTranscriptionSettings is null)
        {
            _voiceStatusText.Text = AppLanguage.T("请先在设置中启用语音转写，也可以继续使用文字输入。",
                "Enable voice transcription in Settings first, or keep typing.");
            return;
        }
        _voicePointer = e.Pointer;
        e.Pointer.Capture(_holdToTalkButton);
        _ = BeginVoiceHoldAsync(host);
    }

    private async Task BeginVoiceHoldAsync(AndroidRadioHost host)
    {
        var hold = new CancellationTokenSource();
        _voiceHold = hold;
        _voiceStarting = true;
        _voiceStatusText.Text = AppLanguage.T("🎙 正在请求麦克风权限并启动录音...", "🎙 Requesting microphone permission and starting recording...");
        var started = false;
        try
        {
            var result = await host.StartVoiceRecordingAsync(
                capture => OnVoiceCapturedAsync(host, hold, capture), hold.Token);
            started = result.Started;
            if (hold.IsCancellationRequested)
                return;
            _voiceStatusText.Text = result.Message;
            if (started)
                _peakTimer.Start();
        }
        catch (OperationCanceledException) when (hold.IsCancellationRequested) { }
        finally
        {
            _voiceStarting = false;
            if (!started)
                FinishVoiceHold(hold);
        }
    }

    private void EndVoiceHold(IPointer pointer)
    {
        if (ReferenceEquals(_voicePointer, pointer))
        {
            ReleaseVoicePointer();
            if (_voiceStarting)
                _voiceHold?.Cancel();
            _peakTimer.Stop();
            _host?.StopVoiceRecording();
        }
    }

    internal void CancelVoiceHold()
    {
        if (_voiceHold is not { } hold)
            return;

        ReleaseVoicePointer();
        hold.Cancel();
        _voiceStatusText.Text = AppLanguage.T("已取消语音输入。", "Voice input canceled.");
        _peakTimer.Stop();
        _host?.StopVoiceRecording();
    }

    private void ReleaseVoicePointer()
    {
        var pointer = _voicePointer;
        _voicePointer = null;
        if (ReferenceEquals(pointer?.Captured, _holdToTalkButton))
            pointer!.Capture(null);
    }

    private void FinishVoiceHold(CancellationTokenSource hold)
    {
        ReleaseVoicePointer();
        _voiceHold = null;
        hold.Dispose();
    }

    private async Task OnVoiceCapturedAsync(AndroidRadioHost host, CancellationTokenSource hold, VoiceCaptureResult result)
    {
        ReleaseVoicePointer();
        _peakTimer.Stop();
        try
        {
            if (hold.IsCancellationRequested)
                return;
            if (result.Error != null)
            {
                _voiceStatusText.Text = AppLanguage.T("录音失败，请检查麦克风权限或使用文字输入。",
                    "Recording failed. Check the microphone permission or type instead.");
                return;
            }

            if (result.RecordedBytes < 9600)
            {
                _voiceStatusText.Text = AppLanguage.T("按住时间太短，请长按说话。", "That was too short. Press and hold to talk.");
                return;
            }

            _voiceStatusText.Text = AppLanguage.T("正在转写…", "Transcribing…");
            var text = await host.TranscribeVoiceAsync(result.WavFilePath, hold.Token);
            hold.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text))
            {
                _voiceStatusText.Text = AppLanguage.T("没有识别到文字，请重试。", "No speech recognized. Try again.");
                return;
            }

            var draft = _inputBox.Text;
            _inputBox.Text = string.IsNullOrWhiteSpace(draft) ? text : $"{draft.TrimEnd()} {text}";
            _inputBox.CaretIndex = _inputBox.Text.Length;
            _voiceStatusText.Text = AppLanguage.T("转写完成，确认文字后发送。", "Transcription done. Check the text and send.");
        }
        catch (OperationCanceledException) when (hold.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _voiceStatusText.Text = hold.IsCancellationRequested
                ? AppLanguage.T("已取消语音输入。", "Voice input canceled.")
                : CloudSttService.FormatFailure(ex);
        }
        finally
        {
            FinishVoiceHold(hold);
        }
    }
}
