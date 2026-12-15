using AIRadio.Android.Platform;
using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;
using Path = Avalonia.Controls.Shapes.Path;

namespace AIRadio.Android.UI;

/// <summary>
/// Android 移动端复古电台主壳：顶部状态栏、4 页签切换（电台 / AI DJ / 发现 / 设置）、
/// 跨页签迷你播控条与全局深浅色 + 5 套配色动态同步。
/// </summary>
public sealed class RadioShellView : UserControl
{
    private readonly Border _topBar;
    private readonly Path _winterSnowflakeIcon;
    private readonly Canvas _winterHollyEmblem;
    private readonly TextBlock _brandTitle;
    private readonly Border _aiStatusPill;
    private readonly TextBlock _aiStatusBadge;

    private readonly RadioTabView _radioTab = new();
    private readonly ChatTabView _chatTab = new();
    private readonly DiscoverTabView _discoverTab = new();
    private readonly SettingsTabView _settingsTab = new();
    private readonly Control[] _tabs;

    private readonly Border _miniPlayer;
    private readonly TextBlock _miniTitle;
    private readonly Button _miniPlayPauseBtn;
    private readonly Button _miniNextBtn;

    private readonly Border _bottomNavBorder;
    private readonly Border _keyboardSpacer;
    private readonly Button[] _navButtons = new Button[4];

