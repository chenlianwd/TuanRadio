using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Views;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;
using Path = Avalonia.Controls.Shapes.Path;
using Track = AIRadio.Desktop.Models.Track;

namespace AIRadio.Android.UI;

/// <summary>
/// 电台主控页签：三区极简布局——复古双模高刷舞台（左右滑动切歌、下拉展开整页歌词）、
/// 统一播控卡（5 键图标播控 + 快捷喜欢 + 可折叠调台与 DJ 反馈抽屉）、AI DJ 主播陪伴卡。
/// </summary>
public sealed class RadioTabView : UserControl
{
    // 24x24 矢量单色图标，避免系统彩色 Emoji 破坏质感
    private static readonly Geometry PlayGeometry = StreamGeometry.Parse("M8,5.14 L19,12 L8,18.86 Z");
    private static readonly Geometry PauseGeometry = StreamGeometry.Parse("M6.5,5 H10.5 V19 H6.5 Z M13.5,5 H17.5 V19 H13.5 Z");
    private static readonly Geometry PrevGeometry = StreamGeometry.Parse("M6,6 H8 V18 H6 Z M9.5,12 L18,6 V18 Z");
    private static readonly Geometry NextGeometry = StreamGeometry.Parse("M16,6 H18 V18 H16 Z M6,6 L14.5,12 L6,18 Z");
    private static readonly Geometry RepeatGeometry = StreamGeometry.Parse("M7,7 H17 V10 L21,6 L17,2 V5 H5 V11 H7 V7 Z M17,17 H7 V14 L3,18 L7,22 V19 H19 V13 H17 V17 Z");
    private static readonly Geometry ShuffleGeometry = StreamGeometry.Parse("M10.59,9.17 L5.41,4 L4,5.41 L9.17,10.58 L10.59,9.17 Z M14.5,4 L16.54,6.04 L4,18.59 L5.41,20 L17.96,7.46 L20,9.5 V4 H14.5 Z M14.83,13.41 L13.42,14.82 L16.55,17.95 L14.5,20 H20 V14.5 L17.96,16.54 L14.83,13.41 Z");
    private static readonly Geometry HeartGeometry = StreamGeometry.Parse("M12,21.35 L10.55,20.03 C5.4,15.36 2,12.28 2,8.5 C2,5.42 4.42,3 7.5,3 C9.24,3 10.91,3.81 12,5.09 C13.09,3.81 14.76,3 16.5,3 C19.58,3 22,5.42 22,8.5 C22,12.28 18.6,15.36 13.45,20.04 L12,21.35 Z");
    private static readonly Geometry HeartOutlineGeometry = StreamGeometry.Parse("M16.5,3 C14.76,3 13.09,3.81 12,5.09 C10.91,3.81 9.24,3 7.5,3 C4.42,3 2,5.42 2,8.5 C2,12.28 5.4,15.36 10.55,20.04 L12,21.35 L13.45,20.03 C18.6,15.36 22,12.28 22,8.5 C22,5.42 19.58,3 16.5,3 Z M12.1,18.55 L12,18.65 L11.9,18.55 C7.14,14.24 4,11.39 4,8.5 C4,6.5 5.5,5 7.5,5 C9.04,5 10.54,5.99 11.07,7.36 H12.94 C13.46,5.99 14.96,5 16.5,5 C18.5,5 20,6.5 20,8.5 C20,11.39 16.86,14.24 12.1,18.55 Z");
    private static readonly Geometry LoadingArcGeometry = StreamGeometry.Parse("M12,3 A9,9 0 1,1 3,12");
    private static readonly Geometry QueueGeometry = StreamGeometry.Parse("M3,6 H17 V8 H3 V6 Z M3,11 H17 V13 H3 V11 Z M3,16 H13 V18 H3 V16 Z M16,15 L21,18 L16,21 V15 Z");
    private static readonly Geometry LyricsGeometry = StreamGeometry.Parse("M4,5 H20 V7 H4 V5 Z M4,10 H16 V12 H4 V10 Z M4,15 H18 V17 H4 V15 Z M4,20 H12 V22 H4 V20 Z");
    private static readonly Geometry TuneGeometry = StreamGeometry.Parse("M3,17 V19 H9 V17 H3 Z M3,5 V7 H13 V5 H3 Z M13,21 V19 H21 V17 H13 V15 H11 V21 H13 Z M7,9 V11 H3 V13 H7 V15 H9 V9 H7 Z M21,13 V11 H11 V13 H21 Z M15,9 H17 V7 H21 V5 H17 V3 H15 V9 Z");
    private static readonly Geometry ChevronRightGeometry = StreamGeometry.Parse("M9.29,6.71 L14.59,12 L9.29,17.29 L10.71,18.71 L17.41,12 L10.71,5.29 Z");

    private readonly Border _aiBanner;
    private readonly TextBlock _aiBannerText;
    private readonly Button _aiBannerAction;
    private readonly Button _aiBannerDismiss;

    // 发现新版本时亮起的横幅：点开去发布页自己装，可以关掉
    private readonly Border _updateBanner;
    private readonly TextBlock _updateBannerText;
    private readonly Button _updateBannerAction;
    private readonly Button _updateBannerDismiss;

