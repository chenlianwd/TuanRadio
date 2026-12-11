using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// S3 极简电台壳界面：直连 AndroidRadioHost（AIRadio.Core + Media3），
/// 覆盖开台、精选 HTTPS 直播台、Audius 搜歌点播、Edge TTS 串场与睡眠定时闭环。
/// </summary>
public sealed class RadioShellView : UserControl
{
    private readonly TextBlock _stateBadge;
    private readonly TextBlock _titleText;
    private readonly TextBlock _artistText;
    private readonly TextBlock _metaText;
    private readonly TextBlock _djLineText;
    private readonly TextBlock _timeText;
    private readonly Button _playPauseButton;
    private readonly Button _sleepTimerButton;
    private readonly TextBox _searchBox;
    private readonly StackPanel _searchResultsPanel;
    private readonly TextBlock _logText;

    private AndroidRadioHost? _host;

    public RadioShellView()
    {
        Background = new SolidColorBrush(Color.Parse("#121418"));

        _stateBadge = new TextBlock
        {
            Text = "IDLE",
            Foreground = new SolidColorBrush(Color.Parse("#86EFAC")),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold
        };

        _titleText = new TextBlock
        {
            Text = "TuanRadio FM",
            Foreground = Brushes.White,
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            TextWrapping = TextWrapping.Wrap
        };

        _artistText = new TextBlock
        {
            Text = "等待调台或开启 AI 电台",
            Foreground = new SolidColorBrush(Color.Parse("#A1A8B3")),
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        };

        _metaText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.Parse("#93C5FD")),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };

        _timeText = new TextBlock
        {
            Text = "00:00 / 00:00",
            Foreground = new SolidColorBrush(Color.Parse("#9CA3AF")),
            FontSize = 12
        };

        _djLineText = new TextBlock
        {
            Text = "AI DJ 就绪",
            Foreground = new SolidColorBrush(Color.Parse("#FDE68A")),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };

        var startStationBtn = MakeButton("开启 AI 电台", "#1D4ED8", OnStartAiRadioClicked);
        _playPauseButton = MakeButton("播放 / 暂停", "#272B33", OnPlayPauseClicked);
        var nextBtn = MakeButton("下一首", "#272B33", OnNextClicked);
        var ttsBtn = MakeButton("Edge TTS 串场", "#0F766E", OnSpeakTestClicked);
        _sleepTimerButton = MakeButton("播完当前曲停止", "#272B33", OnToggleSleepEndOfTrackClicked);

        var controlsWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        controlsWrap.Children.Add(startStationBtn);
        controlsWrap.Children.Add(_playPauseButton);
        controlsWrap.Children.Add(nextBtn);
        controlsWrap.Children.Add(ttsBtn);
        controlsWrap.Children.Add(_sleepTimerButton);

        var stationsWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        foreach (var station in AndroidRadioHost.VerifiedHttpsStations)
        {
            var captured = station;
            stationsWrap.Children.Add(MakeButton(
                $"{captured.Name} ({captured.Genre})",
                "#1F242D",
                () => _host?.PlayCuratedStation(captured.Name, captured.StreamUrl)));
        }

        _searchBox = new TextBox
        {
            Watermark = "搜索网易云 / 酷狗 / 开放曲库...",
            MinWidth = 180
        };
        var searchBtn = MakeButton("搜索", "#374151", OnSearchClicked);
        var searchRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_searchBox, 0);
        Grid.SetColumn(searchBtn, 1);
        searchRow.Children.Add(_searchBox);
        searchRow.Children.Add(searchBtn);

        _searchResultsPanel = new StackPanel { Spacing = 6 };

        _logText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
            FontSize = 11,
            FontFamily = new FontFamily("monospace"),
            TextWrapping = TextWrapping.Wrap
        };

        var root = new StackPanel
        {
            Margin = new Thickness(16, 20, 16, 24),
            Spacing = 12
        };

        root.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1A1E26")),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 6,
                Children = { _stateBadge, _titleText, _artistText, _metaText, _timeText, _djLineText }
            }
        });

        root.Children.Add(controlsWrap);
        root.Children.Add(new TextBlock
        {
            Text = "HTTPS 精选电台（即时调台）",
            Foreground = new SolidColorBrush(Color.Parse("#CBD5E1")),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        });
        root.Children.Add(stationsWrap);
        root.Children.Add(searchRow);
        root.Children.Add(_searchResultsPanel);
        root.Children.Add(new TextBlock
        {
            Text = "核心运行日志",
            Foreground = new SolidColorBrush(Color.Parse("#CBD5E1")),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold
        });
        root.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.Parse("#0D1015")),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = _logText
        });

        Content = new ScrollViewer { Content = root };
    }

    internal void Attach(AndroidRadioHost host)
    {
        if (ReferenceEquals(_host, host))
        {
            RefreshUi();
            return;
        }

        Detach();
        _host = host;
        _host.StateUpdated += OnHostStateUpdated;
        _host.PositionUpdated += OnHostPositionUpdated;
        RefreshUi();
    }

    internal void Detach()
    {
        if (_host is { } host)
        {
            host.StateUpdated -= OnHostStateUpdated;
            host.PositionUpdated -= OnHostPositionUpdated;
            _host = null;
        }
    }

    private void OnHostStateUpdated()
    {
        Dispatcher.UIThread.Post(RefreshUi);
    }

    private void OnHostPositionUpdated()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_host is { } host)
                _timeText.Text = $"{FormatTime(host.Audio.CurrentPosition)} / {FormatTime(host.Audio.Duration)}";
        });
    }

    private void RefreshUi()
    {
        if (_host is not { } host)
            return;

        var track = host.Audio.CurrentTrack;
        _stateBadge.Text = $"STATE: {host.CurrentRadioState.ToString().ToUpperInvariant()}  |  MODE: {host.SceneMode.CurrentMode}";
        _titleText.Text = track?.Title ?? "TuanRadio FM";
        _artistText.Text = track?.Artist ?? "等待调台或开启 AI 电台";
        _metaText.Text = string.IsNullOrWhiteSpace(host.LastLiveMetadata) ? string.Empty : $"♪ {host.LastLiveMetadata}";
        _djLineText.Text = string.IsNullOrWhiteSpace(host.LastDjLine) ? "AI DJ 就绪" : $"DJ：{host.LastDjLine}";
        _timeText.Text = $"{FormatTime(host.Audio.CurrentPosition)} / {FormatTime(host.Audio.Duration)}";
        _playPauseButton.Content = host.Audio.IsPlaying ? "暂停" : "播放";
        _sleepTimerButton.Content = host.SleepTimer.Mode == SleepTimerMode.EndOfTrack
            ? "取消播完停播"
            : "播完当前曲停止";

        var logs = host.GetEventLogSnapshot();
        _logText.Text = string.Join(Environment.NewLine, logs.Reverse().Take(12));
    }

    private void OnStartAiRadioClicked()
    {
        if (_host is { } host)
            _ = host.StartAiRadioStationAsync();
    }

    private void OnPlayPauseClicked()
    {
        if (_host is not { } host)
            return;

        if (host.Audio.IsPlaying)
            host.Audio.Pause();
        else
            host.Audio.Play();
    }

    private void OnNextClicked() => _host?.Audio.Next();

    private void OnSpeakTestClicked()
    {
        if (_host is { } host)
            _ = host.SpeakTestNarrationAsync();
    }

    private void OnToggleSleepEndOfTrackClicked()
    {
        if (_host is not { } host)
            return;

        if (host.SleepTimer.Mode == SleepTimerMode.EndOfTrack)
            host.SleepTimer.CancelTimer();
        else
            host.SleepTimer.StartEndOfTrackTimer();
        RefreshUi();
    }

    private async void OnSearchClicked()
    {
        if (_host is not { } host)
            return;

        var query = _searchBox.Text;
        if (string.IsNullOrWhiteSpace(query))
            return;

        try
        {
            var results = await host.SearchOpenCatalogAsync(query);
            Dispatcher.UIThread.Post(() =>
            {
                _searchResultsPanel.Children.Clear();
                foreach (var item in results.Take(5))
                {
                    var captured = item;
                    var sourceTag = string.IsNullOrWhiteSpace(captured.Source) ? string.Empty : $"[{captured.Source}] ";
                    _searchResultsPanel.Children.Add(MakeButton(
                        $"▶ {sourceTag}{captured.Title} — {captured.Artist}",
                        "#1E293B",
                        () => _ = host.PlayOnlineTrackAsync(captured)));
                }
            });
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"Search UI action failed: {ex.GetType().Name}");
        }
    }

    private static Button MakeButton(string text, string hexBg, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Background = new SolidColorBrush(Color.Parse(hexBg)),
            Foreground = Brushes.White,
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(8)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static string FormatTime(TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
            return "00:00";
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:D2}:{value.Seconds:D2}"
            : $"{value.Minutes:D2}:{value.Seconds:D2}";
    }
}
