using AIRadio.Android.Platform;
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

namespace AIRadio.Android.UI;

/// <summary>
/// 设置页里音源、收听画像与版本三张卡片的刷新与操作。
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
        var credSig = string.Join(",",
            host.SourceCredentials.IsConfigured(CredentialSource.OpenSubsonic),
            host.SourceCredentials.IsConfigured(CredentialSource.Jamendo));
        var signature = policy + "#" + credSig + "#" + string.Join("|", sources.Select(item => $"{item.Descriptor.Id}:{item.Enabled}"));
        if (signature == _sourcesSignature)
            return;
        _sourcesSignature = signature;

        UnlockPageScroll();
        var management = _sourcesList.Children.OfType<AIRadio.Desktop.Views.PluginManagementPanel>().FirstOrDefault();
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
                Text = $"{i + 1}. {captured.Descriptor.LocalizedName}",
                FontSize = 13,
                FontWeight = FontWeight.Medium,
                Foreground = _palette.BrushTextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            var toggle = new SafeToggleSwitch
            {
                AccessibleTitle = () => captured.Descriptor.LocalizedName,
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

            var trailing = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (TryMapCredentialSource(captured.Descriptor.Id, out var credSource))
            {
                var configured = host.SourceCredentials.IsConfigured(credSource);
                var capturedCred = credSource;
                var cfgBtn = new Button
                {
                    Content = configured ? AppLanguage.T("已配置", "Configured") : AppLanguage.T("配置", "Set up"),
                    FontSize = 11,
                    Padding = new Thickness(10, 5),
                    CornerRadius = new CornerRadius(999),
                    Background = configured ? _palette.BrushWarningTint : _palette.BrushGlassChip,
                    Foreground = configured ? _palette.BrushAccent : _palette.BrushTextSecondary,
                    BorderBrush = configured ? _palette.BrushAccentBorder : _palette.BrushGlassBorder,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center
                };
                cfgBtn.Click += (_, _) => _ = OpenCredentialSheetAsync(capturedCred);
                trailing.Children.Add(cfgBtn);
            }
            else if (string.Equals(captured.Descriptor.Id, "audius", StringComparison.OrdinalIgnoreCase))
            {
                var termsBtn = new Button
                {
                    Content = AppLanguage.T("条款", "Terms"),
                    FontSize = 11,
                    Padding = new Thickness(10, 5),
                    CornerRadius = new CornerRadius(999),
                    Background = _palette.BrushGlassChip,
                    Foreground = _palette.BrushTextSecondary,
                    BorderBrush = _palette.BrushGlassBorder,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center
                };
                termsBtn.Click += (_, _) => OpenAudiusInfoSheet(host);
                trailing.Children.Add(termsBtn);
            }
            trailing.Children.Add(toggle);

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 6,
                Children = { handle, name, trailing }
            };
            Grid.SetColumn(handle, 0);
            Grid.SetColumn(name, 1);
            Grid.SetColumn(trailing, 2);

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
                    AndroidHaptics.Tick();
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

        if (host.MusicBroker.PluginManager is { } manager)
            _sourcesList.Children.Add(management ?? new AIRadio.Desktop.Views.PluginManagementPanel(manager,
                host.TryOpenPluginAppInfo, prepareCompanion: host.PrepareCompanion));
        if (host.MusicBroker.PluginManager != null || host.MusicBroker.Plugins.Count != 0)
            _sourcesList.Children.Add(new AIRadio.Desktop.Views.MusicPluginPanel(host.MusicBroker, host.Audio));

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

        var error = await host.SetMusicSourceEnabledAsync(id, enabled);
        Dispatcher.UIThread.Post(() =>
        {
            if (!string.IsNullOrEmpty(error))
            {
                _overlay?.ShowToast(error);
                if (_host is { } currentHost)
                {
                    _sourcesSignature = null;
                    RefreshMusicSources(currentHost);
                }
            }
        });
    }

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
                "口味学习已关闭：DJ 暂时不参考你的收听习惯，已有记录仍会保留。",
                "Taste learning is off: the DJ won't use your listening habits for now. Saved history is kept."), false));
        }
        else if (!hasCard)
        {
            lines.Add((AppLanguage.T(
                "多听几首歌，DJ 会慢慢摸清你的口味。",
                "Keep listening so the DJ can learn your taste."), false));
        }
        else
        {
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

        var removed = host.RemoveProfileBlacklist(item.Title, item.Artist);
        if (removed)
            _overlay?.ShowToast(AppLanguage.T("已移除，DJ 将不再回避这首歌", "Removed from avoid list"));
    }

    private void ClearBlacklist()
    {
        if (_host is not { } host)
            return;

        foreach (var item in host.ListeningProfile.GetSnapshot().DislikeBlacklist)
            host.RemoveProfileBlacklist(item.Title, item.Artist);
        _overlay?.ShowToast(AppLanguage.T("已清空回避列表", "Cleared avoid list"));
    }

    private async Task RegenerateProfileDigestAsync()
    {
        if (_host is not { } host)
            return;

        _regenerateProfileBtn.IsEnabled = false;
        _overlay?.ShowToast(AppLanguage.T("正在重新归纳口味…", "Updating taste summary…"));
        try
        {
            var message = await host.RegenerateProfileDigestAsync();
            Dispatcher.UIThread.Post(() => _overlay?.ShowToast(message));
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _regenerateProfileBtn.IsEnabled = true);
        }
    }

    private async Task CheckForUpdateNowAsync()
    {
        if (_host is not { } host)
            return;

        _checkUpdateBtn.IsEnabled = false;
        try
        {
            await host.CheckForUpdateAsync(force: true);
            // 之前已发现更新时状态行照旧说更新的事：这一次没查成要另外说一声
            if (host.UpdateCheckFailed && host.PendingUpdate is not null)
                Dispatcher.UIThread.Post(() => _overlay?.ShowToast(host.UpdateCheckFailureText));
        }
        finally
        {
            Dispatcher.UIThread.Post(() => _checkUpdateBtn.IsEnabled = true);
        }
    }
}
