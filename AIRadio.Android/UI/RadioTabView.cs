using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 电台主控页签：复古双模舞台（左右滑动切歌、下拉展开整页歌词）、进度条、播控、DJ 反馈行、播客倍速、
/// AI 电台开台、场景与睡眠定时，以及未配置引导、更新与后台播放提醒横幅。
/// </summary>
public sealed class RadioTabView : UserControl
{
    private readonly Border _aiBanner;
    private readonly TextBlock _aiBannerText;
    private readonly Button _aiBannerAction;
    private readonly Button _aiBannerDismiss;

    // 发现新版本时亮起的横幅：点开去发布页自己装，可以关掉
    private readonly Border _updateBanner;
    private readonly TextBlock _updateBannerText;
    private readonly Button _updateBannerAction;
    private readonly Button _updateBannerDismiss;

    // 系统省电可能掐断后台播放时亮起的横幅：去处理，或者关掉提醒（设置页里还能找到）
    private readonly Border _batteryBanner;
    private readonly TextBlock _batteryBannerText;
    private readonly Button _batteryBannerAction;
    private readonly Button _batteryBannerDismiss;
    private bool _batteryPageFailed;

    private readonly RetroVisualStageView _stage = new();
    // 盖在页面上面的整页歌词，舞台上下拉展开
    private readonly LyricsSheetView _lyricsSheet = new();
    private readonly ScrollViewer _pageScroll = new();
    private readonly Border _nowPlayingCard;
    private readonly TextBlock _titleText;
    private readonly TextBlock _artistText;
    private readonly TextBlock _sessionError = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Image _cover = new() { Width = 56, Height = 56, Stretch = Stretch.UniformToFill, IsVisible = false };
    private byte[]? _coverBytes;
    private readonly Slider _progressSlider;
    private readonly TextBlock _elapsedText;
    private readonly TextBlock _totalText;

    private readonly Button _prevButton;
    private readonly Button _playPauseButton;
    private readonly Button _nextButton;
    private readonly Button _startStationButton;
    private readonly Button _ttsButton;
    private readonly Button _sceneButton;
    private readonly Button _sleepButton;
    private readonly Button _shuffleButton;
    private readonly Button _repeatButton;

    // 播客单集才有的一行：快退 15 秒、倍速（六档循环）、快进 30 秒
    private readonly Grid _podcastRow;
    private readonly Button _rewindButton;
    private readonly Button _playbackRateButton;
    private readonly Button _forwardButton;

    // DJ 反馈行：喜欢 / 不喜欢 / 再来类似 / 换安静一点 / 换燃一点 / 讲讲这首歌
    private readonly WrapPanel _feedbackRow;
    private readonly Button[] _feedbackButtons;
    private readonly Button _storyButton;

    private readonly Border _djCard;
    private readonly DjAvatarView _djAvatar = new() { Width = 56, Height = 56, CornerRadius = new CornerRadius(10) };
    private readonly TextBlock _djTitleText;
    private readonly TextBlock _djLineText;

