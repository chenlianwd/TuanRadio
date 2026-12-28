using System;
using System.Linq;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Button = Avalonia.Controls.Button;
using Color = Avalonia.Media.Color;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static AIRadio.Desktop.Services.AppLanguage;

namespace AIRadio.Desktop.Views;

// Shared by the desktop drawer and the Android sheet. Only the current page creates controls.
internal sealed class BatchRematchPanel : StackPanel, IDisposable
{
    private const int PageSize = 6;
    private readonly BatchRematch _batch;
    private readonly TextBlock _progress = Label("", muted: true);
    private readonly TextBlock _counts = Label("", muted: true);
    private readonly ComboBox? _target;
    private readonly ComboBox? _origin;
    private readonly WrapPanel _commands = new() { ItemSpacing = 6, LineSpacing = 6 };
    private readonly StackPanel _page = new() { Spacing = 8 };
    private int _offset;
    private bool _disposed;
    private bool _busy;

    public BatchRematchPanel(BatchRematch batch)
    {
        _batch = batch;
        Spacing = 8;
        if (batch.PluginTargets.Count > 0)
        {
            Children.Add(Label(T($"匹配范围 · {batch.Rows.Count} 首", $"Match scope · {batch.Rows.Count} tracks"), heading: true));
            _target = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
            _target.Items.Add(batch.Scope);
            foreach (var source in batch.PluginTargets)
                _target.Items.Add(T("仅搜索插件 · ", "Only search plugin · ") + source.LocalizedName);
            _target.SelectedIndex = 0;
            _target.SelectionChanged += (_, _) =>
            {
                int index = _target.SelectedIndex;
                if (index >= 0) batch.ChooseTarget(index == 0 ? null : batch.PluginTargets[index - 1].Id);
            };
            Children.Add(_target);
        }
        else Children.Add(Label($"{batch.Scope} · {batch.Rows.Count}", heading: true));
        if (batch.OriginFilters.Count > 1)
        {
            _origin = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
            _origin.Items.Add(T($"全部原音源 ({batch.TotalCount})", $"All original sources ({batch.TotalCount})"));
            foreach (var origin in batch.OriginFilters)
                _origin.Items.Add(T("仅筛原音源 · ", "Original source · ") + $"{origin.Label} ({origin.Count})");
            _origin.SelectedIndex = 0;
            _origin.SelectionChanged += (_, _) =>
            {
                int index = _origin.SelectedIndex;
                if (index >= 0)
                {
                    _offset = 0;
                    batch.ChooseOrigin(index == 0 ? null : batch.OriginFilters[index - 1].Prefix);
                }
            };
            Children.Add(_origin);
        }
        Children.Add(Label(T("逐首匹配并保留原记录，核对后保存；关闭将丢弃未保存选择。",
            "Matches one by one; originals stay. Review before saving—closing discards unsaved choices."), muted: true));
        Children.Add(_progress);
        Children.Add(_counts);
        Children.Add(_commands);
        Children.Add(_page);
        batch.Changed += Refresh;
        Refresh();
    }

    private static TextBlock Label(string text, bool heading = false, bool muted = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = heading ? 14 : 12,
        FontWeight = heading ? FontWeight.SemiBold : FontWeight.Normal,
        Opacity = muted ? 0.78 : 1.0
    };

