using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// Android 移动端复古电台主壳：顶部状态栏、4 页签切换（电台 / AI DJ / 发现 / 设置）、
/// 跨页签迷你播控条与全局深浅色 + 5 套配色动态同步。
/// </summary>
public sealed class RadioShellView : UserControl
{
    private readonly Border _topBar;
    private readonly TextBlock _brandTitle;
    private readonly TextBlock _aiStatusBadge;
    private readonly Button _quickThemeButton;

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
    private readonly Button[] _navButtons = new Button[4];

    private AndroidRadioHost? _host;
    private AndroidThemePalette _palette = AndroidThemePalette.Resolve(true, "amber");
    private int _activeTab;
    private bool _isForeground = true;
    private string _appliedLanguage = string.Empty;

    public RadioShellView()
    {
        _tabs = [_radioTab, _chatTab, _discoverTab, _settingsTab];
        _radioTab.OpenFreeAiSetupRequested += () => SwitchTab(3);

        // 顶部紧凑栏
        _brandTitle = new TextBlock
        {
            Text = "TuanRadio FM",
            FontSize = 17,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _aiStatusBadge = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        _quickThemeButton = new Button
        {
            Content = "☀/🌙",
            FontSize = 12,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 5)
        };
        _quickThemeButton.Click += (_, _) =>
        {
            if (_host is { } h)
                _ = h.UpdateAppearanceAsync(isDark: !h.SettingsStore.Current.IsDarkTheme);
        };

        var topGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Children = { _brandTitle, _aiStatusBadge } },
                _quickThemeButton
            }
        };
        Grid.SetColumn((Control)topGrid.Children[0], 0);
        Grid.SetColumn(_quickThemeButton, 1);

        _topBar = new Border
        {
            Padding = new Thickness(14, 10, 14, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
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
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 5),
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
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 5),
            FontSize = 12
        };
        _miniNextBtn.Click += (_, _) => _host?.Next();

        var miniGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 6,
            Children = { miniJumpBtn, _miniPlayPauseBtn, _miniNextBtn }
        };
        Grid.SetColumn(miniJumpBtn, 0);
        Grid.SetColumn(_miniPlayPauseBtn, 1);
        Grid.SetColumn(_miniNextBtn, 2);

        _miniPlayer = new Border
        {
            IsVisible = false,
            Padding = new Thickness(12, 6),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = miniGrid
        };

        // 底部导航栏（标签文字随界面语言，见 ApplyLanguage）
        var navGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            ColumnSpacing = 6
        };
        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            var btn = new Button
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(6, 10),
                FontSize = 12,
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
            Padding = new Thickness(10, 8, 10, 10),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = navGrid
        };

        var shell = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"),
            Children = { _topBar, contentHost, _miniPlayer, _bottomNavBorder }
        };
        Grid.SetRow(_topBar, 0);
        Grid.SetRow(contentHost, 1);
        Grid.SetRow(_miniPlayer, 2);
        Grid.SetRow(_bottomNavBorder, 3);

        Content = shell;
        ApplyLanguage();
        ApplyTheme(_palette);
        SwitchTab(0);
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
        _settingsTab.SetForegroundActive(_isForeground && _activeTab == 3);
    }

    private void SwitchTab(int index)
    {
        _activeTab = Math.Clamp(index, 0, _tabs.Length - 1);
        if (_activeTab != 1)
            _chatTab.CancelVoiceHold();
        for (var i = 0; i < _tabs.Length; i++)
            _tabs[i].IsVisible = i == _activeTab;

        _radioTab.SetForegroundActive(_isForeground && _activeTab == 0);
        _settingsTab.SetForegroundActive(_isForeground && _activeTab == 3);
        UpdateNavStyles();
        UpdateMiniPlayer();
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
        (Avalonia.Application.Current as App)?.ApplyThemeVariant(s.IsDarkTheme);
        // 与桌面共用的像素头像靠它知道现在是不是冬日圣诞（要不要戴圣诞帽）
        AccentPalettes.Apply(s.AccentPalette);
        ApplyTheme(palette);
    }

    private void ApplyTheme(AndroidThemePalette palette)
    {
        _palette = palette;
        Background = palette.BrushPage;

        _topBar.Background = palette.BrushSurface;
        _topBar.BorderBrush = palette.BrushBorder;
        _brandTitle.Foreground = palette.BrushTextPrimary;
        _aiStatusBadge.Foreground = palette.BrushAccent;
        _quickThemeButton.Background = palette.BrushElevated;
        _quickThemeButton.Foreground = palette.BrushTextPrimary;
        _quickThemeButton.BorderBrush = palette.BrushBorder;
        _quickThemeButton.BorderThickness = new Thickness(1);

        _miniPlayer.Background = palette.BrushSurface;
        _miniPlayer.BorderBrush = palette.BrushBorder;
        _miniTitle.Foreground = palette.BrushTextPrimary;
        _miniPlayPauseBtn.Background = palette.BrushAccent;
        _miniPlayPauseBtn.Foreground = palette.BrushAccentFg;
        _miniNextBtn.Background = palette.BrushElevated;
        _miniNextBtn.Foreground = palette.BrushTextPrimary;

        _bottomNavBorder.Background = palette.BrushSurface;
        _bottomNavBorder.BorderBrush = palette.BrushBorder;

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
            _navButtons[i].Background = active ? _palette.BrushAccent : Brushes.Transparent;
            _navButtons[i].Foreground = active ? _palette.BrushAccentFg : _palette.BrushTextSecondary;
            _navButtons[i].BorderThickness = new Thickness(0);
        }
    }

    private void RefreshAll()
    {
        if (_host is not { } host)
            return;

        _aiStatusBadge.Text = host.IsAiConfigured ? $"AI · {host.Dj.DjName}" : AppLanguage.T("AI 待开启", "AI DJ off");
        _quickThemeButton.Content = host.SettingsStore.Current.IsDarkTheme
            ? AppLanguage.T("🌙 深色", "🌙 Dark")
            : AppLanguage.T("☀ 浅色", "☀ Light");
        _radioTab.Refresh();
        _chatTab.Refresh();
        _discoverTab.Refresh();
        _settingsTab.Refresh();
        UpdateMiniPlayer();
    }

    private void UpdateMiniPlayer()
    {
        if (_host is not { } host || _activeTab == 0 || host.Audio.CurrentTrack is null)
        {
            _miniPlayer.IsVisible = false;
            return;
        }

        var track = host.Audio.CurrentTrack;
        _miniPlayer.IsVisible = true;
        _miniTitle.Text = $"♪ {track.Title} — {track.DisplayArtist}";
        _miniPlayPauseBtn.Content = host.Audio.IsPlaying ? "⏸" : "▶";
    }
}
