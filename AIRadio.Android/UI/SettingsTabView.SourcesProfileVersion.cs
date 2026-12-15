using AIRadio.Android.Services;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页里音源、收听画像与版本三张卡片的刷新与操作。
/// 音源的行和画像的各段每次刷新都要现算，只在内容真的变了时才重建控件。
/// </summary>
public sealed partial class SettingsTabView
{
    private readonly List<ScrollGestureRecognizer> _lockedScrollRecognizers = [];

    private void LockPageScroll(Control from)
    {
        UnlockPageScroll();
        var presenter = from.GetVisualAncestors().OfType<ScrollContentPresenter>().FirstOrDefault();
        if (presenter is null)
            return;
        foreach (var recognizer in presenter.GestureRecognizers.OfType<ScrollGestureRecognizer>())
        {
            if (recognizer.CanVerticallyScroll)
            {
                recognizer.CanVerticallyScroll = false;
                _lockedScrollRecognizers.Add(recognizer);
            }
        }
    }

    private void UnlockPageScroll()
    {
        if (_lockedScrollRecognizers.Count == 0)
            return;
        foreach (var recognizer in _lockedScrollRecognizers)
            recognizer.CanVerticallyScroll = true;
        _lockedScrollRecognizers.Clear();
    }

    private string? _sourcesSignature;
    private string? _profileSignature;

    private void RefreshMusicSources(AndroidRadioHost host)
    {
        var sources = host.GetMusicSources();
        var policy = host.SourcePolicy;
        var signature = policy + "#" + string.Join("|", sources.Select(item => $"{item.Descriptor.Id}:{item.Enabled}"));
        if (signature == _sourcesSignature)
            return;
        _sourcesSignature = signature;

        UnlockPageScroll();
        _sourcesList.Children.Clear();
        var rowBorders = new List<Border>(sources.Count);
        for (var i = 0; i < sources.Count; i++)
        {
            var startIndex = i;
            var captured = sources[i];
            var handle = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(12, 10, 14, 10),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "☰",
                    FontSize = 16,
                    Foreground = _palette.BrushTextMuted,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            var name = new TextBlock
            {
                Text = $"{i + 1}. {AppLanguage.MusicSourceName(captured.Descriptor.Id)}",
                FontSize = 13,
                FontWeight = FontWeight.Medium,
                Foreground = _palette.BrushTextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            var toggle = new ToggleSwitch
            {
                OnContent = null,
                OffContent = null,
                MinWidth = 0,
                Padding = new Thickness(0),
                IsChecked = captured.Enabled,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            toggle.IsCheckedChanged += (_, _) =>
            {
                if (_syncingSwitches)
                    return;
                var wantEnabled = toggle.IsChecked == true;
                if (wantEnabled != captured.Enabled)
                    _ = ToggleMusicSourceAsync(captured.Descriptor.Id, wantEnabled);
            };

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 6,
                Children = { handle, name, toggle }
            };
            Grid.SetColumn(handle, 0);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(toggle, 2);

            var rowBorder = new Border
            {
                Background = _palette.BrushGlassChip,
                BorderBrush = _palette.BrushGlassBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(6, 5, 10, 5),
                Child = rowGrid
            };
            rowBorders.Add(rowBorder);

            // 按住左侧 ☰ 拖拽手柄上下拖动排序，捕获指针避免父 ScrollViewer 抢走手势
            IPointer? dragPointer = null;
            double startY = 0;
            int currentTarget = startIndex;

            void ResetDragVisuals()
            {
                rowBorder.RenderTransform = null;
                rowBorder.Opacity = 1.0;
                rowBorder.ZIndex = 0;
                foreach (var rb in rowBorders)
                    rb.BorderBrush = _palette.BrushGlassBorder;
            }

            handle.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
                    return;
                dragPointer = e.Pointer;
                startY = e.GetPosition(_sourcesList).Y;
                currentTarget = startIndex;
                // 拖动期间锁住整页竖向滑动：直接记录被锁识别器，防止重建或离树后漏解锁
                LockPageScroll(handle);
                e.Pointer.Capture(handle);
                rowBorder.Opacity = 0.88;
                rowBorder.ZIndex = 10;
                rowBorder.BorderBrush = _palette.BrushAccent;
                e.Handled = true;
            };

            handle.PointerMoved += (_, e) =>
            {
                if (!ReferenceEquals(dragPointer, e.Pointer))
                    return;
                var dy = e.GetPosition(_sourcesList).Y - startY;
                rowBorder.RenderTransform = new TranslateTransform(0, dy);
                var rowStep = Math.Max(44.0, rowBorder.Bounds.Height + _sourcesList.Spacing);
                var nextTarget = Math.Clamp(startIndex + (int)Math.Round(dy / rowStep), 0, sources.Count - 1);
                if (nextTarget != currentTarget)
                {
                    currentTarget = nextTarget;
                    for (var idx = 0; idx < rowBorders.Count; idx++)
                        rowBorders[idx].BorderBrush = idx == currentTarget || idx == startIndex
                            ? _palette.BrushAccent
                            : _palette.BrushGlassBorder;
                }
                e.Handled = true;
            };

            handle.PointerReleased += (_, e) =>
            {
                if (!ReferenceEquals(dragPointer, e.Pointer))
                    return;
                dragPointer = null;
                e.Pointer.Capture(null);
                UnlockPageScroll();
                var commitTarget = currentTarget;
                ResetDragVisuals();
                e.Handled = true;
                if (commitTarget != startIndex)
                    _ = host.MoveMusicSourceToIndexAsync(captured.Descriptor.Id, commitTarget);
            };

            handle.PointerCaptureLost += (_, _) =>
            {
                if (dragPointer is null)
                    return;
                dragPointer = null;
                UnlockPageScroll();
                ResetDragVisuals();
            };

            _sourcesList.Children.Add(rowBorder);
        }

        PopulateSegmentedBar(_sourcePolicyBar,
        [
            (AppLanguage.T("覆盖优先", "Coverage"), policy == MusicSourcePolicy.Coverage, () => { if (_host is { } h) _ = h.SetMusicSourcePolicyAsync(MusicSourcePolicy.Coverage); }),
            (AppLanguage.T("稳定优先", "Stability"), policy == MusicSourcePolicy.Stability, () => { if (_host is { } h) _ = h.SetMusicSourcePolicyAsync(MusicSourcePolicy.Stability); }),
            (AppLanguage.T("音质优先", "Quality"), policy == MusicSourcePolicy.Quality, () => { if (_host is { } h) _ = h.SetMusicSourcePolicyAsync(MusicSourcePolicy.Quality); })
        ]);
    }