    private static Button ActionButton(string text, Action action, bool primary = false)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12,
            FontWeight = primary ? FontWeight.SemiBold : FontWeight.Normal,
            Padding = new Thickness(12, 7),
            CornerRadius = new CornerRadius(8),
            MinHeight = 34
        };
        if (primary)
        {
            b.Background = new SolidColorBrush(Color.FromArgb(46, 86, 156, 214));
            b.BorderBrush = new SolidColorBrush(Color.FromArgb(140, 86, 156, 214));
            b.BorderThickness = new Thickness(1);
        }
        else
        {
            b.Background = Brushes.Transparent;
            b.BorderBrush = new SolidColorBrush(Color.FromArgb(72, 128, 148, 162));
            b.BorderThickness = new Thickness(1);
        }
        b.Click += (_, _) => action();
        return b;
    }

    private void Refresh()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(Refresh); return; }
        if (_disposed) return;
        if (_target != null) _target.IsEnabled = _batch.CanChangeTarget;
        if (_origin != null) _origin.IsEnabled = _batch.CanChangeTarget;
        if (_batch.Closed)
        {
            _progress.IsVisible = true;
            _progress.Text = T("音源已更改，请关闭后重新打开。", "Sources changed. Close and reopen.");
            _commands.Children.Clear();
            _page.Children.Clear();
            _counts.Text = "";
            _counts.IsVisible = false;
            return;
        }
        _progress.Text = _batch.Status;
        _progress.IsVisible = _progress.Text.Length > 0;
        if (_batch.Busy && _busy) return;
        _busy = _batch.Busy;
        _page.Children.Clear();
        RefreshActions();
        if (_busy) return;
        var rows = _batch.Rows;
        if (rows.Count > PageSize)
        {
            var nav = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
            if (_offset > 0) nav.Children.Add(ActionButton(T("上一页", "Previous"), () => { _offset -= PageSize; Refresh(); }));
            var pageLabel = Label($"{1 + _offset / PageSize} / {(rows.Count + PageSize - 1) / PageSize}", muted: true);
            pageLabel.VerticalAlignment = VerticalAlignment.Center;
            nav.Children.Add(pageLabel);
            if (_offset + PageSize < rows.Count)
                nav.Children.Add(ActionButton(T("下一页", "Next"), () => { _offset += PageSize; Refresh(); }));
            _page.Children.Add(nav);
        }
        foreach (var row in rows.Skip(_offset).Take(PageSize)) AddRow(row);
    }

    private void RefreshActions()
    {
        var rows = _batch.Rows;
        _commands.Children.Clear();
        var saved = rows.Count(r => r.Saved);
        var selected = rows.Count(r => r.Selected != null);
        var confident = rows.Count(r => r.Recommended != null && !r.Saved && !r.Skipped && r.Error == null);
        bool hasStats = confident > 0 || selected > 0 || saved > 0;
        _counts.IsVisible = hasStats;
        _counts.Text = hasStats
            ? T($"高可信 {confident} · 已选 {selected} · 已保存 {saved}",
                $"Strong {confident} · Selected {selected} · Saved {saved}")
            : "";
        if (_batch.Busy)
        {
            if (!_batch.Saving) _commands.Children.Add(ActionButton(T("暂停", "Pause"), _batch.Pause));
            return;
        }
        // Primary actions first
        if (rows.Any(r => !r.Searched))
            _commands.Children.Add(ActionButton(rows.Any(r => r.Searched) ? T("继续匹配", "Resume") : T("开始匹配", "Start"),
                () => _ = _batch.SearchAsync(), primary: true));
        if (selected > 0)
            _commands.Children.Add(ActionButton(
                T($"确认保存 {selected} 首", selected == 1 ? "Save 1 selection" : $"Save {selected} selections"),
                () => _ = _batch.SaveAsync(), primary: true));
        // Secondary actions
        if (confident > 0)
            _commands.Children.Add(ActionButton(T("选中高可信项", "Select strong matches"), _batch.SelectRecommended));
        if (rows.Any(r => r.Retryable))
            _commands.Children.Add(ActionButton(T("重试未匹配项", "Retry unmatched"), () => _ = _batch.SearchAsync(true)));
        if (selected > 0 || rows.Any(r => r.Skipped))
        {
            _commands.Children.Add(ActionButton(T("清空选择", "Deselect all"), () =>
            {
                foreach (var row in rows) row.Choose(null);
                Refresh();
            }));
        }
    }

    private void AddRow(RematchRow row)
    {
        var card = new StackPanel { Spacing = 4 };
        var original = row.Original;
        card.Children.Add(Label($"{original.Title} · {original.DisplayArtist}", heading: true));
        var oldSource = _batch.FormatSourceName(original.SourceId);
        var state = row.Saved ? T("已保存", "Saved") : row.Error ??
            (!row.Searched ? T("待匹配", "Pending") : row.Candidates.Count == 0 ? T("未找到", "No matches") :
                row.Recommended != null ? T("高可信", "Strong match") : T("需核对", "Review"));
        original.ProviderMetadata.TryGetValue("version", out var version);
        var meta = new[]
        {
            !string.IsNullOrEmpty(oldSource) ? T("原音源 · ", "Original source · ") + oldSource : "",
            state,
            version,
            original.Album,
            original.Duration.TotalSeconds > 0 ? original.Duration.ToString(original.Duration.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss") : ""
        }.Where(s => !string.IsNullOrWhiteSpace(s));
        card.Children.Add(Label(string.Join(" · ", meta), muted: true));
        if (!row.Saved && row.Candidates.Count > 0)
        {
            if (row.Recommended is { } best)
                card.Children.Add(Label(T("建议版本 · ", "Suggested · ") +
                    string.Join(" · ", new[] { best.DisplaySource, best.Title, best.DisplayArtist, best.Album, best.DisplayDuration }
                        .Where(s => !string.IsNullOrWhiteSpace(s))), muted: true));
            var picker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 12 };
            picker.Items.Add(T("未选择", "Not selected"));
            foreach (var t in row.Candidates)
            {
                t.ProviderMetadata.TryGetValue("version", out var edition);
                t.ProviderMetadata.TryGetValue("codec", out var codec);
                var label = Label(string.Join(" · ", new[] { t.DisplaySource, t.Title, edition, t.DisplayArtist, t.Album, t.DisplayDuration, codec }
                    .Where(s => !string.IsNullOrWhiteSpace(s))));
                label.MaxWidth = 230;
                picker.Items.Add(label);
            }
            var skipIndex = picker.Items.Count;
            picker.Items.Add(T("跳过此曲", "Skip this track"));
            picker.SelectedIndex = row.Skipped ? skipIndex : row.Selected == null ? 0 : row.Candidates.ToList().IndexOf(row.Selected) + 1;
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedIndex < 0 || _batch.Busy || _batch.Closed) return;
                var index = picker.SelectedIndex;
                row.Choose(index == 0 || index == skipIndex ? null : row.Candidates[index - 1], skip: index == skipIndex);
                RefreshActions();
            };
            card.Children.Add(picker);
        }
        _page.Children.Add(new Border
        {
            Padding = new Thickness(10), CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(22, 128, 148, 162)), Child = card
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _batch.Changed -= Refresh;
        _batch.Dispose();
    }
}