    private AndroidRadioHost? _host;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "blue");
    private int _activeTab;
    private bool _isForeground = true;
    private bool _keyboardVisible;
    private double _keyboardBottomDip;
    private string _appliedLanguage = string.Empty;
    private TopLevel? _attachedTopLevel;

    internal event Action<bool>? CanHandleBackChanged;
    internal bool CanHandleBack =>
        (_activeTab == 0 && _radioTab.CanHandleBack) ||
        (_activeTab == 3 && _settingsTab.CanHandleBack);

    public RadioShellView()
    {
        _tabs = [_radioTab, _chatTab, _discoverTab, _settingsTab];
        _radioTab.OpenFreeAiSetupRequested += () =>
        {
            SwitchTab(3);
            _settingsTab.ExpandFreeAiSetup();
        };
        _radioTab.BackStateChanged += NotifyCanHandleBack;
        _settingsTab.BackStateChanged += NotifyCanHandleBack;

        // 顶部通透液态玻璃栏（冬日圣诞显示桌面同款雪花与双叶冬青浆果徽标）
        _winterSnowflakeIcon = new Path
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.7,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
            IsVisible = false,
            Data = Geometry.Parse("M12,2 L12,22 M9.5,4.5 L12,7 L14.5,4.5 M9.5,19.5 L12,17 L14.5,19.5 M3.3,7 L20.7,17 M4.5,10.2 L7.6,9.5 L6.7,6.3 M19.5,13.8 L16.4,14.5 L17.3,17.7 M20.7,7 L3.3,17 M17.3,6.3 L16.4,9.5 L19.5,10.2 M6.7,17.7 L7.6,14.5 L4.5,13.8")
        };
        var hollyBerry1 = new Ellipse { Width = 2.8, Height = 2.8, Fill = new SolidColorBrush(Color.Parse("#FFEF4444")) };
        Canvas.SetLeft(hollyBerry1, 4.0);
        Canvas.SetTop(hollyBerry1, 4.8);
        var hollyBerry2 = new Ellipse { Width = 2.6, Height = 2.6, Fill = new SolidColorBrush(Color.Parse("#FFEF4444")) };
        Canvas.SetLeft(hollyBerry2, 6.2);
        Canvas.SetTop(hollyBerry2, 5.4);
        _winterHollyEmblem = new Canvas
        {
            Width = 12,
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            IsVisible = false,
            Children =
            {
                new Path { Fill = new SolidColorBrush(Color.Parse("#FF2E8B57")), Data = Geometry.Parse("M6,6 C3.6,3.6 1.2,4.2 0.8,6.6 C2.6,8.2 4.6,8.0 6,6 Z") },
                new Path { Fill = new SolidColorBrush(Color.Parse("#FF3DA36B")), Data = Geometry.Parse("M6,6 C8.4,3.6 10.8,4.2 11.2,6.6 C9.4,8.2 7.4,8.0 6,6 Z") },
                hollyBerry1,
                hollyBerry2
            }
        };
        _brandTitle = new TextBlock
        {
            Text = "TuanRadio FM",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _aiStatusBadge = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _aiStatusPill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 3),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _aiStatusBadge
        };
        var topGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*"),
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { _winterSnowflakeIcon, _brandTitle, _winterHollyEmblem, _aiStatusPill } }
            }
        };
        Grid.SetColumn((Control)topGrid.Children[0], 0);

        _topBar = new Border
        {
            Padding = new Thickness(16, 10, 16, 6),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Child = topGrid
        };

        // 主内容区
        var contentHost = new Grid();
        foreach (var tab in _tabs)
            contentHost.Children.Add(tab);

        // 跨页签迷你播控条
        _miniTitle = new TextBlock
        {
            Text = string.Empty,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var miniJumpBtn = new Button
        {
            Content = _miniTitle,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(4, 2)
        };
        miniJumpBtn.Click += (_, _) => SwitchTab(0);

        _miniPlayPauseBtn = new Button
        {
            Content = "▶",
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(12, 6),
            FontSize = 12
        };
        _miniPlayPauseBtn.Click += async (_, _) =>
        {
            if (_host is not { } h) return;
            if (h.Audio.IsPlaying) h.Pause(); else await h.PlayAsync();
        };

        _miniNextBtn = new Button
        {
            Content = "⏭",
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(11, 6),
            FontSize = 12
        };
        _miniNextBtn.Click += (_, _) => _host?.Next();

        var miniGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8,
            Children = { miniJumpBtn, _miniPlayPauseBtn, _miniNextBtn }
        };
        Grid.SetColumn(miniJumpBtn, 0);
        Grid.SetColumn(_miniPlayPauseBtn, 1);
        Grid.SetColumn(_miniNextBtn, 2);

        _miniPlayer = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(22),
            Margin = new Thickness(14, 4, 14, 4),
            Padding = new Thickness(14, 7),
            BorderThickness = new Thickness(1),
            Child = miniGrid
        };

        // 悬浮液态玻璃胶囊底部导航栏（iOS Liquid Glass Dock）
        var navGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            ColumnSpacing = 4
        };
        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            var btn = new Button
            {
                CornerRadius = new CornerRadius(22),
                Padding = new Thickness(6, 10),
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            btn.Click += (_, _) => SwitchTab(idx);
            _navButtons[i] = btn;
            Grid.SetColumn(btn, i);
            navGrid.Children.Add(btn);
        }

        _bottomNavBorder = new Border
        {
            CornerRadius = new CornerRadius(28),
            Margin = new Thickness(14, 4, 14, 10),
            Padding = new Thickness(6),
            BorderThickness = new Thickness(1),
            Child = navGrid
        };

        _keyboardSpacer = new Border { Height = 0, Background = Brushes.Transparent };

        var shell = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto"),
            Children = { _topBar, contentHost, _miniPlayer, _bottomNavBorder, _keyboardSpacer }
        };
        Grid.SetRow(_topBar, 0);
        Grid.SetRow(contentHost, 1);
        Grid.SetRow(_miniPlayer, 2);
        Grid.SetRow(_bottomNavBorder, 3);
        Grid.SetRow(_keyboardSpacer, 4);

        Content = shell;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        ApplyLanguage();
        ApplyTheme(_palette);
        SwitchTab(0);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_attachedTopLevel is not null)
            _attachedTopLevel.BackRequested -= OnBackRequested;
        _attachedTopLevel = TopLevel.GetTopLevel(this);
        if (_attachedTopLevel is not null)
            _attachedTopLevel.BackRequested += OnBackRequested;
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_attachedTopLevel is not null)
        {
            _attachedTopLevel.BackRequested -= OnBackRequested;
            _attachedTopLevel = null;
        }
    }

    internal bool TryHandleBack()
    {
        if (_activeTab == 0 && _radioTab.TryHandleBack())
        {
            NotifyCanHandleBack();
            return true;
        }

        if (_activeTab == 3 && _settingsTab.TryHandleBack())
        {
            NotifyCanHandleBack();
            return true;
        }

        return false;
    }

    private void NotifyCanHandleBack() => CanHandleBackChanged?.Invoke(CanHandleBack);

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (TryHandleBack())
            e.Handled = true;
    }

    internal void Attach(AndroidRadioHost host)
    {
        if (ReferenceEquals(_host, host))
        {
            ApplyLanguage();
            RefreshAll();
            return;
        }

        Detach();
        _host = host;
        _host.StateUpdated += OnHostStateUpdated;
        _host.PositionUpdated += OnHostPositionUpdated;
        _host.LyricsUpdated += OnHostLyricsUpdated;
        _host.ChatUpdated += OnHostChatUpdated;
        _host.SettingsUpdated += OnHostSettingsUpdated;

        _radioTab.Attach(host);
        _chatTab.Attach(host);
        _discoverTab.Attach(host);
        _settingsTab.Attach(host);

        ApplySettingsTheme();
        ApplyLanguage();
        RefreshAll();
        _ = RefreshWhenCharactersReadyAsync(host);
    }

    // 自定义主播在宿主构造时就开始读，界面挂上来时多半还没读完：读完补一次刷新，主播芯片里才有它们
    private async Task RefreshWhenCharactersReadyAsync(AndroidRadioHost host)
    {
        await host.CharactersReady;
        if (ReferenceEquals(_host, host))
            Dispatcher.UIThread.Post(RefreshAll);
    }

    internal void Detach()
    {
        if (_host is { } host)
        {
            host.StateUpdated -= OnHostStateUpdated;
            host.PositionUpdated -= OnHostPositionUpdated;
            host.LyricsUpdated -= OnHostLyricsUpdated;
            host.ChatUpdated -= OnHostChatUpdated;
            host.SettingsUpdated -= OnHostSettingsUpdated;
            _host = null;
        }

        _radioTab.Detach();
        _chatTab.Detach();
        _discoverTab.Detach();
        _settingsTab.Detach();
    }

    internal void SetForegroundActive(bool active)
    {
        if (!active)
            _chatTab.CancelVoiceHold();
        _isForeground = active;
        _radioTab.SetForegroundActive(_isForeground && _activeTab == 0);
        _chatTab.SetForegroundActive(_isForeground && _activeTab == 1);
        _settingsTab.SetForegroundActive(_isForeground && _activeTab == 3);
    }

    internal void SetKeyboardInset(double bottomDip, bool visible)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var clamped = visible ? Math.Max(0, bottomDip) : 0;
            if (_keyboardVisible == visible && Math.Abs(_keyboardBottomDip - clamped) < 0.5)
                return;
            _keyboardVisible = visible;
            _keyboardBottomDip = clamped;
            _keyboardSpacer.Height = clamped;
            _bottomNavBorder.IsVisible = !visible;
            UpdateMiniPlayer();
            if (visible && _activeTab == 1)
                _chatTab.ScrollToLatest();
        });
    }

    private void SwitchTab(int index)
    {
        var target = Math.Clamp(index, 0, _tabs.Length - 1);
        if (target == 3 && _activeTab == 3)
        {
            _settingsTab.TryHandleBack();
            return;
        }

        _activeTab = target;
        if (_activeTab != 1)
            _chatTab.CancelVoiceHold();
        for (var i = 0; i < _tabs.Length; i++)
            _tabs[i].IsVisible = i == _activeTab;

        _radioTab.SetForegroundActive(_isForeground && _activeTab == 0);
        _chatTab.SetForegroundActive(_isForeground && _activeTab == 1);
        _settingsTab.SetForegroundActive(_isForeground && _activeTab == 3);
        UpdateNavStyles();
        UpdateMiniPlayer();
        NotifyCanHandleBack();
    }

    private void OnHostStateUpdated() => Dispatcher.UIThread.Post(RefreshAll);
    private void OnHostPositionUpdated() => Dispatcher.UIThread.Post(() => _radioTab.RefreshPosition());
    private void OnHostLyricsUpdated() => Dispatcher.UIThread.Post(() => _radioTab.RefreshLyrics());
    private void OnHostChatUpdated() => Dispatcher.UIThread.Post(() => _chatTab.Refresh());
    private void OnHostSettingsUpdated() => Dispatcher.UIThread.Post(() =>
    {
        ApplyLanguage();
        ApplySettingsTheme();
        RefreshAll();
    });

    // 语言确实变了才重刷各页的静态文案：主题切换等设置更新不会触发重建
    private void ApplyLanguage()
    {
        if (_appliedLanguage == AppLanguage.Current)
            return;

        _appliedLanguage = AppLanguage.Current;
        var navLabels = new[]
        {
            AppLanguage.T("📻 电台", "📻 Radio"),
            AppLanguage.T("💬 AI DJ", "💬 AI DJ"),
            AppLanguage.T("🔎 发现", "🔎 Discover"),
            AppLanguage.T("⚙ 设置", "⚙ Settings")
        };
        for (var i = 0; i < _navButtons.Length; i++)
            _navButtons[i].Content = NavLabel(navLabels[i]);
        _radioTab.ApplyLanguage();
        _chatTab.ApplyLanguage();
        _discoverTab.ApplyLanguage();
        _settingsTab.ApplyLanguage();
    }

    // 英文标签比中文长：窄屏或大字号下放不下时换行显示，而不是被截掉；放得下时与纯文本一样
    private static TextBlock NavLabel(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center
    };

    private void ApplySettingsTheme()
    {
        if (_host is not { } host)
            return;
        var s = host.SettingsStore.Current;
        var palette = AndroidThemePalette.Resolve(s.IsDarkTheme, s.AccentPalette);
        (Avalonia.Application.Current as App)?.ApplyPalette(palette);
        // 与桌面共用的像素头像靠它知道现在是不是冬日圣诞（要不要戴圣诞帽）
        AccentPalettes.Apply(s.AccentPalette);
        ApplyTheme(palette);
    }

    private void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        Background = palette.BrushBackdrop;

        var isWinter = AndroidSpectrumStyles.IsWinterPalette(palette.Key);
        _topBar.Background = Brushes.Transparent;
        _winterSnowflakeIcon.IsVisible = isWinter;
        _winterSnowflakeIcon.Stroke = palette.IsDark ? palette.BrushPeak : palette.BrushAccentSecondary;
        _winterHollyEmblem.IsVisible = isWinter;
        _brandTitle.Foreground = palette.BrushTextPrimary;
        _aiStatusPill.Background = palette.BrushGlassChip;
        _aiStatusPill.BorderBrush = palette.BrushGlassBorder;
        _aiStatusBadge.Foreground = palette.BrushAccent;

        _miniPlayer.Background = palette.BrushGlassDock;
        _miniPlayer.BorderBrush = palette.BrushGlassBorder;
        _miniPlayer.BoxShadow = palette.GlassShadow;
        _miniTitle.Foreground = palette.BrushTextPrimary;
        _miniPlayPauseBtn.Background = palette.BrushAccentGlass;
        _miniPlayPauseBtn.Foreground = palette.BrushAccentFg;
        _miniPlayPauseBtn.BorderThickness = new Thickness(0);
        _miniNextBtn.Background = palette.BrushGlassChip;
        _miniNextBtn.Foreground = palette.BrushTextPrimary;
        _miniNextBtn.BorderBrush = palette.BrushGlassBorder;
        _miniNextBtn.BorderThickness = new Thickness(1);

        _bottomNavBorder.Background = palette.BrushGlassDock;
        _bottomNavBorder.BorderBrush = palette.BrushGlassBorder;
        _bottomNavBorder.BoxShadow = palette.DockShadow;

        _radioTab.ApplyTheme(palette);
        _chatTab.ApplyTheme(palette);
        _discoverTab.ApplyTheme(palette);
        _settingsTab.ApplyTheme(palette);
        UpdateNavStyles();
    }

    private void UpdateNavStyles()
    {
        for (var i = 0; i < _navButtons.Length; i++)
        {
            var active = i == _activeTab;
            _navButtons[i].Background = active ? _palette.BrushAccentGlass : Brushes.Transparent;
            _navButtons[i].Foreground = active ? _palette.BrushAccentFg : _palette.BrushTextSecondary;
            _navButtons[i].BorderThickness = new Thickness(0);
        }
    }

    private void RefreshAll()
    {
        if (_host is not { } host)
            return;

        _aiStatusBadge.Text = host.IsAiConfigured ? $"AI · {host.Dj.DjName}" : AppLanguage.T("AI 待开启", "AI DJ off");
        _radioTab.Refresh();
        _chatTab.Refresh();
        _discoverTab.Refresh();
        _settingsTab.Refresh();
        UpdateMiniPlayer();
    }

    private void UpdateMiniPlayer()
    {
        if (_keyboardVisible || _host is not { } host || _activeTab == 0 || host.Audio.CurrentTrack is null)
        {
            _miniPlayer.IsVisible = false;
            return;
        }

        var track = host.Audio.CurrentTrack;
        _miniPlayer.IsVisible = true;
        _miniTitle.Text = $"♪ {track.Title} — {track.DisplayArtist}";
        _miniPlayPauseBtn.Content = host.Audio.IsPlaying ? "❚❚" : "▶";
    }
}