    private async Task ToggleMusicSourceAsync(string id, bool enabled)
    {
        if (_host is not { } host)
            return;

        // 最后一个启用的音源关不掉：宿主回一句说明，留在这里并把开关弹回开启状态
        var error = await host.SetMusicSourceEnabledAsync(id, enabled);
        Dispatcher.UIThread.Post(() =>
        {
            _sourcesStatusText.Text = error ?? string.Empty;
            if (!string.IsNullOrEmpty(error) && _host is { } currentHost)
            {
                _sourcesSignature = null;
                RefreshMusicSources(currentHost);
            }
        });
    }

    // 这两张卡片里的行每次刷新都会重建，所以不走登记取词，文字在建的时候取
    private Button MakeRowButton(string text, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(12, 6),
            CornerRadius = new CornerRadius(999)
        };
        button.Click += (_, _) => onClick();
        StyleSecondary(button, _palette);
        return button;
    }

    private void RefreshProfile(AndroidRadioHost host)
    {
        var snapshot = host.ListeningProfile.GetSnapshot();
        var isEn = AppLanguage.Current == "en";
        var colon = isEn ? ": " : "：";
        var separator = isEn ? ", " : "、";
        string Label(string key) => AppLanguage.Get(key) + colon;

        var hasDigest = !string.IsNullOrWhiteSpace(snapshot.Digest?.Text);
        var hasImpression = !string.IsNullOrWhiteSpace(snapshot.Impression?.Text);
        var hasBlacklist = snapshot.DislikeBlacklist.Count > 0;
        var hasCard = hasDigest || hasImpression || hasBlacklist || snapshot.TopArtists.Count > 0 ||
                      snapshot.LanguageDistribution.Count > 0 || snapshot.TimeBandPreferences.Count > 0;

        var lines = new List<(string Text, bool Muted)>();
        if (!host.ListeningProfile.Enabled)
        {
            lines.Add((AppLanguage.T(
                "口味学习已关闭：DJ 暂时不参考你的收听习惯，已有的记录保留。",
                "Taste learning is off: the DJ isn't using your listening habits for now. What it learned is kept."), false));
        }
        else if (!hasCard)
        {
            lines.Add((AppLanguage.T(
                "多听几首歌，DJ 会慢慢了解你的口味。",
                "Keep listening so the DJ can learn your music taste."), false));
        }
        else
        {
            // 口味与性格印象是两处独立的水位，各缺各的，缺的那一段给一句占位
            lines.Add(hasDigest
                ? (Label("S_ProfileDigestLabel") + snapshot.Digest!.Text, false)
                : (Label("S_ProfileDigestLabel") + AppLanguage.Get("S_ProfileDigestPending"), true));
            if (hasDigest)
            {
                lines.Add((AppLanguage.T(
                    $"更新于 {snapshot.Digest!.GeneratedAt:yyyy/M/d}",
                    $"Updated {snapshot.Digest.GeneratedAt:yyyy/M/d}"), true));
            }

            if (host.ListeningProfile.ChatLearningEnabled)
                lines.Add(hasImpression
                    ? (Label("S_ProfileImpressionLabel") + snapshot.Impression!.Text, false)
                    : (Label("S_ProfileImpressionLabel") + AppLanguage.Get("S_ProfileImpressionPending"), true));

            AddIfAny(lines, Label("S_ProfilePersonaLabel"),
                snapshot.PersonaTraits.Select(trait => ListeningPersona.TraitText(trait, isEn)), separator);
            AddIfAny(lines, Label("S_ProfileTopArtistsLabel"),
                snapshot.TopArtists.Take(8).Select(artist => artist.PlayCount > 0 ? $"{artist.Artist} ×{artist.PlayCount}" : artist.Artist),
                separator);
            AddIfAny(lines, Label("S_ProfileAvoidArtistsLabel"),
                snapshot.AvoidArtists.Select(artist => artist.Artist), separator);
            AddIfAny(lines, Label("S_ProfileLanguageMixLabel"),
                [ListeningPersona.FormatLanguageMix(snapshot.LanguageDistribution, isEn, " · ")], " · ");
            AddIfAny(lines, Label("S_ProfileTimeBandsLabel"),
                ListeningPersona.TimeBandOrder
                    .Where(snapshot.TimeBandPreferences.ContainsKey)
                    .Select(band => (Label: ListeningPersona.TimeBandLabel(band, isEn),
                        Summary: ListeningPersona.FormatTimeBandSummary(snapshot.TimeBandPreferences[band], isEn)))
                    .Where(item => item.Summary.Length > 0)
                    .Select(item => item.Label + colon + item.Summary),
                " / ");
        }

        var signature = string.Join("\u0001", lines.Select(line => line.Text)) + "\u0002" +
                        string.Join("\u0001", snapshot.DislikeBlacklist.Select(item => item.Title + "\u0001" + item.Artist));
        if (signature == _profileSignature)
            return;
        _profileSignature = signature;

        _profileSections.Children.Clear();
        foreach (var (text, muted) in lines)
            _profileSections.Children.Add(MakeProfileLine(text, muted));
        if (!hasBlacklist)
            return;

        var blacklistHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { MakeProfileLine(AppLanguage.Get("S_ProfileBlacklistLabel")), MakeRowButton(AppLanguage.T("全部移除", "Remove all"), ClearBlacklist) }
        };
        Grid.SetColumn(blacklistHeader.Children[1], 1);
        _profileSections.Children.Add(blacklistHeader);
        foreach (var item in snapshot.DislikeBlacklist)
        {
            // 条目必有非空歌手（构建条件），空标题时显示歌手即可
            var display = string.IsNullOrWhiteSpace(item.Title) ? item.Artist : $"{item.Title} - {item.Artist}";
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8,
                Children = { MakeProfileLine(display), MakeRowButton(AppLanguage.Get("S_ProfileRemoveItem"), () => RemoveBlacklist(item)) }
            };
            Grid.SetColumn(row.Children[1], 1);
            _profileSections.Children.Add(row);
        }

        _profileSections.Children.Add(MakeProfileLine(AppLanguage.Get("S_ProfileBlacklistExpiryHint"), muted: true));
    }

    private static void AddIfAny(List<(string Text, bool Muted)> lines, string label, IEnumerable<string> values, string separator)
    {
        var items = values.Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        if (items.Count > 0)
            lines.Add((label + string.Join(separator, items), false));
    }

    private TextBlock MakeProfileLine(string text, bool muted = false) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Foreground = muted ? _palette.BrushTextMuted : _palette.BrushTextSecondary
    };

    private void RemoveBlacklist(ProfileMusicRef item)
    {
        if (_host is not { } host)
            return;

        // 两处都没有匹配（陈旧条目）时只刷新，不发「已移除」的假确认
        var removed = host.RemoveProfileBlacklist(item.Title, item.Artist);
        _profileStatusText.Text = removed
            ? AppLanguage.T("已移除，DJ 不再回避它", "Removed — the DJ won't avoid it anymore")
            : string.Empty;
    }

    // 「不爱听的歌」整份移除：长期画像与本次会话两处一起撤
    private void ClearBlacklist()
    {
        if (_host is not { } host)
            return;

        foreach (var item in host.ListeningProfile.GetSnapshot().DislikeBlacklist)
            host.RemoveProfileBlacklist(item.Title, item.Artist);
        _profileStatusText.Text = AppLanguage.T("已全部移除，DJ 不再回避这些歌", "Removed — the DJ won't avoid these anymore");
    }

    private async Task RegenerateProfileDigestAsync()
    {
        if (_host is not { } host)
            return;

        _regenerateProfileBtn.IsEnabled = false;
        _profileStatusText.Text = AppLanguage.T("正在归纳…", "Summarizing…");
        try
        {
            var message = await host.RegenerateProfileDigestAsync();
            Dispatcher.UIThread.Post(() => _profileStatusText.Text = message);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _regenerateProfileBtn.IsEnabled = true);
        }
    }

    // 状态行在 Refresh 里跟着宿主的状态取词（按下后先是「正在检查」，查完换成结果），这里只管按钮
    private async Task CheckForUpdateNowAsync()
    {
        if (_host is not { } host)
            return;

        _checkUpdateBtn.IsEnabled = false;
        try
        {
            await host.CheckForUpdateAsync(force: true);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _checkUpdateBtn.IsEnabled = true);
        }
    }
}