    private readonly RetroVisualStageView _stage = new();
    // 盖在页面上面的整页歌词，舞台上下拉展开
    private readonly LyricsSheetView _lyricsSheet = new();
    private readonly ScrollViewer _pageScroll = new();
    private readonly Border _nowPlayingCard;
    private readonly Border _coverFrame;
    private readonly Image _cover = new() { Width = 56, Height = 56, Stretch = Stretch.UniformToFill };
    private readonly TextBlock _titleText;
    private readonly TextBlock _artistText;
    private readonly WrapPanel _attributionRow = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4, IsVisible = false };
    private readonly Button _attributionLinkButton = new() { Padding = new Thickness(8, 3), FontSize = 11, CornerRadius = new CornerRadius(999), BorderThickness = new Thickness(1), IsVisible = false };
    private readonly Button _licenseLinkButton = new() { Padding = new Thickness(8, 3), FontSize = 11, CornerRadius = new CornerRadius(999), BorderThickness = new Thickness(1), IsVisible = false };
    private string? _currentAttributionUrl;
    private string? _currentLicenseUrl;
    private readonly TextBlock _sessionError = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private byte[]? _coverBytes;
    private readonly Slider _progressSlider;
    private readonly SleighProgressOverlay _winterSleighOverlay = new()
    {
        VerticalAlignment = VerticalAlignment.Top,
        Height = 22,
        Margin = new Thickness(8, 2, 8, 0),
        IsVisible = false,
    };
    private readonly TextBlock _elapsedText;
    private readonly TextBlock _totalText;

    // 快捷图标：喜欢、整页歌词、播放队列、展开/收起调台抽屉
    private readonly Button _likeQuickButton;
    private readonly PathIcon _likeQuickIcon;
    private readonly Button _lyricsQuickButton;
    private readonly TextBlock _lyricsQuickLabel;
    private readonly Button _queueQuickButton;
    private readonly TextBlock _queueQuickLabel;
    private readonly Button _drawerToggleButton;
    private readonly TextBlock _drawerToggleLabel;

    // 5 键单行图标播控：循环 / 上一首 / 播放暂停 / 下一首 / 随机（圆心严格水平对齐）
    private readonly Button _repeatIconButton;
    private readonly TextBlock _repeatBadgeText;
    private readonly TextBlock _repeatModeLabel;
    private readonly Button _prevButton;
    private readonly Button _playPauseButton;
    private readonly PathIcon _playPauseIcon;
    private readonly Path _loadingSpinner;
    private readonly RotateTransform _spinnerRotate = new(0);
    private readonly DispatcherTimer _spinnerTimer;
    private readonly Button _nextButton;
    private readonly Button _shuffleIconButton;
    private readonly TextBlock _shuffleModeLabel;

    // 播客单集才有的一行：快退 15 秒、倍速（六档循环）、快进 30 秒
    private readonly Grid _podcastRow;
    private readonly Button _rewindButton;
    private readonly Button _playbackRateButton;
    private readonly Button _forwardButton;

    // 可折叠调台与 DJ 反馈抽屉（默认收起，保持主界面干净）
    private readonly StackPanel _controlsDrawer = new() { Spacing = 6, IsVisible = false };
    private readonly Border _drawerDivider;
    private readonly TextBlock _drawerModesLabel;
    private readonly TextBlock _drawerFeedbackLabel;
    private readonly Button _sceneButton;
    private readonly Button _sleepButton;
    private readonly WrapPanel _feedbackRow;
    private readonly Button[] _feedbackButtons;
    private readonly Button _storyButton;

    // AI DJ 陪伴卡片：头像 + 主播台词 + 右侧跳转箭头（点击进入 AI DJ 对话）
    private readonly Border _djCard;
    private readonly DjAvatarView _djAvatar = new() { Width = 50, Height = 50, CornerRadius = new CornerRadius(12) };
    private readonly TextBlock _djTitleText;
    private readonly TextBlock _djLineText;
    private readonly PathIcon _djChevron;

    private AndroidRadioHost? _host;
    private MobileOverlayHost? _overlay;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");
    private readonly UiLabels _labels = new();
    private readonly ProgressSeekGesture _seekGesture;
    private readonly TranslateTransform _seekOffset = new() { Y = -6 };
    private readonly TextBlock _seekTime = new()
    {
        FontSize = 13, FontWeight = FontWeight.Bold, TextAlignment = TextAlignment.Center
    };
    private readonly Border _seekPreview;
    private bool _drawerExpanded;
    private bool _queueSheetOpen;
    internal const int QueuePageSize = 40;
    private int? _queuePageStart;
    private string? _queueSheetSignature;
    private bool _isForeground = true;
    private int _foregroundVersion;
    private string? _lastTrackKey;

    public event Action? OpenFreeAiSetupRequested;
    internal event Action? StationUnavailable;
    internal event Action<LegacyTrackMatch>? RematchRequested;
    public event Action? OpenChatRequested;
    internal event Action? BackStateChanged;
    internal bool CanHandleBack => _lyricsSheet.IsOpen;

    internal void SetOverlay(MobileOverlayHost overlay) => _overlay = overlay;

    public RadioTabView()
    {
        _aiBannerText = MakeBannerText();
        _labels.Register(() => _aiBannerText.Text = AppLanguage.T(
            "AI DJ 尚未开启，可免费领取智谱 GLM 启用",
            "AI DJ isn't set up yet. Claim a free Zhipu GLM key to enable it."));
        _aiBannerAction = MakeBannerAction(() => AppLanguage.T("免费开启", "Set up for free"), () => OpenFreeAiSetupRequested?.Invoke());
        _aiBannerDismiss = MakeBannerDismiss(OnDismissAiBanner);
        _aiBanner = MakeBanner(_aiBannerText, _aiBannerAction, _aiBannerDismiss);

        _updateBannerText = MakeBannerText();
        _updateBannerAction = MakeBannerAction(() => _host?.UpdateActionLabel ?? string.Empty, () => _ = RunUpdateActionAsync());
        _updateBannerDismiss = MakeBannerDismiss(() => { if (_host is { } host) _ = host.DismissUpdateNoticeAsync(); });
        _updateBanner = MakeBanner(_updateBannerText, _updateBannerAction, _updateBannerDismiss);
        _updateBanner.IsVisible = false;
        // 点横幅的文字看更新内容；「更新」（随进展变成 安装 / 去设置 / 重试）与「×」是按钮，各走各的
        _updateBanner.Tapped += (_, e) =>
        {
            if (!MobileOverlayHost.IsFromButton(e))
                ShowUpdateDetails();
        };

        _stage.SpectrumStyleCycled += style =>
        {
            if (_host is { } host)
                _ = host.UpdateAppearanceAsync(spectrumStyle: style);
        };
        _stage.Swiped += direction =>
        {
            if (_host is not { } host)
                return;
            if (direction < 0)
                host.Next();
            else
                host.Previous();
        };
        _stage.PulledDown += OpenLyrics;
        _stage.CanPullDown = () => _pageScroll.Offset.Y <= 0.5 && LyricsSheetLayout.CanShow(_host?.CurrentLyrics);
        _lyricsSheet.CloseRequested += () =>
        {
            SyncStageActive();
            BackStateChanged?.Invoke();
            Refresh();
        };
        _lyricsSheet.SeekRequested += position =>
        {
            if (_host is { } host)
                SeekFromLyrics(host, position);
        };
        _lyricsSheet.PreviousRequested += () => { AndroidHaptics.Tap(); _host?.Previous(); };
        _lyricsSheet.PlayPauseRequested += () => { AndroidHaptics.Tap(); _ = OnPlayPauseAsync(); };
        _lyricsSheet.NextRequested += () => { AndroidHaptics.Tap(); _host?.Next(); };

        _coverFrame = new Border
        {
            Width = 56,
            Height = 56,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 12, 0),
            IsVisible = false,
            Child = _cover
        };

        _titleText = new TextBlock
        {
            Text = "TuanRadio FM",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _artistText = new TextBlock
        {
            FontSize = 13,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _likeQuickIcon = new PathIcon
        {
            Data = HeartOutlineGeometry,
            Width = 19,
            Height = 19,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _likeQuickButton = new Button
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = _likeQuickIcon,
            IsVisible = false
        };
        _likeQuickButton.Click += (_, _) => _ = OnToggleFavoriteAsync();
        _labels.Register(() => AutomationProperties.SetName(_likeQuickButton, AppLanguage.T("收藏 / 喜欢这首歌", "Favorite / like this track")));

        _lyricsQuickButton = MakeIconButton(LyricsGeometry, 17, 38, OpenLyrics);
        _lyricsQuickLabel = MakeUtilityLabel();
        _lyricsQuickLabel.Tapped += (_, _) => OpenLyrics();
        _labels.Register(() =>
        {
            var label = AppLanguage.T("歌词", "Lyrics");
            _lyricsQuickLabel.Text = label;
            AutomationProperties.SetName(_lyricsQuickButton, AppLanguage.T("整页歌词", "Full-screen lyrics"));
        });

        _drawerToggleButton = MakeIconButton(TuneGeometry, 17, 38, () =>
        {
            AndroidHaptics.Tick();
            _drawerExpanded = !_drawerExpanded;
            _controlsDrawer.IsVisible = _drawerExpanded;
            UpdateHeaderIconStyles();
        });
        _drawerToggleLabel = MakeUtilityLabel();
        _drawerToggleLabel.Tapped += (_, _) =>
        {
            AndroidHaptics.Tick();
            _drawerExpanded = !_drawerExpanded;
            _controlsDrawer.IsVisible = _drawerExpanded;
            UpdateHeaderIconStyles();
        };
        _labels.Register(() =>
        {
            _drawerToggleLabel.Text = AppLanguage.T("调台", "Tune");
            AutomationProperties.SetName(_drawerToggleButton, AppLanguage.T("调台与 DJ 互动", "Radio modes and DJ feedback"));
        });

        _queueQuickButton = MakeIconButton(QueueGeometry, 17, 38, OpenQueueSheet);
        _queueQuickLabel = MakeUtilityLabel();
        _queueQuickLabel.Tapped += (_, _) => OpenQueueSheet();
        _labels.Register(() =>
        {
            AutomationProperties.SetName(_queueQuickButton, AppLanguage.T("播放队列", "Play queue"));
            UpdateQueueLabel();
        });

        var headerActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            Children = { _likeQuickButton }
        };

        // 播控区下方的三栏快捷工具条（歌词 / 调台 / 队列），统一带微标签且无歌词时置灰占位保持左右对称
        var lyricsSlot = MakeUtilitySlot(_lyricsQuickButton, _lyricsQuickLabel);
        var drawerSlot = MakeUtilitySlot(_drawerToggleButton, _drawerToggleLabel);
        var queueSlot = MakeUtilitySlot(_queueQuickButton, _queueQuickLabel);
        var utilityStrip = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            Margin = new Thickness(4, 4, 4, 0),
            Children = { lyricsSlot, drawerSlot, queueSlot }
        };
        Grid.SetColumn(lyricsSlot, 0);
        Grid.SetColumn(drawerSlot, 1);
        Grid.SetColumn(queueSlot, 2);

        _attributionLinkButton.Click += (_, _) =>
        {
            if (_host is { } h && _currentAttributionUrl is { } url)
                h.ExternalLauncher.TryOpenUrl(url);
        };
        _licenseLinkButton.Click += (_, _) =>
        {
            if (_host is { } h && _currentLicenseUrl is { } url)
                h.ExternalLauncher.TryOpenUrl(url);
        };
        _attributionRow.Children.Add(_attributionLinkButton);
        _attributionRow.Children.Add(_licenseLinkButton);

        var titleStack = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _titleText, _artistText, _attributionRow }
        };
        var trackInfo = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Children = { _coverFrame, titleStack, headerActions }
        };
        Grid.SetColumn(_coverFrame, 0);
        Grid.SetColumn(titleStack, 1);
        Grid.SetColumn(headerActions, 2);

        _elapsedText = new TextBlock { Text = "00:00", FontSize = 11, FontFamily = FontFamily.Parse("monospace") };
        _totalText = new TextBlock
        {
            Text = "00:00",
            FontSize = 11,
            FontFamily = FontFamily.Parse("monospace"),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _progressSlider = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            Value = 0,
            Margin = new Thickness(0, 6, 0, 0)
        };
        _seekGesture = new ProgressSeekGesture(_progressSlider, SeekableTrack, UpdateSliderFromPointer, FinishSeek);

        _seekPreview = new Border
        {
            Width = 82, Height = 24,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            IsVisible = false, IsHitTestVisible = false,
            RenderTransform = _seekOffset,
            Child = _seekTime
        };
        _seekTime.VerticalAlignment = VerticalAlignment.Center;
        var progressHost = new Grid
        {
            ClipToBounds = false,
            Children = { _progressSlider, _winterSleighOverlay, _seekPreview }
        };

        var timeRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Margin = new Thickness(2, -4, 2, 0),
            Children = { _elapsedText, _totalText }
        };
        Grid.SetColumn(_elapsedText, 0);
        Grid.SetColumn(_totalText, 1);

        // 5 键经典图标播控行
        _repeatBadgeText = new TextBlock
        {
            FontSize = 8,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -2, -2),
            IsVisible = false
        };
        var repeatIconHost = new Grid
        {
            Width = 22,
            Height = 22,
            Children =
            {
                new PathIcon { Data = RepeatGeometry, Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                _repeatBadgeText
            }
        };
        _repeatIconButton = new Button
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = repeatIconHost
        };
        _repeatIconButton.Click += (_, _) => CycleRepeat();
        _repeatModeLabel = new TextBlock
        {
            FontSize = 9.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
            MaxLines = 1
        };
        _repeatModeLabel.Tapped += (_, _) => CycleRepeat();

        _prevButton = MakeIconButton(PrevGeometry, 22, 48, () => { AndroidHaptics.Tap(); _host?.Previous(); });
        _prevButton.HorizontalAlignment = HorizontalAlignment.Center;
        _prevButton.VerticalAlignment = VerticalAlignment.Center;
        _labels.Register(() => AutomationProperties.SetName(_prevButton, AppLanguage.T("上一首", "Previous track")));

        _playPauseIcon = new PathIcon
        {
            Data = PlayGeometry,
            Width = 28,
            Height = 28,
            Margin = new Thickness(3, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _loadingSpinner = new Path
        {
            Data = LoadingArcGeometry,
            Width = 26,
            Height = 26,
            Stretch = Stretch.Uniform,
            StrokeThickness = 2.6,
            StrokeLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = _spinnerRotate,
            IsVisible = false
        };
        _spinnerTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
        {
            _spinnerRotate.Angle = (_spinnerRotate.Angle + 8) % 360;
        });
        var playPauseContent = new Grid
        {
            Width = 30,
            Height = 30,
            Children = { _playPauseIcon, _loadingSpinner }
        };
        _playPauseButton = new Button
        {
            Width = 64,
            Height = 64,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = playPauseContent
        };
        _playPauseButton.Click += (_, _) => { AndroidHaptics.Tap(); _ = OnPlayPauseAsync(); };
        var playPauseHalo = new Border
        {
            CornerRadius = new CornerRadius(999),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _playPauseButton
        };

        _nextButton = MakeIconButton(NextGeometry, 22, 48, () => { AndroidHaptics.Tap(); _host?.Next(); });
        _nextButton.HorizontalAlignment = HorizontalAlignment.Center;
        _nextButton.VerticalAlignment = VerticalAlignment.Center;
        _labels.Register(() => AutomationProperties.SetName(_nextButton, AppLanguage.T("下一首", "Next track")));

        _shuffleIconButton = MakeIconButton(ShuffleGeometry, 18, 40, ToggleShuffle);
        _shuffleIconButton.HorizontalAlignment = HorizontalAlignment.Center;
        _shuffleIconButton.VerticalAlignment = VerticalAlignment.Center;
        _shuffleModeLabel = new TextBlock
        {
            FontSize = 9.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
            MaxLines = 1
        };
        _shuffleModeLabel.Tapped += (_, _) => ToggleShuffle();

        // 两行 Grid 让 5 枚圆按钮的圆心严格处于同一水平中线，左右微标签落在第二行不顶偏按钮
        var transportGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("56,*,Auto,*,56"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            Margin = new Thickness(0, 8, 0, 4),
            Children = { _repeatIconButton, _prevButton, playPauseHalo, _nextButton, _shuffleIconButton, _repeatModeLabel, _shuffleModeLabel }
        };
        Grid.SetColumn(_repeatIconButton, 0);
        Grid.SetRow(_repeatIconButton, 0);
        Grid.SetColumn(_prevButton, 1);
        Grid.SetRow(_prevButton, 0);
        Grid.SetColumn(playPauseHalo, 2);
        Grid.SetRow(playPauseHalo, 0);
        Grid.SetColumn(_nextButton, 3);
        Grid.SetRow(_nextButton, 0);
        Grid.SetColumn(_shuffleIconButton, 4);
        Grid.SetRow(_shuffleIconButton, 0);
        Grid.SetColumn(_repeatModeLabel, 0);
        Grid.SetRow(_repeatModeLabel, 1);
        Grid.SetColumn(_shuffleModeLabel, 4);
        Grid.SetRow(_shuffleModeLabel, 1);

        // 播客专属快退/倍速/快进
        _rewindButton = MakePillButton(() => "-15s", () => _host?.SeekPlaybackRelative(TimeSpan.FromSeconds(-15)));
        _playbackRateButton = MakePillButton(
            () => FormatPlaybackRate(_host?.Audio.PodcastPlaybackRate ?? 1.0f),
            () => { if (_host is { } host) _ = host.CyclePodcastPlaybackRateAsync(); });
        _labels.Register(() => AutomationProperties.SetName(_playbackRateButton, AppLanguage.T("播放倍速", "Playback speed")));
        _forwardButton = MakePillButton(() => "+30s", () => _host?.SeekPlaybackRelative(TimeSpan.FromSeconds(30)));
        _podcastRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,1.2*,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            IsVisible = false,
            Children = { _rewindButton, _playbackRateButton, _forwardButton }
        };
        Grid.SetColumn(_rewindButton, 0);
        Grid.SetColumn(_playbackRateButton, 1);
        Grid.SetColumn(_forwardButton, 2);

        // 折叠抽屉：场景、定时与 DJ 反馈（循环/随机已在上方主控行，不再重复）
        _drawerDivider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 4) };
        _drawerModesLabel = new TextBlock { FontSize = 11, FontWeight = FontWeight.Medium };
        _labels.Register(() => _drawerModesLabel.Text = AppLanguage.T("场景与定时", "Scene & sleep timer"));
        _sceneButton = MakeChipButton(() => AppLanguage.T("场景：日常", "Scene: Daily"), CycleSceneMode);
        _sleepButton = MakeChipButton(() => AppLanguage.T("定时：关", "Sleep timer: off"), ShowSleepTimer);
        var modeWrap = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6,
            Children = { _sceneButton, _sleepButton }
        };

        _drawerFeedbackLabel = new TextBlock { FontSize = 11, FontWeight = FontWeight.Medium, Margin = new Thickness(0, 6, 0, 0), IsVisible = false };
        _labels.Register(() => _drawerFeedbackLabel.Text = AppLanguage.T("DJ 口味反馈", "Tell the DJ"));
        _feedbackButtons =
        [
            MakeChipButton(() => AppLanguage.Get("S_Dislike"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Dislike)),
            MakeChipButton(() => AppLanguage.Get("S_Similar"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Similar)),
            MakeChipButton(() => AppLanguage.Get("S_Calmer"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Calmer)),
            MakeChipButton(() => AppLanguage.Get("S_Energetic"), () => _host?.SendTrackFeedback(MusicFeedbackAction.Energetic)),
            MakeChipButton(() => AppLanguage.Get("S_SongStory"), () => _ = TellSongStoryAsync())
        ];
        _storyButton = _feedbackButtons[4];
        _feedbackRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 6,
            LineSpacing = 6,
            IsVisible = false
        };
        _feedbackRow.Children.AddRange(_feedbackButtons);

        _controlsDrawer.Children.AddRange([_drawerDivider, _drawerModesLabel, modeWrap, _drawerFeedbackLabel, _feedbackRow]);

        _nowPlayingCard = new Border
        {
            CornerRadius = new CornerRadius(26),
            Padding = new Thickness(16, 16),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 5,
                Children = { trackInfo, progressHost, timeRow, transportGrid, utilityStrip, _podcastRow, _controlsDrawer, _sessionError }
            }
        };

        // Zone 3：AI DJ 陪伴卡（点击直达 AI DJ 对话页）
        _djTitleText = new TextBlock { Text = "AI DJ · Lumen", FontSize = 12, FontWeight = FontWeight.SemiBold };
        _djLineText = new TextBlock
        {
            FontSize = 13,
            MaxLines = 3,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _djChevron = new PathIcon
        {
            Data = ChevronRightGeometry,
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        var djMetaStack = new StackPanel
        {
            Spacing = 3,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _djTitleText, _djLineText }
        };
        var djTopRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 12,
            Children = { _djAvatar, djMetaStack, _djChevron }
        };
        Grid.SetColumn(_djAvatar, 0);
        Grid.SetColumn(djMetaStack, 1);
        Grid.SetColumn(_djChevron, 2);

        _djCard = new Border
        {
            CornerRadius = new CornerRadius(24),
            Padding = new Thickness(15, 13),
            BorderThickness = new Thickness(1),
            Child = djTopRow
        };
        _djCard.Tapped += (_, _) => OpenChatRequested?.Invoke();

        _pageScroll.Content = new StackPanel
        {
            Margin = new Thickness(14, 8, 14, 18),
            Spacing = 12,
            Children = { _aiBanner, _updateBanner, _stage, _nowPlayingCard, _djCard }
        };
        Content = new Grid { Children = { _pageScroll, _lyricsSheet } };
    }

    public void Attach(AndroidRadioHost host)
    {
        if (_host != null) _host.SleepTimer.PropertyChanged -= OnSleepTimerChanged;
        _host = host;
        host.SleepTimer.PropertyChanged += OnSleepTimerChanged;
        _stage.SetSpectrumSource(host.Spectrum);
        Refresh();
    }

    public void Detach()
    {
        _seekGesture.Cancel();
        _foregroundVersion++;
        _spinnerTimer.Stop();
        if (_host != null) _host.SleepTimer.PropertyChanged -= OnSleepTimerChanged;
        _host = null;
        _lastTrackKey = null;
        _lyricsSheet.Close();
        ShowCover(null);
    }

    public void SetForegroundActive(bool active)
    {
        var resumed = active && !_isForeground;
        if (_isForeground && !active)
            _foregroundVersion++;
        if (!active) _seekGesture.Cancel();
        _isForeground = active;
        _lyricsSheet.SetForegroundActive(active);
        SyncStageActive();
        _djAvatar.SetForegroundActive(active);
        SyncWinterSleigh();
        if (!active && _spinnerTimer.IsEnabled)
            _spinnerTimer.Stop();
        if (resumed && _host is { } host) RefreshSleepTimer(host);
    }

    private void SyncStageActive()
        => _stage.SetForegroundActive(_isForeground && !_lyricsSheet.IsOpen);

    internal bool TryHandleBack()
    {
        if (!_lyricsSheet.IsOpen)
            return false;
        _lyricsSheet.Close();
        SyncStageActive();
        BackStateChanged?.Invoke();
        Refresh();
        return true;
    }

    public void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        _stage.ApplyTheme(palette);
        _lyricsSheet.ApplyTheme(palette);
        var isWinter = AndroidSpectrumStyles.IsWinterPalette(palette.Key);
        _progressSlider.Margin = isWinter ? new Thickness(0, 10, 0, 0) : new Thickness(0, 6, 0, 0);
        SyncWinterSleigh();

        StyleBanner(_aiBanner, _aiBannerText, palette);
        StylePrimaryButton(_aiBannerAction, palette);
        StyleSecondaryButton(_aiBannerDismiss, palette);
        StyleBanner(_updateBanner, _updateBannerText, palette);
        StylePrimaryButton(_updateBannerAction, palette);
        StyleSecondaryButton(_updateBannerDismiss, palette);

        _coverFrame.BorderBrush = palette.BrushGlassBorder;
        _nowPlayingCard.Background = palette.BrushGlassCard;
        _nowPlayingCard.BorderBrush = palette.BrushGlassBorder;
        _nowPlayingCard.BoxShadow = palette.GlassShadow;
        if (_playPauseButton.Parent is Border playHalo)
            playHalo.BoxShadow = palette.AccentGlowShadow;
        _titleText.Foreground = palette.BrushTextPrimary;
        _artistText.Foreground = palette.BrushTextSecondary;
        StyleSecondaryButton(_attributionLinkButton, palette);
        StyleSecondaryButton(_licenseLinkButton, palette);
        _sessionError.Foreground = palette.BrushTextPrimary;
        _seekPreview.Background = palette.BrushGlassDock;
        _seekPreview.BorderBrush = palette.BrushGlassLensBorder;
        _seekPreview.BoxShadow = palette.LensShadow;
        _seekTime.Foreground = palette.BrushTextPrimary;
        _elapsedText.Foreground = palette.BrushTextMuted;
        _totalText.Foreground = palette.BrushTextMuted;

        StyleSecondaryButton(_prevButton, palette);
        StylePrimaryButton(_playPauseButton, palette);
        _loadingSpinner.Stroke = palette.BrushAccentFg;
        StyleSecondaryButton(_nextButton, palette);
        StyleSecondaryButton(_sceneButton, palette);
        StyleSecondaryButton(_sleepButton, palette);

        StyleSecondaryButton(_rewindButton, palette);
        StyleSecondaryButton(_playbackRateButton, palette);
        StyleSecondaryButton(_forwardButton, palette);
        foreach (var button in _feedbackButtons)
            StyleSecondaryButton(button, palette);

        _drawerDivider.Background = palette.BrushDivider;
        _drawerModesLabel.Foreground = palette.BrushTextMuted;
        _drawerFeedbackLabel.Foreground = palette.BrushTextMuted;

        _djCard.Background = palette.BrushGlassCard;
        _djCard.BorderBrush = palette.BrushGlassBorder;
        _djCard.BoxShadow = palette.GlassShadow;
        _djTitleText.Foreground = palette.BrushAccent;
        _djLineText.Foreground = palette.BrushTextSecondary;
        _djChevron.Foreground = palette.BrushTextMuted;

        UpdateHeaderIconStyles();
        UpdateTransportModeIconStyles();
        if (_queueSheetOpen)
            RefreshQueueSheet();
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
        // 下载中按钮藏起来，进度写在文字里
        _updateBannerAction.IsVisible = host.UpdateInstallState != AndroidUpdateInstallState.Downloading;
        _updateBannerAction.Content = host.UpdateActionLabel;

        _stage.ApplyVisualConfig(s.SpectrumStyle, s.StarfieldEnabled);

        var track = host.Audio.CurrentTrack;
        var trackTitle = track?.Title ?? "TuanRadio FM";
        var currentTrackKey = track?.SourceId ?? track?.Title;
        if (!string.Equals(_lastTrackKey, currentTrackKey, StringComparison.Ordinal))
        {
            if (_lastTrackKey is not null)
                _stage.OnTrackChanged();
            _lastTrackKey = currentTrackKey;
        }

        var isPodcast = track?.IsPodcastEpisode == true;
        var isSong = DjFeedbackRules.IsSong(track);
        var hasLyrics = LyricsSheetLayout.CanShow(host.CurrentLyrics);
        _podcastRow.IsVisible = isPodcast;
        // 恢复队列后，播放器要到续播时才应用倍速。按钮应与下一次切档使用同一个偏好值。
        _playbackRateButton.Content = FormatPlaybackRate(host.Audio.PodcastPlaybackRate);
        _likeQuickButton.IsVisible = isSong;
        _lyricsQuickButton.IsEnabled = hasLyrics;
        _lyricsQuickLabel.Opacity = hasLyrics ? 1.0 : 0.4;
        _drawerFeedbackLabel.IsVisible = isSong;
        _feedbackRow.IsVisible = isSong;

        var quality = host.CurrentDisplayQuality;
        var isBusy = host.IsPlaybackBusy || (track is null && host.IsProcessing);
        _stage.UpdatePlaybackState(
            host.CurrentRadioState,
            host.SceneMode.CurrentMode,
            host.Audio.IsPlaying,
            quality,
            host.LastLiveMetadata,
            track?.Title,
            track?.DisplayArtist,
            isBuffering: isBusy);
        _stage.UpdateLyrics(host.CurrentLyrics, host.Audio.CurrentPosition);
        SyncLyricsSheet(host);
        _lyricsSheet.UpdatePlayingState(IsPlaybackInProgress(host));

        _titleText.Text = trackTitle;
        ShowCover(track?.CoverArt);
        _artistText.Text = track is null
            ? host.IsProcessing
                ? AppLanguage.T("正在为你开启 AI 电台…", "Tuning into AI radio…")
                : AppLanguage.T("点击播放键开启 AI 电台，或前往「发现」选台", "Tap play to start AI radio, or pick a station in Discover")
            : isBusy && !host.Audio.IsPlaying
                ? AppLanguage.T($"{track.DisplayArtist} · 正在连接音频流…", $"{track.DisplayArtist} · Connecting…")
                : string.IsNullOrWhiteSpace(track.Album) ? track.DisplayArtist : $"{track.DisplayArtist} · {track.Album}";

        _currentAttributionUrl = track?.AttributionUrl;
        _currentLicenseUrl = track?.LicenseUrl;
        var attrSource = track is null ? string.Empty
            : AIRadio.Desktop.Services.Music.TrackAttribution.GetAttributionSource(track.ProviderMetadata);
        _attributionLinkButton.IsVisible = !string.IsNullOrEmpty(_currentAttributionUrl);
        if (_attributionLinkButton.IsVisible)
        {
            _attributionLinkButton.Content = string.IsNullOrEmpty(attrSource)
                ? AppLanguage.T("原页 ↗", "Track page ↗")
                : $"{attrSource} ↗";
        }
        _licenseLinkButton.IsVisible = !string.IsNullOrEmpty(_currentLicenseUrl);
        if (_licenseLinkButton.IsVisible)
            _licenseLinkButton.Content = string.IsNullOrEmpty(track?.LicenseLabel) ? "CC ↗" : $"{track!.LicenseLabel} ↗";
        _attributionRow.IsVisible = _attributionLinkButton.IsVisible || _licenseLinkButton.IsVisible;

        var showSpinner = isBusy && !host.Audio.IsPlaying;
        _playPauseIcon.IsVisible = !showSpinner;
        _loadingSpinner.IsVisible = showSpinner;
        if (showSpinner && _isForeground)
        {
            if (!_spinnerTimer.IsEnabled)
                _spinnerTimer.Start();
        }
        else if (_spinnerTimer.IsEnabled)
        {
            _spinnerTimer.Stop();
        }
        _playPauseIcon.Data = host.Audio.IsPlaying ? PauseGeometry : PlayGeometry;
        _playPauseIcon.Margin = host.Audio.IsPlaying ? new Thickness(0) : new Thickness(3, 0, 0, 0);
        _playPauseButton.Opacity = 1.0;
        AutomationProperties.SetName(_playPauseButton, showSpinner
            ? AppLanguage.T("正在缓冲", "Buffering")
            : host.Audio.IsPlaying
                ? AppLanguage.T("暂停", "Pause")
                : host.CanResumePlaybackSession ? AppLanguage.T("续播", "Resume") : AppLanguage.T("播放", "Play"));

        _sessionError.Text = host.PlaybackSessionError ?? host.PlaybackRecoveryMessage;
        _sessionError.IsVisible = !string.IsNullOrEmpty(_sessionError.Text);

        _sceneButton.Content = host.SceneMode.CurrentMode switch
        {
            RadioSceneMode.Focus => AppLanguage.T("场景：专注", "Scene: Focus"),
            RadioSceneMode.Sleep => AppLanguage.T("场景：伴眠", "Scene: Sleep"),
            _ => AppLanguage.T("场景：日常", "Scene: Daily")
        };
        RefreshSleepTimer(host);
        var shuffleText = host.Audio.IsShuffled
            ? AppLanguage.T("随机播放", "Shuffle: on")
            : AppLanguage.T("顺序播放", "Shuffle: off");
        AutomationProperties.SetName(_shuffleIconButton, shuffleText);
        _shuffleModeLabel.Text = host.Audio.IsShuffled
            ? AppLanguage.T("随机", "Shuffle")
            : AppLanguage.T("顺序", "Order");

        var repeatText = host.Audio.RepeatMode switch
        {
            "list" => AppLanguage.T("循环：列表循环", "Repeat: all"),
            "single" => AppLanguage.T("循环：单曲循环", "Repeat: one"),
            "none" => AppLanguage.T("循环：关", "Repeat: off"),
            _ => AppLanguage.T("循环：电台模式", "Repeat: DJ radio")
        };
        AutomationProperties.SetName(_repeatIconButton, repeatText);
        _repeatModeLabel.Text = host.Audio.RepeatMode switch
        {
            "list" => AppLanguage.T("列表循环", "All"),
            "single" => AppLanguage.T("单曲循环", "One"),
            "none" => AppLanguage.T("播完停", "Off"),
            _ => AppLanguage.T("AI电台", "AI Radio")
        };
        _repeatBadgeText.Text = host.Audio.RepeatMode switch
        {
            "single" => "1",
            "list" => "",
            "none" => "",
            _ => "✦"
        };
        _repeatBadgeText.IsVisible = !string.IsNullOrEmpty(_repeatBadgeText.Text);

        UpdateHeaderIconStyles();
        UpdateTransportModeIconStyles();

        var djName = host.Dj.DjName;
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
        SyncWinterSleigh();
        if (_queueSheetOpen)
            RefreshQueueSheet();
    }

    private void SyncWinterSleigh()
    {
        var isWinter = AndroidSpectrumStyles.IsWinterPalette(_palette.Key);
        var s = _host?.SettingsStore.Current;
        var motionEnabled = s?.StarfieldEnabled ?? true;
        _winterSleighOverlay.IsVisible = isWinter;
        _winterSleighOverlay.IsMotionEnabled = motionEnabled;
        _winterSleighOverlay.IsAnimationSuspended = !_isForeground;
        _winterSleighOverlay.IsPlaying = _host?.Audio.IsPlaying == true;
    }

    private void UpdateHeaderIconStyles()
    {
        var isFavorited = _host?.IsTrackFavorite(_host.Audio.CurrentTrack) == true;
        _likeQuickIcon.Data = isFavorited ? HeartGeometry : HeartOutlineGeometry;
        if (isFavorited)
        {
            _likeQuickButton.Background = _palette.BrushAccentGlass;
            _likeQuickButton.Foreground = _palette.BrushAccentFg;
            _likeQuickButton.BorderThickness = new Thickness(0);
            _likeQuickIcon.Foreground = _palette.BrushAccentFg;
        }
        else
        {
            StyleSubtleIconButton(_likeQuickButton, _palette, active: false);
        }

        var hasActiveDrawerSetting = _drawerExpanded
            || (_host?.SleepTimer.Mode ?? SleepTimerMode.Disabled) != SleepTimerMode.Disabled
            || (_host?.SceneMode.CurrentMode ?? RadioSceneMode.Default) != RadioSceneMode.Default;
        StyleSubtleIconButton(_drawerToggleButton, _palette, active: hasActiveDrawerSetting);
        StyleSubtleIconButton(_lyricsQuickButton, _palette, active: _lyricsSheet.IsOpen);
        StyleSubtleIconButton(_queueQuickButton, _palette, active: _queueSheetOpen);

        _lyricsQuickLabel.Foreground = _lyricsSheet.IsOpen ? _palette.BrushAccent : _palette.BrushTextMuted;
        _drawerToggleLabel.Foreground = hasActiveDrawerSetting ? _palette.BrushAccent : _palette.BrushTextMuted;
        _queueQuickLabel.Foreground = _queueSheetOpen ? _palette.BrushAccent : _palette.BrushTextMuted;
        UpdateQueueLabel();
    }

    private void UpdateQueueLabel()
    {
        var count = _host?.Audio.PlaybackQueueCount ?? 0;
        _queueQuickLabel.Text = count > 1
            ? AppLanguage.T($"队列 · {(count > 999 ? "999+" : count)}", $"Queue · {(count > 999 ? "999+" : count)}")
            : AppLanguage.T("队列", "Queue");
    }

    private async Task OnToggleFavoriteAsync()
    {
        if (_host is not { Audio.CurrentTrack: { } track } host)
            return;
        AndroidHaptics.Tap();
        var saved = await host.ToggleTrackFavoriteAsync(track);
        Dispatcher.UIThread.Post(() =>
        {
            UpdateHeaderIconStyles();
            _overlay?.ShowToast(saved
                ? AppLanguage.T("已收藏并标记喜欢", "Saved to favorites & liked")
                : AppLanguage.T("已取消收藏", "Removed from favorites"));
        });
    }

    private Track? SeekableTrack() =>
        _isForeground && _host is { } host && !host.CanResumePlaybackSession &&
        host.Audio.Duration > TimeSpan.Zero && host.Audio.CurrentTrack is { IsLiveStream: false } track ? track : null;

    private void UpdateSliderFromPointer(double pointerX)
    {
        var width = _progressSlider.Bounds.Width;
        var span = _progressSlider.Maximum - _progressSlider.Minimum;
        if (width <= 0 || span <= 0)
            return;
        var ratio = Math.Clamp(pointerX / width, 0.0, 1.0);
        var seconds = _progressSlider.Minimum + ratio * span;
        _progressSlider.Value = seconds;
        _elapsedText.Text = FormatTime(TimeSpan.FromSeconds(seconds));
        _seekTime.Text = _elapsedText.Text;
        _seekOffset.X = Math.Clamp(pointerX - _seekPreview.Width / 2, 0, Math.Max(0, width - _seekPreview.Width));
        _winterSleighOverlay.IsScrubberActive = true;
        _seekPreview.IsVisible = true;
        _winterSleighOverlay.Progress = ratio;
    }

    private void FinishSeek(bool commit)
    {
        _seekPreview.IsVisible = false;
        _winterSleighOverlay.IsScrubberActive = false;
        if (commit && _host is { } host)
            host.SeekPlayback(TimeSpan.FromSeconds(_progressSlider.Value));
        else
            RefreshPosition();
    }

    private void UpdateTransportModeIconStyles()
    {
        var repeatMode = _host?.Audio.RepeatMode ?? "radio";
        var repeatActive = !string.Equals(repeatMode, "none", StringComparison.OrdinalIgnoreCase);
        StyleSubtleIconButton(_repeatIconButton, _palette, active: repeatActive);
        _repeatIconButton.Opacity = repeatActive ? 1.0 : 0.55;
        _repeatBadgeText.Foreground = repeatActive ? _palette.BrushAccent : _palette.BrushTextMuted;
        _repeatModeLabel.Foreground = repeatActive ? _palette.BrushAccent : _palette.BrushTextMuted;

        var shuffleActive = _host?.Audio.IsShuffled == true;
        StyleSubtleIconButton(_shuffleIconButton, _palette, active: shuffleActive);
        _shuffleIconButton.Opacity = shuffleActive ? 1.0 : 0.68;
        _shuffleModeLabel.Foreground = shuffleActive ? _palette.BrushAccent : _palette.BrushTextMuted;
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
        _coverFrame.IsVisible = _cover.Source is not null;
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
        if (_seekGesture.IsActive)
        {
            // 取消会通过 FinishSeek 刷回新曲目的实际进度。
            _seekGesture.CancelIfTrackChanged();
            return;
        }

        _progressSlider.IsEnabled = hasDuration && !host.CanResumePlaybackSession;
        _progressSlider.Maximum = hasDuration ? Math.Max(1, dur.TotalSeconds) : 1;
        _progressSlider.Value = hasDuration ? Math.Clamp(pos.TotalSeconds, 0, _progressSlider.Maximum) : 0;
        _winterSleighOverlay.IsTrackSeekable = hasDuration;
        _winterSleighOverlay.Progress = hasDuration ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0.0, 1.0) : 0.0;
        _elapsedText.Text = FormatTime(pos);
        _totalText.Text = isLive ? "LIVE" : hasDuration ? FormatTime(dur) : "--:--";
    }

    public void RefreshLyrics()
    {
        if (_host is not { } host)
            return;
        var hasLyrics = LyricsSheetLayout.CanShow(host.CurrentLyrics);
        _lyricsQuickButton.IsEnabled = hasLyrics;
        _lyricsQuickLabel.Opacity = hasLyrics ? 1.0 : 0.4;
        _stage.UpdateLyrics(host.CurrentLyrics, host.Audio.CurrentPosition);
        SyncLyricsSheet(host);
    }

    private void OpenQueueSheet()
    {
        if (_overlay is null || _host is null)
            return;
        AndroidHaptics.Tick();
        _queueSheetOpen = true;
        _queuePageStart = null;
        _queueSheetSignature = null;
        UpdateHeaderIconStyles();
        var (title, body, trailing) = BuildQueueSheetParts(_host);
        _overlay.ShowSheet(title, body, trailing, onClosed: () =>
        {
            _queueSheetOpen = false;
            _queueSheetSignature = null;
            UpdateHeaderIconStyles();
        });
    }

    private void RefreshQueueSheet(bool force = false)
    {
        if (!_queueSheetOpen || _overlay is null || _host is null)
            return;
        var count = _host.Audio.PlaybackQueueCount;
        var current = _host.Audio.CurrentTrack;
        var currentIndex = _host.Audio.PlaybackQueueIndex;
        var sig = string.Join('\u0001',
            count, currentIndex, current?.SourceId ?? current?.Title ?? string.Empty,
            _host.Audio.IsPlaying, _host.Audio.RepeatMode, _queuePageStart, _host.Audio.PlaybackIntent,
            AppLanguage.Current, _palette.Key, _palette.IsDark);
        if (!force && sig == _queueSheetSignature)
            return;
        _queueSheetSignature = sig;
        var (title, body, trailing) = BuildQueueSheetParts(_host);
        _overlay.UpdateSheetContent(title, body, trailing);
    }

    internal static int QueueWindowStart(int count, int current, int? requested)
        => Math.Clamp(requested ?? current, 0, Math.Max(0, count - 1)) / QueuePageSize * QueuePageSize;

    private void ShowQueuePage(int? start)
    {
        _queuePageStart = start;
        RefreshQueueSheet(force: true);
        _overlay?.ScrollSheetToTop();
    }

    private (string Title, Control Body, Control? Trailing) BuildQueueSheetParts(AndroidRadioHost host)
    {
        var intent = host.Audio.PlaybackIntent;
        var list = host.Audio.PlaybackQueue;
        var current = host.Audio.CurrentTrack;
        var currentIndex = host.Audio.PlaybackQueueIndex;

        var title = list.Count > 0
            ? AppLanguage.T($"播放队列 · {list.Count} 首", $"Up Next · {list.Count}")
            : AppLanguage.T("播放队列", "Up Next");

        Button? clearBtn = null;
        if (list.Count > 0)
        {
            clearBtn = new Button
            {
                Content = AppLanguage.T("清空", "Clear"),
                FontSize = 12,
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(11, 5),
                Margin = new Thickness(0, 0, 6, 0),
                Background = _palette.BrushGlassChip,
                Foreground = _palette.BrushDanger,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            clearBtn.Click += (_, _) =>
            {
                if (list.Count > 1 && _overlay is not null)
                {
                    _overlay.ShowConfirm(
                        AppLanguage.T("清空播放队列", "Clear play queue"),
                        AppLanguage.T($"确定清空全部 {list.Count} 首待播歌曲吗？当前曲目将继续播放。", $"Clear all {list.Count} queued tracks? The current song will keep playing."),
                        AppLanguage.T("清空队列", "Clear"),
                        () =>
                        {
                            host.ClearPlaybackQueue();
                            _overlay.ShowToast(AppLanguage.T("已清空播放队列", "Queue cleared"));
                        });
                }
                else
                {
                    host.ClearPlaybackQueue();
                    RefreshQueueSheet();
                }
            };
        }

        var stack = new StackPanel { Spacing = 8 };
        var originals = list.Where(t => t.CanRematch).ToList();
        if (list.Count == 0 && current?.CanRematch == true) originals.Add(current);
        if (originals.Count > 0 && _overlay is { } overlay)
        {
            var match = new Button { Content = AppLanguage.T($"批量匹配到收藏 · {originals.Count}", $"Find versions for favorites · {originals.Count}") };
            StyleSecondaryButton(match, _palette);
            match.Click += (_, _) => MobileBatchRematch.Show(overlay, host, originals, true);
            stack.Children.Add(match);
        }
        if (list.Count == 0)
        {
            if (current is not null)
            {
                stack.Children.Add(BuildQueueTrackRow(host, current, index: -1, isCurrent: true, list: null));
                var hintText = current.IsLiveStream
                    ? AppLanguage.T("正在收听直播电台。", "Listening to a live radio station.")
                    : string.Equals(host.Audio.RepeatMode, "radio", StringComparison.OrdinalIgnoreCase) && !current.IsPodcastEpisode
                        ? AppLanguage.T("电台模式下，播完后由 AI DJ 为你实时选歌。你也可以在「发现」把喜欢的歌加入队列。",
                            "In AI Radio mode, the DJ picks what plays next. You can also add tracks from Discover.")
                        : AppLanguage.T("后面暂时没有排队的歌曲，可在「发现」里添加。",
                            "No tracks queued after this. Add songs from Discover.");
                stack.Children.Add(new TextBlock
                {
                    Text = hintText,
                    FontSize = 12,
                    Foreground = _palette.BrushTextMuted,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 4, 4, 0)
                });
            }
            else
            {
                stack.Children.Add(new TextBlock
                {
                    Text = AppLanguage.T("当前未在播放。点播放键开启 AI 电台，或前往「发现」选一首歌。",
                        "Nothing is playing yet. Tap play to start AI radio, or pick a song in Discover."),
                    FontSize = 13,
                    Foreground = _palette.BrushTextMuted,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 8)
                });
            }
            return (title, stack, clearBtn);
        }

        // 手动翻页后也只保留一页控件，避免一次创建数千个带按钮的队列行。
        var windowStart = QueueWindowStart(list.Count, currentIndex, _queuePageStart);
        var windowEnd = Math.Min(list.Count, windowStart + QueuePageSize);
        if (list.Count > QueuePageSize)
        {
            var nav = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            void Jump(string label, int? start)
            {
                var button = new Button { Content = label, Margin = new Thickness(3) };
                StyleSecondaryButton(button, _palette);
                button.Click += (_, _) => ShowQueuePage(start);
                nav.Children.Add(button);
            }
            if (windowStart > 0) Jump(AppLanguage.T("首页", "First"), 0);
            if (_queuePageStart != null && currentIndex >= 0)
                Jump(AppLanguage.T("回到正在播放", "Back to now playing"), null);
            if (windowEnd < list.Count) Jump(AppLanguage.T("末页", "Last"), list.Count - 1);
            stack.Children.Add(new TextBlock
            {
                Text = $"{windowStart + 1}–{windowEnd} / {list.Count}",
                HorizontalAlignment = HorizontalAlignment.Center, Foreground = _palette.BrushTextSecondary
            });
            stack.Children.Add(nav);
        }
        if (windowStart > 0)
        {
            var earlierBtn = new Button
            {
                Content = AppLanguage.T($"↑ 上一页（前面还有 {windowStart} 首）", $"↑ Previous page ({windowStart} earlier)"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(12, 8),
                FontSize = 12,
                Background = _palette.BrushGlassChip,
                Foreground = _palette.BrushTextPrimary,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            earlierBtn.Click += (_, _) => ShowQueuePage(Math.Max(0, windowStart - QueuePageSize));
            stack.Children.Add(earlierBtn);
        }

        for (var i = windowStart; i < windowEnd; i++)
        {
            var track = list[i];
            var isCurrent = currentIndex == i && (ReferenceEquals(current, track) ||
                (current?.SourceId is { } currentId && currentId == track.SourceId));
            var row = BuildQueueTrackRow(host, track, i, isCurrent, list, intent);
            if (isCurrent && _queuePageStart == null)
                row.Loaded += (_, _) => row.BringIntoView();
            stack.Children.Add(row);
        }

        if (windowEnd < list.Count)
        {
            var remaining = list.Count - windowEnd;
            var moreBtn = new Button
            {
                Content = AppLanguage.T($"下一页（还有 {remaining} 首）", $"Next page ({remaining} left)"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(12, 9),
                FontSize = 12,
                Background = _palette.BrushGlassChip,
                Foreground = _palette.BrushTextPrimary,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1)
            };
            moreBtn.Click += (_, _) => ShowQueuePage(windowEnd);
            stack.Children.Add(moreBtn);
        }

        return (title, stack, clearBtn);
    }

    private Border BuildQueueTrackRow(
        AndroidRadioHost host,
        Track track,
        int index,
        bool isCurrent,
        IReadOnlyList<Track>? list, long intent = 0)
    {
        var titleBlock = new TextBlock
        {
            Text = isCurrent ? $"♪ {track.Title}" : track.Title,
            FontSize = 13.5,
            FontWeight = isCurrent ? FontWeight.Bold : FontWeight.SemiBold,
            Foreground = isCurrent ? _palette.BrushAccent : _palette.BrushTextPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var subText = track.HasAttribution
            ? $"{track.DisplayArtist} · {track.AttributionSummary}"
            : track.DisplayArtist;
        if (isCurrent)
        {
            subText += host.Audio.IsPlaying
                ? AppLanguage.T(" · 正在播放", " · Now playing")
                : AppLanguage.T(" · 当前曲目", " · Current track");
        }
        var subBlock = new TextBlock
        {
            Text = subText,
            FontSize = 11.5,
            Foreground = _palette.BrushTextMuted,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        };
        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleBlock, subBlock }
        };

        var rowGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { textStack }
        };
        Grid.SetColumn(textStack, 0);

        if (LegacyTrackMatch.FromTrack(track) is { } match)
        {
            var find = new Button
            {
                Content = AppLanguage.T("重新匹配", "Find versions"),
                Padding = new Thickness(9, 5),
                FontSize = 12,
                CornerRadius = new CornerRadius(999)
            };
            StyleSecondaryButton(find, _palette);
            find.Click += (_, e) =>
            {
                e.Handled = true;
                _overlay?.CloseSheet();
                RematchRequested?.Invoke(match);
            };
            textStack.Children.Add(find);
        }

        if (!isCurrent && list is not null && index >= 0)
        {
            var currentIndex = host.Audio.PlaybackQueueIndex;
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };
            Button MakeMiniBtn(string glyph, string name, Action onClick, bool enabled = true)
            {
                var b = new Button
                {
                    Content = glyph,
                    FontSize = 11.5,
                    Padding = new Thickness(8, 5),
                    CornerRadius = new CornerRadius(999),
                    Background = _palette.BrushGlassChip,
                    Foreground = _palette.BrushTextSecondary,
                    BorderBrush = _palette.BrushGlassBorder,
                    BorderThickness = new Thickness(1),
                    IsEnabled = enabled
                };
                AutomationProperties.SetName(b, name);
                b.Click += (_, e) =>
                {
                    e.Handled = true;
                    onClick();
                    RefreshQueueSheet(force: true);
                };
                return b;
            }
            actions.Children.Add(MakeMiniBtn("↑", AppLanguage.T("上移", "Move up"),
                () => host.MovePlaybackQueueItem(index, index - 1, intent), enabled: index > 0 && index - 1 != currentIndex));
            actions.Children.Add(MakeMiniBtn("↓", AppLanguage.T("下移", "Move down"),
                () => host.MovePlaybackQueueItem(index, index + 1, intent), enabled: index < list.Count - 1));
            actions.Children.Add(MakeMiniBtn("×", AppLanguage.T("移除", "Remove"),
                () => host.RemovePlaybackQueueItem(index, intent)));
            Grid.SetColumn(actions, 1);
            rowGrid.Children.Add(actions);
        }

        var card = new Border
        {
            Background = isCurrent ? _palette.BrushWarningTint : _palette.BrushGlassCard,
            BorderBrush = isCurrent ? _palette.BrushAccentBorder : _palette.BrushGlassBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(13, 10),
            Child = rowGrid
        };
        if (list is not null && index >= 0)
        {
            var capturedIndex = index;
            card.Tapped += async (_, e) =>
            {
                if (MobileOverlayHost.IsFromButton(e))
                    return;
                if (isCurrent && host.Audio.PlaybackIntent == intent && host.CanResumePlaybackSession)
                {
                    await host.PlayAsync();
                }
                else if (!isCurrent)
                {
                    if (host.Audio.PlayQueueSelection(list, capturedIndex, intent))
                        _queuePageStart = null;
                }
                RefreshQueueSheet();
            };
        }
        return card;
    }

    private void SyncLyricsSheet(AndroidRadioHost host)
    {
        if (!_lyricsSheet.IsOpen)
            return;
        var lyrics = host.CurrentLyrics;
        if (!LyricsSheetLayout.CanShow(lyrics))
        {
            _lyricsSheet.Close();
            BackStateChanged?.Invoke();
            return;
        }
        var track = host.Audio.CurrentTrack;
        _lyricsSheet.Update(lyrics!, track?.Title ?? string.Empty, track?.DisplayArtist ?? string.Empty);
    }

    private void OpenLyrics()
    {
        if (_host is not { } host || host.CurrentLyrics is not { } lyrics || !LyricsSheetLayout.CanShow(lyrics))
            return;
        AndroidHaptics.Tick();
        var track = host.Audio.CurrentTrack;
        _lyricsSheet.Open(lyrics, track?.Title ?? string.Empty, track?.DisplayArtist ?? string.Empty);
        _lyricsSheet.UpdatePlayingState(IsPlaybackInProgress(host));
        _lyricsSheet.UpdatePosition(host.Audio.CurrentPosition);
        SyncStageActive();
        BackStateChanged?.Invoke();
    }

    private static void SeekFromLyrics(AndroidRadioHost host, TimeSpan position)
    {
        var isLive = host.Audio.CurrentTrack?.IsLiveStream == true;
        if (isLive || host.Audio.Duration <= TimeSpan.Zero || host.CanResumePlaybackSession)
            return;
        host.SeekPlayback(position);
    }

    // 出声了，或者引擎正缓冲着要出声：都算播放进行中，这时点一下是暂停
    private static bool IsPlaybackInProgress(AndroidRadioHost host)
        => host.Audio.IsPlaying || host.PlaybackEngine.IsBuffering;

    private async Task OnPlayPauseAsync()
    {
        if (_host is not { } host)
            return;
        if (IsPlaybackInProgress(host))
            host.Pause();
        else if (host.Audio.CurrentTrack is null && !host.CanResumePlaybackSession)
        {
            // 还没有任何曲目时，点播放即开台：AI 按时段、场景与口味选歌并开播
            var version = _foregroundVersion;
            if (!host.IsProcessing && await host.StartAiRadioStationAsync() == TrackSelectionResult.Unavailable
                && _host == host && _isForeground && version == _foregroundVersion && !host.IsProcessing
                && host.Audio.CurrentTrack is null && !host.CanResumePlaybackSession
                && !IsPlaybackInProgress(host) && !_lyricsSheet.IsOpen)
                StationUnavailable?.Invoke();
        }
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

    private void OnSleepTimerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!_isForeground || sender is not SleepTimerService timer) return;
        if (e.PropertyName != nameof(timer.Mode) &&
            !(e.PropertyName == nameof(timer.RemainingTime) && timer.RemainingTime.Ticks % TimeSpan.TicksPerMinute == 0))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isForeground || _host is not { } host || host.SleepTimer != timer) return;
            RefreshSleepTimer(host);
            UpdateHeaderIconStyles();
        });
    }

    private void RefreshSleepTimer(AndroidRadioHost host)
    {
        var minutes = Math.Ceiling(host.SleepTimer.RemainingTime.TotalMinutes);
        _sleepButton.Content = host.SleepTimer.Mode switch
        {
            SleepTimerMode.Duration => AppLanguage.T($"定时：{minutes}分", $"Sleep timer: {minutes} min"),
            SleepTimerMode.EndOfTrack => AppLanguage.T("定时：播完停", "Sleep timer: end of track"),
            _ => AppLanguage.T("定时：关", "Sleep timer: off")
        };
    }

    private void ShowSleepTimer()
    {
        if (_host is not { } host || _overlay is null) return;
        var timer = host.SleepTimer;
        var actions = new List<SheetAction>();
        void Add(string label, bool selected, Action apply) =>
            actions.Add(new SheetAction(selected ? "✓ " + label : label, () =>
            {
                if (_host != host) return;
                apply();
                Refresh();
            }, IsPrimary: selected));
        Add(AppLanguage.T("关闭定时", "Turn off timer"), timer.Mode == SleepTimerMode.Disabled, timer.CancelTimer);
        foreach (var minutes in new[] { 15, 30, 45, 60, 90 })
            Add(AppLanguage.T($"{minutes} 分钟", $"{minutes} min"),
                timer.Mode == SleepTimerMode.Duration && timer.TargetDuration == TimeSpan.FromMinutes(minutes),
                () => timer.StartDurationTimer(TimeSpan.FromMinutes(minutes)));
        if (host.Audio.CurrentTrack?.IsLiveStream != true)
            Add(AppLanguage.T("播完当前曲目后停止", "Stop after this track"),
                timer.Mode == SleepTimerMode.EndOfTrack, timer.StartEndOfTrackTimer);
        _overlay.ShowActions(AppLanguage.T("睡眠定时", "Sleep timer"), _sleepButton.Content as string, actions);
    }

    private void ToggleShuffle()
    {
        if (_host is not { } host)
            return;
        var nextShuffled = !host.Audio.IsShuffled;
        host.TogglePlaybackShuffle();
        _overlay?.ShowToast(nextShuffled
            ? AppLanguage.T("已开启随机播放", "Shuffle on")
            : AppLanguage.T("已切换顺序播放", "Shuffle off"));
        Refresh();
    }

    private void CycleRepeat()
    {
        if (_host is not { } host)
            return;
        var nextMode = AndroidRadioHost.NextRepeatMode(host.Audio.RepeatMode);
        host.CyclePlaybackRepeat();
        _overlay?.ShowToast(nextMode switch
        {
            "list" => AppLanguage.T("列表循环", "Repeat all"),
            "single" => AppLanguage.T("单曲循环", "Repeat one"),
            "none" => AppLanguage.T("关闭循环 · 播完当前列表后停止", "Repeat off · stops at end of queue"),
            _ => AppLanguage.T("AI 电台模式 · 播完由 DJ 自动选歌", "AI Radio · DJ picks what plays next")
        });
        Refresh();
    }

    private void OnDismissAiBanner()
    {
        if (_host is { } host)
            _ = host.UpdateAppearanceAsync(dismissAiBanner: true);
    }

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

    private static TextBlock MakeBannerText() => new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center
    };

    private Button MakeBannerAction(Func<string> text, Action onClick)
    {
        var button = MakePillButton(text, onClick);
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.Padding = new Thickness(12, 6);
        button.FontSize = 12;
        return button;
    }

    private Button MakeBannerDismiss(Action onClick)
    {
        var button = MakePillButton(() => "×", onClick);
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.Padding = new Thickness(9, 5);
        button.FontSize = 12;
        return button;
    }

    // 更新详情：版本、更新内容（最多三条）与更新按钮（随进展是 更新 / 安装 / 去设置 / 重试）。
    // 发布没写正文、或正文的语言与界面对不上时，只说去发布页看。下载中不弹：横幅上正显示着进度
    private void ShowUpdateDetails()
    {
        if (_host is not { } host || _overlay is null || host.PendingUpdate?.LatestVersion is not { } version)
            return;
        if (host.UpdateInstallState == AndroidUpdateInstallState.Downloading)
            return;

        var notes = host.UpdateNotesText;
        _overlay.ShowConfirm(
            AppLanguage.T($"发现新版本 {version}", $"Version {version} is available"),
            notes.Length > 0
                ? notes
                : AppLanguage.T("更新内容请前往发布页查看。", "See the release page for what's new."),
            host.UpdateActionLabel,
            () => _ = RunUpdateActionAsync(),
            isDestructive: false,
            cancelLabel: AppLanguage.T("稍后再说", "Later"));
    }

    // 「更新」按钮：下载、安装、去设置、重试都走这里
    private Task RunUpdateActionAsync()
        => _host is { } host ? UpdateAction.RunAsync(host, _overlay) : Task.CompletedTask;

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
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(12, 9),
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    private static void StyleBanner(Border banner, TextBlock text, AndroidThemePalette p)
    {
        banner.Background = p.BrushWarningTint;
        banner.BorderBrush = p.BrushAccentBorder;
        banner.BoxShadow = p.GlassShadow;
        text.Foreground = p.BrushTextPrimary;
    }

    private static TextBlock MakeUtilityLabel() => new()
    {
        FontSize = 10,
        HorizontalAlignment = HorizontalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        MaxLines = 1
    };

    private static StackPanel MakeUtilitySlot(Button iconButton, TextBlock label) => new()
    {
        Spacing = 2,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Children = { iconButton, label }
    };

    private static Button MakeIconButton(Geometry geometry, double iconSize, double buttonSize, Action onClick)
    {
        var btn = new Button
        {
            Width = buttonSize,
            Height = buttonSize,
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new PathIcon
            {
                Data = geometry,
                Width = iconSize,
                Height = iconSize
            }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Button MakeChipButton(Func<string> text, Action onClick)
    {
        var btn = new Button
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(12, 6),
            FontSize = 12,
            FontWeight = FontWeight.Medium,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        btn.Click += (_, _) => onClick();
        _labels.Register(() => btn.Content = text());
        return btn;
    }

    private Button MakePillButton(Func<string> text, Action onClick)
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

    private static string FormatPlaybackRate(float rate)
        => rate.ToString("0.0#", CultureInfo.InvariantCulture) + "x";

    private static void StylePrimaryButton(Button btn, AndroidThemePalette p)
    {
        btn.Background = p.BrushAccentGlass;
        btn.Foreground = p.BrushAccentFg;
        btn.BorderThickness = new Thickness(0);
        SyncIconForeground(btn, p.BrushAccentFg);
    }

    private static void StyleSecondaryButton(Button btn, AndroidThemePalette p)
    {
        btn.Background = p.BrushGlassChip;
        btn.Foreground = p.BrushTextPrimary;
        btn.BorderBrush = p.BrushGlassBorder;
        btn.BorderThickness = new Thickness(1);
        SyncIconForeground(btn, p.BrushTextPrimary);
    }

    private static void StyleSubtleIconButton(Button btn, AndroidThemePalette p, bool active)
    {
        var fg = active ? p.BrushAccent : p.BrushTextSecondary;
        btn.Background = active ? p.BrushGlassChip : Brushes.Transparent;
        btn.Foreground = fg;
        btn.BorderBrush = active ? p.BrushAccentBorder : Brushes.Transparent;
        btn.BorderThickness = new Thickness(1);
        SyncIconForeground(btn, fg);
    }

    // FluentTheme 会为 PathIcon 注入默认前景色，需显式同步以保证浅色模式下主按钮图标清晰反白
    private static void SyncIconForeground(Button btn, IBrush foreground)
    {
        if (btn.Content is PathIcon icon)
        {
            icon.Foreground = foreground;
            return;
        }
        if (btn.Content is Panel panel)
        {
            foreach (var child in panel.Children)
            {
                if (child is PathIcon nested)
                    nested.Foreground = foreground;
            }
        }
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
