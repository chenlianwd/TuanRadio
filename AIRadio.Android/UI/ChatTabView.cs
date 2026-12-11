using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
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
/// AI DJ 对话页签：6 位预设主播切换、快捷点歌提示、聊天气泡与原生 AudioRecord 按住说话录音。
/// </summary>
public sealed class ChatTabView : UserControl
{
    private static readonly string[] QuickPrompts =
    [
        "放首适合现在听的歌",
        "讲讲正在放的这首歌",
        "推荐一首爵士音乐",
        "聊聊天吧"
    ];

    private readonly StackPanel _personaRow;
    private readonly StackPanel _messagesPanel;
    private readonly ScrollViewer _messagesScroll;
    private readonly TextBlock _voiceStatusText;
    private readonly TextBox _inputBox;
    private readonly Button _holdToTalkButton;
    private readonly Button _sendButton;
    private readonly DispatcherTimer _peakTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };

    private AndroidRadioHost? _host;
    private IPointer? _voicePointer;
    private CancellationTokenSource? _voiceHold;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "amber");

    public ChatTabView()
    {
        _personaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var personaScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _personaRow
        };

        var promptsWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        foreach (var prompt in QuickPrompts)
        {
            var captured = prompt;
            var chip = new Button
            {
                Content = captured,
                FontSize = 11,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 5)
            };
            chip.Click += (_, _) => _ = SendTextAsync(captured);
            promptsWrap.Children.Add(chip);
        }

        _messagesPanel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4) };
        _messagesScroll = new ScrollViewer { Content = _messagesPanel };

        _voiceStatusText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 11,
            IsVisible = false,
            Margin = new Thickness(4, 0)
        };

        _inputBox = new TextBox
        {
            Watermark = "和 AI DJ 聊天或点歌...",
            MinHeight = 40
        };
        _holdToTalkButton = new Button
        {
            Content = "🎙 按住说话",
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 9),
            FontSize = 12
        };
        _holdToTalkButton.AddHandler(InputElement.PointerPressedEvent, OnVoicePointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _holdToTalkButton.AddHandler(InputElement.PointerReleasedEvent, (_, e) => EndVoiceHold(e.Pointer),
            RoutingStrategies.Bubble, handledEventsToo: true);
        _holdToTalkButton.PointerCaptureLost += (_, e) => EndVoiceHold(e.Pointer);

        _sendButton = new Button
        {
            Content = "发送",
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 9),
            FontSize = 13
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

        _peakTimer.Tick += (_, _) =>
        {
            if (_host is { IsRecordingVoice: true } host)
            {
                var peakPct = Math.Clamp((int)(host.GetCurrentVoicePeakAmplitude() / 327.67), 0, 100);
                _voiceStatusText.Text = $"🎙 录音中... 音量峰值 {peakPct}%（松开结束）";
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
            Children = { personaScroller, promptsWrap, _messagesScroll, _voiceStatusText, inputGrid }
        };
        Grid.SetRow(personaScroller, 0);
        Grid.SetRow(promptsWrap, 1);
        Grid.SetRow(_messagesScroll, 2);
        Grid.SetRow(_voiceStatusText, 3);
        Grid.SetRow(inputGrid, 4);

        Content = root;
    }

    public void Attach(AndroidRadioHost host)
    {
        if (_host != null)
            _host.VoiceCaptured -= OnVoiceCaptured;
        _host = host;
        _host.VoiceCaptured += OnVoiceCaptured;
        Refresh();
    }

    public void Detach()
    {
        CancelVoiceHold();
        if (_host != null)
            _host.VoiceCaptured -= OnVoiceCaptured;
        _peakTimer.Stop();
        _host = null;
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _sendButton.Background = palette.BrushAccent;
        _sendButton.Foreground = palette.BrushAccentFg;
        _sendButton.BorderThickness = new Thickness(0);

        _holdToTalkButton.Background = palette.BrushElevated;
        _holdToTalkButton.Foreground = palette.BrushTextPrimary;
        _holdToTalkButton.BorderBrush = palette.BrushBorder;
        _holdToTalkButton.BorderThickness = new Thickness(1);
        _voiceStatusText.Foreground = palette.BrushAccent;

        Refresh();
    }

    public void Refresh()
    {
        if (_host is not { } host)
            return;

        RebuildPersonaChips(host);
        RebuildMessages(host);
        _sendButton.IsEnabled = !host.IsChatBusy;
        _sendButton.Content = host.IsChatBusy ? "..." : "发送";
    }

    private void RebuildPersonaChips(AndroidRadioHost host)
    {
        _personaRow.Children.Clear();
        var activeId = host.CurrentCharacterId;
        foreach (var preset in CharacterProfile.Presets)
        {
            var isSelected = string.Equals(preset.Id, activeId, StringComparison.OrdinalIgnoreCase);
            var capturedId = preset.Id;
            var btn = new Button
            {
                Content = isSelected ? $"● {preset.DisplayName}" : preset.DisplayName,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(12, 6),
                FontSize = 12,
                Background = isSelected ? _palette.BrushAccent : _palette.BrushSurface,
                Foreground = isSelected ? _palette.BrushAccentFg : _palette.BrushTextPrimary,
                BorderBrush = isSelected ? _palette.BrushAccent : _palette.BrushBorder,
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
                Background = _palette.BrushSurface,
                BorderBrush = _palette.BrushBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14),
                Child = new TextBlock
                {
                    Text = $"你好，我是 {host.Dj.DjName}。你可以直接输入想听的歌、聊聊心情，或者按住麦克风按钮录音。",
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
                Background = isUser ? _palette.BrushAccent : _palette.BrushSurface,
                BorderBrush = isUser ? _palette.BrushAccent : _palette.BrushBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8),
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
        var text = _inputBox.Text;
        if (string.IsNullOrWhiteSpace(text))
            return;
        _inputBox.Text = string.Empty;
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
        if (_host is not { } host || _voicePointer is not null || !e.GetCurrentPoint(_holdToTalkButton).Properties.IsLeftButtonPressed)
            return;

        _voicePointer = e.Pointer;
        e.Pointer.Capture(_holdToTalkButton);
        _ = BeginVoiceHoldAsync(host);
    }

    private async Task BeginVoiceHoldAsync(AndroidRadioHost host)
    {
        using var hold = new CancellationTokenSource();
        _voiceHold = hold;
        _voiceStatusText.IsVisible = true;
        _voiceStatusText.Text = "🎙 正在请求麦克风权限并启动录音...";
        try
        {
            var (started, message) = await host.StartVoiceRecordingAsync(hold.Token);
            if (hold.IsCancellationRequested)
                return;
            _voiceStatusText.Text = message;
            if (started)
                _peakTimer.Start();
        }
        catch (OperationCanceledException) when (hold.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_voiceHold, hold))
                _voiceHold = null;
        }
    }

    private void EndVoiceHold(IPointer pointer)
    {
        if (ReferenceEquals(_voicePointer, pointer))
            CancelVoiceHold();
    }

    internal void CancelVoiceHold()
    {
        var pointer = _voicePointer;
        if (pointer is null)
            return;

        _voicePointer = null;
        if (_voiceHold is { } hold)
        {
            hold.Cancel();
            _voiceStatusText.Text = "按住麦克风按钮开始录音。";
        }
        if (ReferenceEquals(pointer.Captured, _holdToTalkButton))
            pointer.Capture(null);
        _peakTimer.Stop();
        _host?.StopVoiceRecording();
    }

    private void OnVoiceCaptured(VoiceCaptureResult result)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _peakTimer.Stop();
            _voiceStatusText.IsVisible = true;
            if (result.Error != null)
            {
                _voiceStatusText.Text = $"录音失败：{result.Error.Message}";
                return;
            }
            var seconds = result.RecordedBytes / 32000.0;
            _voiceStatusText.Text = seconds < 0.3
                ? "按住时间太短，请长按说话。"
                : $"已录制 {seconds:0.1}s 16kHz 音频（峰值 {result.PeakAmplitude}，离线语音转写模型待后续接入）。";
        });
    }
}