    private AndroidRadioHost? _host;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "amber");
    private readonly UiLabels _labels = new();
    private bool _isUserSeeking;
    private bool _suppressSliderCallback;

    public event Action? OpenFreeAiSetupRequested;

    public RadioTabView()
    {
        _aiBannerText = MakeBannerText();
        _labels.Register(() => _aiBannerText.Text = AppLanguage.T(
            "AI DJ 尚未开启，可免费领取智谱 GLM 启用",
            "AI DJ isn't set up yet. Claim a free Zhipu GLM key to enable it."));
        _aiBannerAction = MakeBannerAction(() => AppLanguage.T("免费开启", "Set up for free"), () => OpenFreeAiSetupRequested?.Invoke());
        _aiBannerDismiss = MakeBannerDismiss(OnDismissAiBanner);
        _aiBanner = MakeBanner(_aiBannerText, _aiBannerAction, _aiBannerDismiss);

        // 文案带着版本号，在 Refresh 里现取
        _updateBannerText = MakeBannerText();
        _updateBannerAction = MakeBannerAction(() => AppLanguage.T("去下载", "Get it"), () => _host?.OpenUpdatePage());
        _updateBannerDismiss = MakeBannerDismiss(() => { if (_host is { } host) _ = host.DismissUpdateNoticeAsync(); });
        _updateBanner = MakeBanner(_updateBannerText, _updateBannerAction, _updateBannerDismiss);
        _updateBanner.IsVisible = false;

        // 文案随「刚才有没有打开设置页成功」变，在 Refresh 里现取
        _batteryBannerText = MakeBannerText();
        _batteryBannerAction = MakeBannerAction(() => AppLanguage.T("去设置", "Fix it"), OpenBatterySettings);
        _batteryBannerDismiss = MakeBannerDismiss(() => { if (_host is { } host) _ = host.DismissBackgroundPlaybackNoticeAsync(); });
        _batteryBanner = MakeBanner(_batteryBannerText, _batteryBannerAction, _batteryBannerDismiss);
        _batteryBanner.IsVisible = false;

        _stage.SpectrumStyleCycled += style =>
        {
            if (_host is { } host)
                _ = host.UpdateAppearanceAsync(spectrumStyle: style);
        };
        // 舞台上左滑下一首、右滑上一首；舞台上的按钮照常响应点按，从按钮上起手的滑动不参与
        _stage.Swiped += direction =>
        {
            if (_host is not { } host)
                return;
            if (direction < 0)
                host.Next();
            else
                host.Previous();
        };
        // 舞台上向下拉展开整页歌词。要有带时间的歌词，而且页面得在最上面：页面滚下去以后，下拉是把页面拉回来
        _stage.PulledDown += OpenLyrics;
        _stage.CanPullDown = () => _pageScroll.Offset.Y <= 0.5 && LyricsSheetLayout.CanShow(_host?.CurrentLyrics);
        _lyricsSheet.CloseRequested += () => Refresh();
        _lyricsSheet.SeekRequested += position =>
        {
            if (_host is { } host)
                SeekFromLyrics(host, position);
        };

        _titleText = new TextBlock
        {
            Text = "TuanRadio FM",
            FontSize = 19,
            FontWeight = FontWeight.Bold,
            TextWrapping = TextWrapping.Wrap
        };
        _artistText = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };

        _progressSlider = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Value = 0,
            Margin = new Thickness(0, 4, 0, 0)
        };
        _progressSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_suppressSliderCallback && _isUserSeeking)
                _elapsedText!.Text = FormatTime(TimeSpan.FromSeconds(_progressSlider.Value));
        };
        _progressSlider.PointerPressed += (_, _) => _isUserSeeking = true;
        _progressSlider.PointerReleased += (_, _) =>
        {
            if (_isUserSeeking && _host is { } host && host.Audio.Duration > TimeSpan.Zero)
                host.SeekPlayback(TimeSpan.FromSeconds(_progressSlider.Value));
            _isUserSeeking = false;
        };

        _elapsedText = new TextBlock { Text = "00:00", FontSize = 11, FontFamily = FontFamily.Parse("monospace") };
        _totalText = new TextBlock
        {
            Text = "00:00",
            FontSize = 11,
            FontFamily = FontFamily.Parse("monospace"),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var timeRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Children = { _elapsedText, _totalText }
        };
        Grid.SetColumn(_elapsedText, 0);
        Grid.SetColumn(_totalText, 1);

        _prevButton = MakeButton(() => AppLanguage.T("⏮ 上一首", "⏮ Prev"), () => _host?.Previous());
        _playPauseButton = MakeButton(() => AppLanguage.T("▶ 播放", "▶ Play"), () => _ = OnPlayPauseAsync());
        _nextButton = MakeButton(() => AppLanguage.T("下一首 ⏭", "Next ⏭"), () => _host?.Next());

        var transportGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,1.3*,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            Children = { _prevButton, _playPauseButton, _nextButton }
        };
        Grid.SetColumn(_prevButton, 0);
        Grid.SetColumn(_playPauseButton, 1);
        Grid.SetColumn(_nextButton, 2);

        _rewindButton = MakeButton(() => "-15s", () => _host?.SeekPlaybackRelative(TimeSpan.FromSeconds(-15)));
        _playbackRateButton = MakeButton(
            () => FormatPlaybackRate(_host?.Audio.PlaybackRate ?? 1.0f),
            () => { if (_host is { } host) _ = host.CyclePodcastPlaybackRateAsync(); });
        // 倍速按钮只显示档位，读屏要说出它是什么
        _labels.Register(() => AutomationProperties.SetName(_playbackRateButton, AppLanguage.T("播放倍速", "Playback speed")));
        _forwardButton = MakeButton(() => "+30s", () => _host?.SeekPlaybackRelative(TimeSpan.FromSeconds(30)));
        _podcastRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,1.3*,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            IsVisible = false,
            Children = { _rewindButton, _playbackRateButton, _forwardButton }
        };
        Grid.SetColumn(_rewindButton, 0);
        Grid.SetColumn(_playbackRateButton, 1);
        Grid.SetColumn(_forwardButton, 2);

        _feedbackButtons =
        [
            MakeFeedbackButton(() => AppLanguage.T("喜欢", "Like"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Like)),
            MakeFeedbackButton(() => AppLanguage.Get("S_Dislike"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Dislike)),
            MakeFeedbackButton(() => AppLanguage.Get("S_Similar"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Similar)),
            MakeFeedbackButton(() => AppLanguage.Get("S_Calmer"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Calmer)),
            MakeFeedbackButton(() => AppLanguage.Get("S_Energetic"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Energetic)),
            MakeFeedbackButton(() => AppLanguage.Get("S_SongStory"), () => _ = TellSongStoryAsync())
        ];
        _storyButton = _feedbackButtons[5];
        _feedbackRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6,
            Margin = new Thickness(0, 8, 0, 0),
            IsVisible = false
        };
        _feedbackRow.Children.AddRange(_feedbackButtons);

        var trackInfo = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children =
            {
                _cover, new StackPanel { Spacing = 4, Children = { _titleText, _artistText } }
            }
        };
        Grid.SetColumn(trackInfo.Children[1], 1);
        _cover.Margin = new Thickness(0, 0, 10, 0);
        _nowPlayingCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 4,
                Children = { trackInfo, _progressSlider, timeRow, transportGrid, _podcastRow, _feedbackRow, _sessionError }
            }
        };

        _startStationButton = MakeButton(() => AppLanguage.T("✦ 开启 AI 电台", "✦ Start AI Radio"), () =>
        {
            if (_host is { } h) _ = h.StartAiRadioStationAsync();
        });
        _ttsButton = MakeButton(() => AppLanguage.T("🎙 DJ 串场", "🎙 DJ interlude"), () =>
        {
            if (_host is { } h) _ = h.SpeakTestNarrationAsync();
        });
        _sceneButton = MakeButton(() => AppLanguage.T("场景：日常", "Scene: Daily"), CycleSceneMode);
        _sleepButton = MakeButton(() => AppLanguage.T("定时：关", "Sleep timer: off"), CycleSleepTimer);
        _shuffleButton = MakeButton(() => AppLanguage.T("顺序播放", "Shuffle: off"), ToggleShuffle);
        _repeatButton = MakeButton(() => AppLanguage.T("循环：电台模式", "Repeat: DJ radio"), CycleRepeat);

        var quickActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 8,
            Children = { _startStationButton, _ttsButton, _sceneButton, _sleepButton, _shuffleButton, _repeatButton }
        };

        _djTitleText = new TextBlock { Text = "AI DJ · Lumen", FontSize = 12, FontWeight = FontWeight.SemiBold };
        _djLineText = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        };
        // 左边是主播的像素头像（说话时开口、带情绪表情），右边是名字与最近一句台词
        var djCardRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
            Children = { _djAvatar, new StackPanel { Spacing = 4, Children = { _djTitleText, _djLineText } } }
        };
        Grid.SetColumn(djCardRow.Children[1], 1);
        _djCard = new Border
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 10),
            BorderThickness = new Thickness(1),
            Child = djCardRow
        };

        _pageScroll.Content = new StackPanel
        {
            Margin = new Thickness(14, 10, 14, 18),
            Spacing = 12,
            Children = { _aiBanner, _updateBanner, _batteryBanner, _stage, _nowPlayingCard, quickActions, _djCard }
        };
        Content = new Grid { Children = { _pageScroll, _lyricsSheet } };
    }

    public void Attach(AndroidRadioHost host)
    {
        _host = host;
        _stage.SetSpectrumSource(host.Spectrum);
        Refresh();
    }

    public void Detach()
    {
        _host = null;
        _lyricsSheet.Close();
        ShowCover(null);
    }

    public void SetForegroundActive(bool active)
    {
        _stage.SetForegroundActive(active);
        _djAvatar.SetForegroundActive(active);
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _stage.ApplyTheme(palette);
        _lyricsSheet.ApplyTheme(palette);

        StyleBanner(_aiBanner, _aiBannerText, palette);
        StylePrimaryButton(_aiBannerAction, palette);
        StyleSecondaryButton(_aiBannerDismiss, palette);
        StyleBanner(_updateBanner, _updateBannerText, palette);
        StylePrimaryButton(_updateBannerAction, palette);
        StyleSecondaryButton(_updateBannerDismiss, palette);
        StyleBanner(_batteryBanner, _batteryBannerText, palette);
        StylePrimaryButton(_batteryBannerAction, palette);
        StyleSecondaryButton(_batteryBannerDismiss, palette);

        _nowPlayingCard.Background = palette.BrushGlassCard;
        _nowPlayingCard.BorderBrush = palette.BrushGlassBorder;
        _nowPlayingCard.CornerRadius = new CornerRadius(24);
        _nowPlayingCard.BoxShadow = palette.GlassShadow;
        _titleText.Foreground = palette.BrushTextPrimary;
        _artistText.Foreground = palette.BrushTextSecondary;
        _sessionError.Foreground = palette.BrushTextPrimary;
        _elapsedText.Foreground = palette.BrushTextMuted;
        _totalText.Foreground = palette.BrushTextMuted;

        StyleSecondaryButton(_prevButton, palette);
        StylePrimaryButton(_playPauseButton, palette);
        StyleSecondaryButton(_nextButton, palette);
        StylePrimaryButton(_startStationButton, palette);
        StyleSecondaryButton(_ttsButton, palette);
        StyleSecondaryButton(_sceneButton, palette);
        StyleSecondaryButton(_sleepButton, palette);
        StyleSecondaryButton(_shuffleButton, palette);
        StyleSecondaryButton(_repeatButton, palette);

        StyleSecondaryButton(_rewindButton, palette);
        StyleSecondaryButton(_playbackRateButton, palette);
        StyleSecondaryButton(_forwardButton, palette);
        foreach (var button in _feedbackButtons)
            StyleSecondaryButton(button, palette);

        _djCard.Background = palette.BrushGlassCard;
        _djCard.BorderBrush = palette.BrushGlassBorder;
        _djCard.CornerRadius = new CornerRadius(22);
        _djCard.BoxShadow = palette.GlassShadow;
        _djTitleText.Foreground = palette.BrushAccent;
        _djLineText.Foreground = palette.BrushTextSecondary;
    }

    internal void ApplyLanguage()
    {
        _labels.Apply();
        _stage.ApplyLanguage();
        _lyricsSheet.ApplyLanguage();
        Refresh();
    }

    public void Refresh()
    {
        if (_host is not { } host)
            return;

        var s = host.SettingsStore.Current;
        _aiBanner.IsVisible = !host.IsAiConfigured && !s.AiSetupPromptDismissed;

        _updateBanner.IsVisible = host.ShowUpdateBanner;
        _updateBannerText.Text = host.UpdateStatusText;

        _batteryBanner.IsVisible = host.ShowBackgroundPlaybackBanner;
        if (!_batteryBanner.IsVisible)
            _batteryPageFailed = false;
        _batteryBannerText.Text = _batteryPageFailed
            ? AppLanguage.T(
                "打不开系统的省电设置页。请手动打开系统设置 → 应用 → TuanRadio → 电池，改为「不受限制」。",
                "Couldn't open the battery settings page. Open system Settings → Apps → TuanRadio → Battery yourself and set it to Unrestricted.")
            : AppLanguage.T(
                "系统省电设置可能打断后台播放，锁屏一段时间后声音会停。",
                "Battery settings may cut off background playback. Sound can stop after a while with the screen off.");

        _stage.ApplyVisualConfig(s.SpectrumStyle, s.StarfieldEnabled, s.VisualPerformanceTier);

        var track = host.Audio.CurrentTrack;
        var isPodcast = track?.IsPodcastEpisode == true;
        _podcastRow.IsVisible = isPodcast;
        _playbackRateButton.Content = FormatPlaybackRate(host.Audio.PlaybackRate);
        // 反馈只对歌曲有意义；还没开播时这一行不占地方
        _feedbackRow.IsVisible = DjFeedbackRules.IsSong(track);
        var quality = track?.DisplayQuality;
        _stage.UpdatePlaybackState(host.CurrentRadioState, host.SceneMode.CurrentMode, host.Audio.IsPlaying, quality, host.LastLiveMetadata);
        _stage.UpdateLyrics(host.CurrentLyrics, host.Audio.CurrentPosition);
        SyncLyricsSheet(host);

        _titleText.Text = track?.Title ?? "TuanRadio FM";
        ShowCover(track?.CoverArt);
        _artistText.Text = track is null
            ? AppLanguage.T("点击「开启 AI 电台」或前往「发现」选台", "Tap “Start AI Radio” or pick a station in Discover")
            : string.IsNullOrWhiteSpace(track.Album) ? track.DisplayArtist : $"{track.DisplayArtist} · {track.Album}";

        _playPauseButton.Content = host.Audio.IsPlaying ? AppLanguage.T("❚❚ 暂停", "❚❚ Pause")
            : host.CanResumePlaybackSession ? AppLanguage.T("▶ 续播", "▶ Resume") : AppLanguage.T("▶ 播放", "▶ Play");
        _sessionError.Text = host.PlaybackSessionError;
        _sessionError.IsVisible = !string.IsNullOrEmpty(_sessionError.Text);
        _startStationButton.IsEnabled = !host.IsProcessing;
        _startStationButton.Content = host.IsProcessing
            ? AppLanguage.T("调台中...", "Tuning...")
            : AppLanguage.T("✦ 开启 AI 电台", "✦ Start AI Radio");
        _ttsButton.IsEnabled = !host.IsDjInterludeBusy && !host.IsTtsSpeaking;
        _ttsButton.Content = host.IsDjInterludeBusy
            ? AppLanguage.T("合成中…", "Synthesizing…")
            : host.IsTtsSpeaking
                ? AppLanguage.T("播报中…", "Speaking…")
                : AppLanguage.T("🎙 DJ 串场", "🎙 DJ interlude");
        _sceneButton.Content = host.SceneMode.CurrentMode switch
        {
            RadioSceneMode.Focus => AppLanguage.T("场景：专注", "Scene: Focus"),
            RadioSceneMode.Sleep => AppLanguage.T("场景：伴眠", "Scene: Sleep"),
            _ => AppLanguage.T("场景：日常", "Scene: Daily")
        };
        _sleepButton.Content = host.SleepTimer.Mode switch
        {
            SleepTimerMode.Duration => AppLanguage.T(
                $"定时：{Math.Ceiling(host.SleepTimer.RemainingTime.TotalMinutes)}分",
                $"Sleep timer: {Math.Ceiling(host.SleepTimer.RemainingTime.TotalMinutes)} min"),
            SleepTimerMode.EndOfTrack => AppLanguage.T("定时：播完停", "Sleep timer: end of track"),
            _ => AppLanguage.T("定时：关", "Sleep timer: off")
        };
        _shuffleButton.Content = host.Audio.IsShuffled
            ? AppLanguage.T("随机播放", "Shuffle: on")
            : AppLanguage.T("顺序播放", "Shuffle: off");
        _repeatButton.Content = host.Audio.RepeatMode switch
        {
            "list" => AppLanguage.T("循环：列表循环", "Repeat: all"),
            "single" => AppLanguage.T("循环：单曲循环", "Repeat: one"),
            "none" => AppLanguage.T("循环：关", "Repeat: off"),
            _ => AppLanguage.T("循环：电台模式", "Repeat: DJ radio")
        };
        var djName = host.Dj.DjName;
        // 头像跟着当前主播、情绪与是否在说话走；口型的开合由头像自己按时钟画
        _djAvatar.CharacterId = host.CurrentCharacterId;
        _djAvatar.Emotion = host.DjEmotion;
        _djAvatar.IsSpeaking = host.IsTtsSpeaking;
        _djTitleText.Text = host.IsTtsSpeaking
            ? AppLanguage.T($"AI DJ · {djName}（播报中）", $"AI DJ · {djName} (on air)")
            : $"AI DJ · {djName}";
        _djLineText.Text = string.IsNullOrWhiteSpace(host.LastDjLine)
            ? AppLanguage.T("电台已就绪，随时陪伴你的每一段旋律。", "The station is ready, with you for every melody.")
            : host.LastDjLine;

        RefreshPosition();
    }

    private void ShowCover(byte[]? bytes)
    {
        if (ReferenceEquals(bytes, _coverBytes))
            return;
        _coverBytes = bytes;
        var previous = _cover.Source as Bitmap;
        _cover.Source = null;
        previous?.Dispose();
        if (bytes is not null)
        {
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                _cover.Source = Bitmap.DecodeToWidth(stream, 112);
            }
            catch (Exception)
            {
                // Malformed embedded cover art falls back to the text-only layout.
            }
        }
        _cover.IsVisible = _cover.Source is not null;
    }

    public void RefreshPosition()
    {
        if (_host is not { } host)
            return;

        var pos = host.Audio.CurrentPosition;
        var dur = host.Audio.Duration;
        var isLive = host.Audio.CurrentTrack?.IsLiveStream == true;
        var hasDuration = !isLive && dur > TimeSpan.Zero;

        _stage.UpdatePosition(pos);
        _lyricsSheet.UpdatePosition(pos);
        if (_isUserSeeking)
            return;

        _suppressSliderCallback = true;
        try
        {
            _progressSlider.IsEnabled = hasDuration && !host.CanResumePlaybackSession;
            _progressSlider.Maximum = hasDuration ? Math.Max(1, dur.TotalSeconds) : 1;
            _progressSlider.Value = hasDuration ? Math.Clamp(pos.TotalSeconds, 0, _progressSlider.Maximum) : 0;
            _elapsedText.Text = FormatTime(pos);
            _totalText.Text = isLive ? "LIVE" : hasDuration ? FormatTime(dur) : "--:--";
        }
        finally
        {
            _suppressSliderCallback = false;
        }
    }

    public void RefreshLyrics()
    {
        if (_host is not { } host)
            return;
        _stage.UpdateLyrics(host.CurrentLyrics, host.Audio.CurrentPosition);
        // 刚取到歌词时整页正开着的情况也归这里：换了歌词就重建
        SyncLyricsSheet(host);
    }

    // 整页歌词开着的时候跟着歌词走：换了歌词就重建，换到没有歌词的曲目就收起（留着也是空的）
    private void SyncLyricsSheet(AndroidRadioHost host)
    {
        if (!_lyricsSheet.IsOpen)
            return;
        var lyrics = host.CurrentLyrics;
        if (!LyricsSheetLayout.CanShow(lyrics))
        {
            _lyricsSheet.Close();
            return;
        }
        var track = host.Audio.CurrentTrack;
        _lyricsSheet.Update(lyrics!, track?.Title ?? string.Empty, track?.DisplayArtist ?? string.Empty);
    }

    // 舞台上向下拉：有带时间的歌词才展开，展开后先点亮唱到的那一行
    private void OpenLyrics()
    {
        if (_host is not { } host || host.CurrentLyrics is not { } lyrics || !LyricsSheetLayout.CanShow(lyrics))
            return;
        var track = host.Audio.CurrentTrack;
        _lyricsSheet.Open(lyrics, track?.Title ?? string.Empty, track?.DisplayArtist ?? string.Empty);
        _lyricsSheet.UpdatePosition(host.Audio.CurrentPosition);
    }

    // 点一行就从那一行接着唱。直播流、没有时长的、等用户点了才续播的都不能拖，与进度条一致
    private static void SeekFromLyrics(AndroidRadioHost host, TimeSpan position)
    {
        var isLive = host.Audio.CurrentTrack?.IsLiveStream == true;
        if (isLive || host.Audio.Duration <= TimeSpan.Zero || host.CanResumePlaybackSession)
            return;
        host.SeekPlayback(position);
    }

    private async Task OnPlayPauseAsync()
    {
        if (_host is not { } host)
            return;
        if (host.Audio.IsPlaying)
            host.Pause();
        else
            await host.PlayAsync();
    }

    private void CycleSceneMode()
    {
        if (_host is not { } host)
            return;
        var next = host.SceneMode.CurrentMode switch
        {
            RadioSceneMode.Default => RadioSceneMode.Focus,
            RadioSceneMode.Focus => RadioSceneMode.Sleep,
            _ => RadioSceneMode.Default
        };
        host.SceneMode.SetManualMode(next == RadioSceneMode.Default ? null : next);
        Refresh();
    }

    private void CycleSleepTimer()
    {
        if (_host is not { } host)
            return;

        if (host.SleepTimer.Mode == SleepTimerMode.Disabled)
            host.SleepTimer.StartDurationTimer(TimeSpan.FromMinutes(15));
        else if (host.SleepTimer.Mode == SleepTimerMode.Duration && host.SleepTimer.RemainingTime <= TimeSpan.FromMinutes(16))
            host.SleepTimer.StartDurationTimer(TimeSpan.FromMinutes(30));
        else if (host.SleepTimer.Mode == SleepTimerMode.Duration)
            host.SleepTimer.StartEndOfTrackTimer();
        else
            host.SleepTimer.CancelTimer();
        Refresh();
    }

    private void ToggleShuffle()
    {
        if (_host is not { } host)
            return;
        host.TogglePlaybackShuffle();
        Refresh();
    }

    // 循环模式四档循环；命令在主线程排队执行，文案随下一次状态刷新换过来
    private void CycleRepeat()
    {
        if (_host is not { } host)
            return;
        host.CyclePlaybackRepeat();
        Refresh();
    }

    private void OnDismissAiBanner()
    {
        if (_host is { } host)
            _ = host.UpdateAppearanceAsync(dismissAiBanner: true);
    }

    // 横幅上的「去设置」：先试系统的白名单对话框，不行一路退到应用信息页；哪一页都打不开就把话说明白
    private void OpenBatterySettings()
    {
        if (_host is not { } host)
            return;
        _batteryPageFailed = !host.TryOpenBackgroundPlaybackPage(BackgroundPlaybackPage.BatteryOptimizationRequest);
        Refresh();
    }

    // 故事要等大模型写完，期间按钮先按下不表，免得连点出两段
    private async Task TellSongStoryAsync()
    {
        if (_host is not { } host)
            return;

        _storyButton.IsEnabled = false;
        try
        {
            await host.TellSongStoryAsync();
        }
        finally
        {
            _storyButton.IsEnabled = true;
        }
    }

    // 顶部横幅共用的样子：一句话、一个动作、一个关闭
    private static TextBlock MakeBannerText() => new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private Button MakeBannerAction(Func<string> text, Action onClick)
    {
        var button = MakeButton(text, onClick);
        button.Padding = new Thickness(10, 5);
        return button;
    }

    private Button MakeBannerDismiss(Action onClick)
    {
        var button = MakeButton(() => "×", onClick);
        button.Padding = new Thickness(8, 4);
        return button;
    }

    private static Border MakeBanner(TextBlock text, Button action, Button dismiss)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 6,
            Children = { text, action, dismiss }
        };
        Grid.SetColumn(text, 0);
        Grid.SetColumn(action, 1);
        Grid.SetColumn(dismiss, 2);
        return new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 8),
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    private static void StyleBanner(Border banner, TextBlock text, AndroidThemePalette p)
    {
        banner.Background = p.BrushWarningTint;
        banner.BorderBrush = p.BrushGlassBorder;
        banner.CornerRadius = new CornerRadius(20);
        banner.BoxShadow = p.GlassShadow;
        text.Foreground = p.BrushTextPrimary;
    }

    // 反馈行的按钮比播控按钮矮一档，六个才排得下
    private Button MakeFeedbackButton(Func<string> text, Action onClick)
    {
        var button = MakeButton(text, onClick);
        button.Padding = new Thickness(12, 7);
        button.FontSize = 12;
        return button;
    }

    // 与桌面端的写法一致：1.0x、1.25x、2.0x
    private static string FormatPlaybackRate(float rate)
        => rate.ToString("0.0#", CultureInfo.InvariantCulture) + "x";

    private Button MakeButton(Func<string> text, Action onClick)
    {
        var btn = new Button
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(14, 9),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            FontSize = 13,
            FontWeight = FontWeight.Medium
        };
        btn.Click += (_, _) => onClick();
        _labels.Register(() => btn.Content = text());
        return btn;
    }

    private static void StylePrimaryButton(Button btn, AndroidThemePalette p)
    {
        btn.Background = p.BrushAccentGlass;
        btn.Foreground = p.BrushAccentFg;
        btn.BorderThickness = new Thickness(0);
    }

    private static void StyleSecondaryButton(Button btn, AndroidThemePalette p)
    {
        btn.Background = p.BrushGlassChip;
        btn.Foreground = p.BrushTextPrimary;
        btn.BorderBrush = p.BrushGlassBorder;
        btn.BorderThickness = new Thickness(1);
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
