using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TuanRadio.Plugins;
using static AIRadio.Desktop.Services.AppLanguage;
using Button = Avalonia.Controls.Button;
using CheckBox = Avalonia.Controls.CheckBox;
using Orientation = Avalonia.Layout.Orientation;

namespace AIRadio.Desktop.Views;

internal sealed class PluginManagementPanel : StackPanel
{
    private readonly Button _heading = new() { HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 40 };
    private readonly PluginManager _manager;
    private readonly Func<string, bool>? _openAppInfo;
    internal enum CompanionLaunchResult { Started, Aborted, Failed }
    internal interface ICompanionLaunch : IDisposable
    {
        CompanionLaunchResult TryStart();
    }
    private readonly Func<VerifiedPlugin, ICompanionLaunch?>? _prepareCompanion;
    private int _attachment;
    private object? _companionLaunchToken;
    private readonly StackPanel _body = new() { Spacing = 8 };
    private readonly TextBlock _overview = Label("", muted: true);
    private readonly Button _filter = new() { MinHeight = 34 };
    private bool _attentionOnly;
    private readonly TextBlock _notice = Label("");
    private readonly StackPanel _cards = new() { Spacing = 10 };
    private readonly StackPanel _review = new() { Spacing = 6 };
    private IPluginPreview? _pending;
    private int _previewRequest;
    private readonly StackPanel _summary = new() { Spacing = 4 };
    internal sealed record PermissionDraft(VerifiedPlugin Plugin, PluginApproval? Approval, Capability Available,
        Capability Requested, string? Fingerprint, Capability Selected, bool AllowDj);
    private IReadOnlyList<PermissionDraft>? _drafts;
    private sealed record Card(PluginListing Entry, PluginApproval? Approval, Control View)
    {
        public Func<PermissionDraft?>? ReadDraft { get; set; }
        public Func<Task<bool>>? ReviewPlayback { get; set; }
    }
    internal void ReviewPlayback(string provider)
    {
        var card = _rows.FirstOrDefault(c => c.Entry.Plugin.Manifest.ProviderId == provider);
        if (card?.ReviewPlayback == null)
        {
            _notice.Text = T("平台或授权已变化，请返回重新搜索。", "Platform or permissions changed. Search again.");
            return;
        }
        _ = card.ReviewPlayback();
        Dispatcher.UIThread.Post(() => card.View.BringIntoView(), DispatcherPriority.Loaded);
    }
    internal PermissionDraft[] CaptureDrafts() => _drafts != null
        ? _drafts.ToArray()
        : _rows.Select(row => row.ReadDraft?.Invoke()).OfType<PermissionDraft>().ToArray();
    private readonly List<Card> _rows = new();
    private TopLevel? _window;
    private PluginSnapshot? _last;
    private string? _renderedLanguage;

    internal PluginManagementPanel(PluginManager manager, Func<string, bool>? openAppInfo = null, bool expanded = false,
        Func<VerifiedPlugin, ICompanionLaunch?>? prepareCompanion = null, IReadOnlyList<PermissionDraft>? drafts = null)
    {
        _manager = manager;
        _openAppInfo = openAppInfo;
        _prepareCompanion = prepareCompanion;
        _drafts = drafts;
        Spacing = 6;
        _body.IsVisible = expanded;
        _filter.Click += (_, _) =>
        {
            _attentionOnly = !_attentionOnly;
            ApplyFilter();
        };
        _heading.Click += (_, _) =>
        {
            CancelPreview();
            _body.IsVisible = !_body.IsVisible;
            _attentionOnly = false;
            _notice.Text = "";
            RenderSnapshot();
        };
        Children.Add(_heading);
        Children.Add(_overview);
        Children.Add(_notice);
        Children.Add(_body);
        if (_manager.CanImport)
        {
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, OnDragOver);
            AddHandler(DragDrop.DropEvent, OnDrop);
        }
        AttachedToVisualTree += (_, _) =>
        {
            Detach();
            _window = TopLevel.GetTopLevel(this);
            if (_window == null) return;
            _window.Closed += Closed;
            _manager.Changed += Changed;
            AppLanguage.Changed += LanguageChanged;
            // Android reattaches the same panel when a peer changes the source list.
            // Reuse only cards whose installation and approval still match the current snapshot.
            RenderSnapshot(refresh: _body.IsVisible && _renderedLanguage == AppLanguage.Current);
        };
        DetachedFromVisualTree += (_, _) => Detach();
    }

    private void Closed(object? sender, EventArgs e) => Detach();
    private void Detach()
    {
        _attachment++;
        _companionLaunchToken = null;
        CancelPreview();
        if (_window != null) _window.Closed -= Closed;
        _window = null;
        _manager.Changed -= Changed;
        AppLanguage.Changed -= LanguageChanged;
    }

    private void LanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_window == null) return;
        CancelPreview();
        _notice.Text = "";
        RenderSnapshot();
    });

    private void Changed() => Dispatcher.UIThread.Post(() =>
    {
        if (_window == null) return;
        var next = _manager.Snapshot;
        if (_last != null && next.Listings.SequenceEqual(_last.Listings) && next.Approvals.SequenceEqual(_last.Approvals)
            && next.Rejected == _last.Rejected && next.Incompatible == _last.Incompatible &&
            next.StorageError == _last.StorageError) return;
        RenderSnapshot(refresh: true);
    });

    private static TextBlock Label(string text, bool muted = false) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = muted ? 12 : 13,
        Opacity = muted ? 0.78 : 1.0
    };

    private static WrapPanel Row() => new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };

    private void ActionButton(Panel row, string title, Func<Task<bool>> action)
    {
        var button = new Button { Content = title, MinHeight = 34 };
        button.Click += async (_, _) =>
        {
            if (!button.IsEnabled) return;
            button.IsEnabled = false;
            _notice.Text = "";
            bool success;
            try { success = await action(); }
            catch (Exception) { success = false; }
            finally { button.IsEnabled = true; }
            Report(success);
        };
        row.Children.Add(button);
    }

    private void Report(bool success)
    {
        if (_window == null) return;
        if (!success && string.IsNullOrEmpty(_notice.Text))
            _notice.Text = T("操作未完成。请核对文件、指纹和存储权限后重试。", "Check the file, fingerprint and storage permissions, then retry.");
    }

    private void CancelPreview()
    {
        _previewRequest++;
        _pending?.Dispose();
        _pending = null;
        _review.Children.Clear();
    }

    // A single .trplugin dragged from Explorer is reviewed like one chosen in the file picker.
    // Anything else is left alone, so the host's own drag handlers still see it.
    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (DroppedPackage(e.DataTransfer) == null) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DroppedPackage(e.DataTransfer) is not { } path) return;
        e.Handled = true;
        await OpenPackageAsync(path);
    }

    // Reviews a package file the user pointed at from outside the app (dragged in, or opened from
    // Explorer). Only the review card is shown; nothing is installed until the user agrees there.
    internal async Task<bool> OpenPackageAsync(string path)
    {
        if (_window == null) return false;
        CancelPreview();
        if (!_body.IsVisible)
        {
            _body.IsVisible = true;
            _attentionOnly = false;
            RenderSnapshot();
        }
        _notice.Text = "";
        bool success;
        try
        {
            using var stream = File.OpenRead(path);
            success = await ReviewAsync(stream, _previewRequest);
        }
        catch (Exception) { success = false; }
        Report(success);
        return success;
    }

    private static string? DroppedPackage(IDataTransfer transfer)
    {
        var files = transfer.TryGetFiles()?.Take(2).ToArray();
        if (files is not [var file]) return null;
        var path = file.TryGetLocalPath();
        return path != null && path.EndsWith(".trplugin", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private async Task<bool> ImportAsync()
    {
        if (_window == null) return false;
        CancelPreview();
        int request = _previewRequest;
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("选择本地音乐插件", "Choose a local music plugin"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("TuanRadio") { Patterns = ["*.trplugin"] }]
        });
        if (files.Count == 0) return true;
        using var file = files[0];
        await using var stream = await file.OpenReadAsync();
        return await ReviewAsync(stream, request);
    }

    // Checks one package and shows its review card. Nothing is installed until the user confirms there.
    private async Task<bool> ReviewAsync(Stream package, int request)
    {
        if (_window == null) return false;
        _notice.Text = T("正在检查插件…", "Checking plugin…");
        IPluginPreview preview;
        try { preview = await _manager.PreviewAsync(package); }
        catch (PluginCompatibilityException)
        {
            if (request == _previewRequest)
                _notice.Text = T("插件协议或所需功能与当前播放器不兼容。请先更新播放器，或向发布者索取兼容版本。原安装未变。",
                    "Incompatible protocol or features. Update the player or request a compatible build. Installation unchanged.");
            return false;
        }
        catch
        {
            if (request == _previewRequest)
                _notice.Text = T("无法导入。请核对包格式，升级需同签名且版本更高。请保留旧安装和登录，向发布者索取匹配的包。原安装未变。", "Check the package format. Ask the publisher for a newer build with the same signature. Keep your existing installation and login. Installation unchanged.");
            return false;
        }
        if (request != _previewRequest || _window == null) { preview.Dispose(); return true; }
        var item = preview.Item;
        var approval = _manager.Snapshot.Approvals.SingleOrDefault(a => a.Manifest.ProviderId == item.Manifest.ProviderId);
        var available = PluginRegistry.Reviewable(item, approval);
        if (preview.Current == item || available == Capability.None || _manager.Snapshot.StorageError)
        {
            preview.Dispose();
            _notice.Text = preview.Current == item
                ? T("已安装此版本，请在下方查看连接状态。", "Already installed. Check the connection below.")
                : T("无法确认发布者、版本或授权范围，未替换插件。", "Publisher, version or permissions could not be verified. Installation unchanged.");
            return true;
        }
        _pending = preview;
        _notice.Text = preview.Current is { } installed
            ? T($"更新 v{installed.Manifest.Version} → v{item.Manifest.Version}。确认后保留上一版，可在「更多」中恢复。",
                $"Update v{installed.Manifest.Version} → v{item.Manifest.Version}. After confirmation, the previous version is available under More.")
            : T("确认前不会安装或替换插件。", "Nothing is installed or replaced until you confirm.");
        _review.Children.Add(CreateCard(new(item, approval == null ? PluginStatus.Pairing : PluginStatus.NeedsConsent, available), approval, preview).View);
        return true;
    }

    private static bool NeedsAttention(PluginListing item, PluginApproval? approval) => item.Status switch
    {
        PluginStatus.Disabled or PluginStatus.Connecting => false,
        PluginStatus.Connected => approval != null && (approval.Selected & ~item.Granted) != Capability.None,
        PluginStatus.Ready => item.Attempts >= 3,
        _ => true
    };

    private void ApplyFilter()
    {
        foreach (var card in _rows)
            card.View.IsVisible = !_attentionOnly || NeedsAttention(card.Entry, card.Approval);
        _filter.Content = _attentionOnly ? T("显示全部", "Show all") : T("只看待处理", "Needs attention");
    }

    // Only protocol numbers and fixed enum values. Keep publisher-controlled text out of the clipboard.
    internal static string DiagnosticSummary(PluginListing entry, PluginApproval? approval)
    {
        var m = entry.Plugin.Manifest;
        return string.Join("\n", new[]
        {
            OperatingSystem.IsAndroid() ? "TuanRadio Android" : "TuanRadio Windows",
            $"Protocol={m.Protocol} Version={m.Version} Status={entry.Status}",
            $"Failure={entry.Failure?.ToString() ?? "None"} Attempts={entry.Attempts}",
            $"LastApprovedVersion={approval?.Manifest.Version.ToString() ?? "-"}",
            $"Requested={m.Requested}", $"Available={entry.Available}",
            $"Approved={approval?.Selected ?? Capability.None}", $"Active={entry.Granted}"
        });
    }

    private static string? Guidance(PluginStatus status) => status switch
    {
        PluginStatus.Pairing => T("请核对发布者并选择要使用的功能。", "Review the publisher and choose the features to use."),
        PluginStatus.Missing => T("这里只显示上次配对信息。请确认插件已安装且签名有效，再重新扫描。",
            "Showing the last pairing. Check installation and signature, then rescan."),
        PluginStatus.Conflict => T("有插件的标识、包名或显示名重复。请只保留可信的一份，再重新扫描。",
            "Duplicate ID, package or display name. Keep only the trusted copy, then rescan."),
        PluginStatus.Downgrade => T("请安装同一发布者的已授权版本或更新版本，再重新扫描。",
            "Install the approved version or a newer one from the same publisher, then rescan."),
        PluginStatus.Untrusted => T("请保留原安装和登录，向发布者核实签名、包名及域名变化。升级请索取同签名的新版本。",
            "Keep your installation and login. Verify signer, package and domain changes with the publisher and request a newer build with the same signature."),
        _ => null
    };

    private static string QualitySummary(string? preferredQuality) => preferredQuality switch
    {
        "standard" => T("标准音质", "Standard"),
        "high" => T("高品音质", "High"),
        "lossless" => T("无损音质", "Lossless"),
        _ => T("自动音质", "Auto quality")
    };

    private void RenderSnapshot(bool refresh = false)
    {
        _renderedLanguage = AppLanguage.Current;
        _last = _manager.Snapshot;
        _heading.Content = (_body.IsVisible ? "▾  " : "▸  ") + T("管理音乐插件", "Manage music plugins");
        if (!refresh)
        {
            _body.Children.Clear();
            _cards.Children.Clear();
            _rows.Clear();
        }
        int total = _last.Listings.Length;
        int live = _last.Listings.Count(l => l.Status == PluginStatus.Connected);
        int disabled = _last.Listings.Count(l => l.Status == PluginStatus.Disabled);
        var approvals = _last.Approvals.ToDictionary(a => a.Manifest.ProviderId);
        int attention = _last.Listings.Count(l => NeedsAttention(l, approvals.GetValueOrDefault(l.Plugin.Manifest.ProviderId)));
        if (_last.StorageError)
        {
            _overview.Text = T("无法读取配对记录，插件已停止。请检查存储权限后重新扫描。",
                "Cannot read pairings. Plugins stopped. Check storage access and rescan.");
        }
        else
        {
            var parts = new List<string> { T($"已连接 {live}/{total}", $"Connected {live}/{total}") };
            if (attention > 0) parts.Add(T($"待处理 {attention}", $"Needs attention {attention}"));
            if (disabled > 0) parts.Add(T($"已停用 {disabled}", $"Disabled {disabled}"));
            if (_last.Rejected > 0) parts.Add(T($"未通过 {_last.Rejected}", $"Rejected {_last.Rejected}"));
            _overview.Text = string.Join(" · ", parts);
        }
        _overview.IsVisible = total > 0 || _last.StorageError || _last.Rejected > 0;
        if (!_body.IsVisible) return;
        _filter.IsVisible = attention > 0 && total > attention;
        if (!_filter.IsVisible) _attentionOnly = false;
        if (!refresh)
        {
            (_filter.Parent as Panel)?.Children.Remove(_filter);
            var buttons = Row();
            if (_manager.CanImport) ActionButton(buttons, T("导入或更新", "Import or update"), ImportAsync);
            ActionButton(buttons, T("重新扫描", "Rescan"), _manager.RefreshAsync);
            buttons.Children.Add(_filter);
            var guide = Label(_manager.CanImport
                ? T("从插件发布者的发布页获取适用于此播放器的 Windows .trplugin 文件，无需解压。向发布者独立核对证书指纹后添加。",
                    "Get a compatible Windows .trplugin file from the publisher. Do not unzip it. Verify the certificate fingerprint independently.")
                : T("从插件发布者的发布页获取匹配此播放器的 Android APK。系统安装后打开一次配套应用，再返回电台。未发现时请确认宿主版本并重新扫描。",
                    "Get the matching Android APK from the publisher. Install it, open it once and return here. If missing, check the host version and rescan."));
            guide.Text += T(" 本应用不提供第三方商业插件下载。没有插件也可使用本地音乐和已有音源。",
                " This app does not distribute commercial plugins. Local music and existing sources remain available.");
            guide.IsVisible = false;
            ActionButton(buttons, T("如何获取", "How to get plugins"), () =>
            {
                guide.IsVisible = !guide.IsVisible;
                return Task.FromResult(true);
            });
            _body.Children.Add(buttons);
            _body.Children.Add(guide);
            _body.Children.Add(_review);
            _body.Children.Add(_summary);
            _body.Children.Add(_cards);
        }
        _summary.Children.Clear();
        if (_last.Incompatible > 0)
            _summary.Children.Add(Label(T($"有 {_last.Incompatible} 项不兼容，请核对播放器版本和配套应用的宿主绑定。",
                $"{_last.Incompatible} incompatible. Check player version and companion host binding."), muted: true));
        var rejected = _last.Rejected - _last.Incompatible;
        if (rejected > 0)
            _summary.Children.Add(Label(T($"有 {rejected} 项未通过扫描，请检查签名和清单。",
                $"{rejected} rejected. Check signatures and manifests."), muted: true));
        if (total == 0 && !_last.StorageError)
        {
            _summary.Children.Add(Label(_manager.CanImport
                ? T("选择或拖入可信发布者的 .trplugin 文件，核对发布者并确认用途后安装。",
                    "Choose or drop a trusted .trplugin file, then review the publisher and permissions before installing.")
                : T("打开已安装的配套应用一次，返回这里即可查找并连接。", "Open the installed companion once, then return here to connect."), muted: true));
        }
        _summary.IsVisible = _summary.Children.Count > 0;
        // A peer reconnecting must not discard a fingerprint being entered for another plugin.
        var remaining = _rows.ToList();
        _rows.Clear();
        foreach (var entry in _last.Listings.OrderByDescending(e => e.Status is PluginStatus.Pairing or PluginStatus.NeedsConsent)
            .ThenByDescending(e => _prepareCompanion != null && e.CanRetryOnResume))
        {
            var approval = approvals.GetValueOrDefault(entry.Plugin.Manifest.ProviderId);
            var card = remaining.Find(c => c.Entry == entry && c.Approval == approval);
            if (card == null) card = CreateCard(entry, approval);
            else remaining.Remove(card);
            _rows.Add(card);
        }
        _drafts = null;
        ApplyFilter();
        foreach (var old in remaining) _cards.Children.Remove(old.View);
        for (int i = 0; i < _rows.Count; ++i)
        {
            var view = _rows[i].View;
            int index = _cards.Children.IndexOf(view);
            if (index == i) continue;
            if (index >= 0) _cards.Children.RemoveAt(index);
            _cards.Children.Insert(i, view);
        }
    }

    private Card CreateCard(PluginListing entry, PluginApproval? approval, IPluginPreview? preview = null)
    {
        var plugin = entry.Plugin;
        var m = plugin.Manifest;
        string id = m.ProviderId;
        string status = entry.Status switch
        {
            PluginStatus.Pairing => T("未配对", "Not paired"),
            PluginStatus.NeedsConsent => T("需重新授权", "Review required"),
            PluginStatus.Untrusted => T("身份或域名不符", "Identity or host mismatch"),
            PluginStatus.Missing => T("未安装或核验失败", "Missing or invalid"),
            PluginStatus.Conflict => T("标识冲突", "Duplicate identity"),
            PluginStatus.Downgrade => T("已拒绝旧版本", "Downgrade blocked"),
            PluginStatus.Disabled => T("已停用", "Disabled"),
            PluginStatus.Connected => T("已连接", "Connected"),
            PluginStatus.Connecting => T("连接中…", "Connecting…"),
            PluginStatus.Ready when entry.Attempts is 1 or 2 => T($"准备重试 {entry.Attempts}/2", $"Retry pending {entry.Attempts}/2"),
            _ => T("连接失败", "Connection failed")
        };

        var options = new Dictionary<Capability, string>
        {
            [Capability.Search] = T("搜索（发送关键词）", "Search (sends queries)"),
            [Capability.Resolve] = T("播放音乐（发送歌曲编号）", "Play music (sends track IDs)"),
            [Capability.Account] = T("登录与账号状态", "Sign-in and account status"),
            [Capability.Playlists] = T("读取歌单和曲目", "Read playlists and tracks"),
            [Capability.Lyrics] = T("读取歌词与翻译（仅限本源曲目）", "Read lyrics and translations (this source only)"),
            [Capability.Artwork] = T("读取专辑封面（仅限本源曲目）", "Read cover art (this source only)")
        };
        var shortOptions = new Dictionary<Capability, string>
        {
            [Capability.Search] = T("搜索", "Search"),
            [Capability.Resolve] = T("取流", "Resolve"),
            [Capability.Account] = T("账号", "Account"),
            [Capability.Playlists] = T("歌单", "Playlists"),
            [Capability.Lyrics] = T("歌词", "Lyrics"),
            [Capability.Artwork] = T("封面", "Cover art")
        };
        string Names(Capability flags) => string.Join(" / ", options.Where(o => flags.HasFlag(o.Key)).Select(o => o.Value));
        string ShortNames(Capability flags) => string.Join(" / ", shortOptions.Where(o => flags.HasFlag(o.Key)).Select(o => o.Value));

        var box = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 4) };
        var card = new Card(entry, approval, box);

        // 1. Compact header row: DisplayName · vN | status
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var title = Label($"{m.DisplayName} · v{m.Version}");
        title.FontWeight = FontWeight.SemiBold;
        var statusLabel = Label(status, muted: true);
        statusLabel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 0);
        Grid.SetColumn(statusLabel, 1);
        header.Children.Add(title);
        header.Children.Add(statusLabel);
        box.Children.Add(header);

        // 2. Concise 1-line summary for normal state (offline warning always kept visible)
        bool isOffline = PluginMediaHostPolicy.IsOffline(m.MediaHost);
        if (isOffline)
        {
            box.Children.Add(Label(T("离线演示 · 仅提供样本，不提供真实音频。请勿使用真实账号。",
                "Offline demo · Samples only. No audio. Do not use a real account."), muted: true));
        }
        else if (approval != null && entry.Status is PluginStatus.Connected or PluginStatus.Connecting
                 or PluginStatus.Ready or PluginStatus.Disabled)
        {
            int count = BitOperations.PopCount((uint)approval.Selected);
            var summaryParts = new List<string> { T($"已授权 {count} 项", $"{count} permissions") };
            if (approval.Selected.HasFlag(Capability.Resolve))
                summaryParts.Add(QualitySummary(approval.PreferredQuality));
            if (approval.AllowDj)
                summaryParts.Add("AI DJ");
            box.Children.Add(Label(string.Join(" · ", summaryParts), muted: true));
        }

        // 3. Contextual guidance / error messages (only shown when attention is needed)
        if (Guidance(entry.Status) is { } guidance) box.Children.Add(Label(guidance, muted: true));
        var offerLaunch = _prepareCompanion != null && entry.CanRetryOnResume;
        if (offerLaunch)
            box.Children.Add(Label(T("未能连接。点「打开配套应用」，再返回电台，系统会自动重试一次。若仍失败，请在「应用信息」检查关联启动权限。",
                "Open the companion app and return here to retry once. If it still fails, check background launch in App info."), muted: true));
        else if (entry.Failure != null)
            box.Children.Add(Label(entry.Failure switch
            {
                PluginFailure.Timeout => T("连接超时，请检查插件响应。", "Connection timed out. Check the plugin."),
                PluginFailure.Protocol => T("协议或权限不兼容，请检查版本。", "Check protocol version and supported permissions."),
                PluginFailure.Identity => T("启动核验失败，请重新扫描。", "Identity check failed. Rescan the plugin."),
                PluginFailure.Disconnected => T("插件已断开。", "Plugin disconnected."),
                _ => _openAppInfo != null
                    ? T("插件无法启动或绑定。请先打开一次插件，并在系统应用信息中允许自启动或关联启动后重试。",
                        "Cannot start or bind. Open the plugin once and allow auto-start or background launch in App Info, then retry.")
                    : T("插件无法启动或绑定，请检查安装。", "Cannot start or bind. Check installation.")
            }, muted: true));
        if (!offerLaunch && entry.Attempts >= 3 && entry.Status == PluginStatus.Ready)
            box.Children.Add(Label(_openAppInfo != null && entry.Failure == PluginFailure.Timeout && entry.Attempts == 3
                ? T("下次回到电台时会再尝试一次，也可手动重新连接。",
                    "One more attempt on return. You can also reconnect manually.")
                : _openAppInfo != null && entry.Failure == PluginFailure.Transport
                ? T("打开插件后返回电台会重试一次，也可手动重新连接。",
                    "Open the companion and return here to retry once, or reconnect manually.")
                : T("自动重试已停止，可手动重新连接。", "Automatic retries stopped. Reconnect manually."), muted: true));
        if (approval != null && entry.Status == PluginStatus.Connected && (approval.Selected & ~entry.Granted) != Capability.None)
            box.Children.Add(Label(T("已授权但插件未提供 · ", "Approved but unavailable · ") + ShortNames(approval.Selected & ~entry.Granted), muted: true));
        if (approval != null && entry.Status == PluginStatus.NeedsConsent)
        {
            box.Children.Add(Label(T($"上次确认 v{approval.Manifest.Version}，请重新核对本次安装。", $"Last approved v{approval.Manifest.Version}. Review this installation."), muted: true));
            var added = m.Requested & ~approval.Manifest.Requested;
            var removed = approval.Manifest.Requested & ~m.Requested;
            if (added != Capability.None)
                box.Children.Add(Label(T("新增申请 · ", "New requests · ") + Names(added), muted: true));
            if (removed != Capability.None)
                box.Children.Add(Label(T("不再申请 · ", "No longer requested · ") + Names(removed), muted: true));
            var mediaChanged = !string.Equals(m.MediaHost, approval.Manifest.MediaHost, StringComparison.Ordinal);
            var loginChanged = !string.Equals(m.LoginHost, approval.Manifest.LoginHost, StringComparison.Ordinal);
            if (mediaChanged)
                box.Children.Add(Label(T("媒体域名已变更 · ", "Media host changed · ") +
                    PluginMediaHostPolicy.FormatForDisplay(approval.Manifest.MediaHost) + " → " +
                    PluginMediaHostPolicy.FormatForDisplay(m.MediaHost), muted: true));
            if (loginChanged)
                box.Children.Add(Label(T("登录域名已变更 · ", "Login host changed · ") +
                    (approval.Manifest.LoginHost ?? T("无", "None")) + " → " +
                    (m.LoginHost ?? T("无", "None")), muted: true));
            if (added == Capability.None && removed == Capability.None && !mediaChanged && !loginChanged)
                box.Children.Add(Label(T("申请权限未变，请确认本次更新。",
                    "Requested permissions are unchanged. Confirm this update."), muted: true));
        }

        // 4. Primary compact action row + collapsible "More" panel + interactive detail panel
        var primaryRow = Row();
        var morePanel = new StackPanel { Spacing = 5, IsVisible = false, Margin = new Thickness(0, 2, 0, 0) };
        var detail = new StackPanel { Spacing = 5 };

        Task<bool> OpenPermissionEditor() => ReviewPermissions(Capability.None);
        Task<bool> ReviewPermissions(Capability requested, PermissionDraft? draft = null)
        {
            detail.Children.Clear();
            var known = PluginRegistry.KnownPublisher(plugin, approval);
            detail.Children.Add(Label(known == null
                ? T("尚未核验发布者。请从独立可信渠道获取证书 SHA-256 指纹，不要仅凭安装包自带的指纹确认。",
                    "Unverified publisher. Obtain the certificate SHA-256 fingerprint independently of the package.")
                : approval == null ? T("发布者身份已核验", "Publisher verified")
                    : T("与上次确认的发布者一致", "Same publisher as previously confirmed")));
            if (_manager.CanImport)
                detail.Children.Add(Label(T("插件在独立的 Windows 容器中运行，可访问互联网。请只信任已核验的发布者。",
                    "Plugins run in separate Windows containers with internet access. Only trust verified publishers."), muted: true));
            var pin = new TextBox { Watermark = T("粘贴 SHA-256 指纹", "Paste SHA-256 fingerprint"), MaxLength = 128 };
            TextInputOptions.SetShowSuggestions(pin, false);
            TextInputOptions.SetAutoCapitalization(pin, false);
            TextInputOptions.SetContentType(pin, TextInputContentType.Url);
            if (known == null)
            {
                pin.Text = draft?.Fingerprint;
                detail.Children.Add(pin);
            }
            var recommended = Capability.Search | Capability.Resolve;
            var defaults = draft?.Selected ?? (requested | (approval?.Selected ?? (entry.Available.HasFlag(recommended) ? recommended : Capability.None)));
            if (requested != Capability.None)
                detail.Children.Add(Label(T("本次补充 · ", "Also requested · ") + ShortNames(requested & ~(approval?.Selected ?? Capability.None))));
            var checks = new Dictionary<Capability, CheckBox>();
            foreach (var (flag, caption) in options.Where(o => entry.Available.HasFlag(o.Key)))
            {
                var check = new PermissionCheck
                {
                    Content = Label(caption),
                    MinHeight = 38,
                    IsChecked = defaults.HasFlag(flag)
                };
                checks.Add(flag, check);
            }
            foreach (var (group, caption) in new[]
            {
                (Capability.Search | Capability.Resolve, T("搜索和播放（发送关键词和歌曲编号）", "Search and play (sends queries and track IDs)")),
                (Capability.Account | Capability.Playlists, T("登录并读取我的歌单", "Sign in and read playlists")),
                (Capability.Lyrics | Capability.Artwork, T("读取此平台的歌词和封面", "Read lyrics and artwork for this source"))
            })
            {
                var members = checks.Where(c => group.HasFlag(c.Key)).Select(c => c.Value).ToArray();
                if (members.Length == 0) continue;
                if (members.Length == 1) { detail.Children.Add(members[0]); continue; }
                var toggle = new PermissionCheck { Content = Label(caption), MinHeight = 38 };
                var items = new StackPanel { Margin = new Thickness(14, 0, 0, 0), IsVisible = false };
                bool syncing = false;
                void Sync()
                {
                    syncing = true;
                    toggle.IsChecked = members.All(c => c.IsChecked == true) ? true :
                        members.All(c => c.IsChecked != true) ? false : null;
                    syncing = false;
                    if (toggle.IsChecked == null) items.IsVisible = true;
                }
                foreach (var member in members)
                {
                    member.IsCheckedChanged += (_, _) => Sync();
                    items.Children.Add(member);
                }
                Sync();
                toggle.IsCheckedChanged += (_, _) =>
                {
                    if (syncing) return;
                    bool value = toggle.IsChecked == true;
                    foreach (var member in members) member.IsChecked = value;
                };
                var groupRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var customize = new Button { Content = T("逐项", "Edit"), MinHeight = 36 };
                customize.Click += (_, _) => items.IsVisible = !items.IsVisible;
                Grid.SetColumn(customize, 1);
                groupRow.Children.Add(toggle);
                groupRow.Children.Add(customize);
                detail.Children.Add(groupRow);
                detail.Children.Add(items);
            }
            var hint = Label("", muted: true);
            void ExplainSelection()
            {
                hint.Text = checks.GetValueOrDefault(Capability.Search)?.IsChecked == true &&
                    checks.GetValueOrDefault(Capability.Resolve)?.IsChecked != true
                    ? T("只能搜索，无法通过此平台播放。", "Search only. Playback via this platform is unavailable.") : "";
                hint.IsVisible = hint.Text.Length > 0;
            }
            foreach (var check in checks.Values) check.IsCheckedChanged += (_, _) => ExplainSelection();
            ExplainSelection();
            detail.Children.Add(hint);
            PermissionCheck? dj = null;
            if (PluginRegistry.CanApproveDj(m, entry.Available))
            {
                dj = new PermissionCheck
                {
                    Content = Label(T("允许 AI DJ 自动推荐（发送生成的搜索词和曲目标识）",
                        "Allow AI DJ recommendations (sends generated queries and track IDs)")),
                    MinHeight = 38,
                    IsChecked = draft?.AllowDj ?? (entry.Status != PluginStatus.NeedsConsent && approval?.AllowDj == true)
                };
                void UpdateDj()
                {
                    dj.IsEnabled = checks[Capability.Search].IsChecked == true && checks[Capability.Resolve].IsChecked == true;
                    if (!dj.IsEnabled) dj.IsChecked = false;
                }
                checks[Capability.Search].IsCheckedChanged += (_, _) => UpdateDj();
                checks[Capability.Resolve].IsCheckedChanged += (_, _) => UpdateDj();
                UpdateDj();
                detail.Children.Add(dj);
                detail.Children.Add(Label(T("需同时允许搜索和播放。关闭后仍可手动搜索。",
                    "Requires search and playback. Leave off for manual searches only."), muted: true));
            }
            var feedback = Label("");
            detail.Children.Add(feedback);
            var actions = Row();
            detail.Children.Add(actions);
            Capability Selection() => checks.Where(c => c.Value.IsChecked == true)
                .Aggregate(Capability.None, (mask, c) => mask | c.Key);
            card.ReadDraft = () => detail.Children.Contains(actions)
                ? new(plugin, approval, entry.Available, requested, pin.Text, Selection(), dj?.IsChecked == true)
                : null;
            ActionButton(actions, approval?.Enabled == false ? T("保存并保持停用", "Save and keep disabled") :
                preview != null ? T("同意并安装", "Agree and install") : T("确认并启用", "Confirm and enable"), async () =>
            {
                var fingerprint = known ?? (pin.Text ?? "").Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();
                var selected = Selection();
                if (selected == Capability.None || fingerprint != plugin.SignerSha256)
                {
                    feedback.Text = selected == Capability.None
                        ? T("请至少选择一项权限。", "Select at least one permission.")
                        : T("证书指纹不匹配，请向发布者核对。", "Fingerprint mismatch. Verify it with the publisher.");
                    return true;
                }
                feedback.Text = "";
                if (preview != null)
                {
                    if (_pending != preview) return false;
                    _pending = null;
                    _review.Children.Clear();
                    using (preview)
                    {
                        bool installed = await _manager.InstallAsync(preview, approval, fingerprint, selected, dj?.IsChecked == true);
                        _notice.Text = installed
                            ? T("安装完成。请查看下方连接状态。", "Installed. Check the connection below.")
                            : T("未完成安装或授权，请重新扫描。更新后可在「更多」中恢复旧版。", "Installation or approval incomplete. Rescan or restore the previous version under More.");
                        return installed;
                    }
                }
                bool paired = await _manager.PairAsync(plugin, fingerprint, selected, dj?.IsChecked == true, approval?.PreferredQuality);
                if (paired) detail.Children.Clear();
                else feedback.Text = T("授权未完成。请重新扫描并检查配对记录。", "Could not pair. Rescan and check pairing records.");
                return paired;
            });
            var submit = (Button)actions.Children[0];
            void UpdateSubmit() => submit.IsEnabled = checks.Values.Any(c => c.IsChecked == true);
            foreach (var check in checks.Values) check.IsCheckedChanged += (_, _) => UpdateSubmit();
            UpdateSubmit();
            ActionButton(actions, T("取消", "Cancel"), () =>
            {
                if (preview != null) { CancelPreview(); _notice.Text = ""; }
                else detail.Children.Clear();
                return Task.FromResult(true);
            });
            return Task.FromResult(true);
        }

        Task<bool> OpenForgetOrRemoveConfirm()
        {
            detail.Children.Clear();
            detail.Children.Add(Label(approval != null
                ? T("断开插件并删除配对？插件中的账号数据仍保留。", "Disconnect and forget this pairing? Account data stays in the plugin.")
                : T("删除宿主管理的插件副本？原始安装包不变。", "Delete the imported copy? The original package will be kept."), muted: true));
            var actions = Row();
            detail.Children.Add(actions);
            ActionButton(actions, approval != null ? T("确认解除", "Confirm removal") : T("确认删除", "Confirm deletion"),
                () => approval != null ? _manager.ForgetAsync(id) : _manager.RemoveAsync(plugin));
            ActionButton(actions, T("取消", "Cancel"), () => { detail.Children.Clear(); return Task.FromResult(true); });
            return Task.FromResult(true);
        }

        // Quality selector as a single compact ComboBox instead of 4 buttons + label
        if (!isOffline && approval != null && approval.Selected.HasFlag(Capability.Resolve) &&
            entry.Status is PluginStatus.Connected or PluginStatus.Ready or PluginStatus.Disabled)
        {
            var qualityOptions = new (string? Code, string Caption)[]
            {
                (null, T("音质：自动", "Quality: Auto")),
                ("standard", T("音质：标准 (128k)", "Quality: Standard (128k)")),
                ("high", T("音质：高品 (320k)", "Quality: High (320k)")),
                ("lossless", T("音质：无损 (FLAC)", "Quality: Lossless (FLAC)"))
            };
            var qualityBox = new ComboBox { MinHeight = 34 };
            int initialIndex = 0;
            for (int i = 0; i < qualityOptions.Length; i++)
            {
                qualityBox.Items.Add(qualityOptions[i].Caption);
                if (string.Equals(approval.PreferredQuality, qualityOptions[i].Code, StringComparison.Ordinal))
                    initialIndex = i;
            }
            qualityBox.SelectedIndex = initialIndex;
            bool syncingQuality = false;
            qualityBox.SelectionChanged += async (_, _) =>
            {
                if (syncingQuality || qualityBox.SelectedIndex < 0) return;
                var target = qualityOptions[qualityBox.SelectedIndex].Code;
                if (string.Equals(approval.PreferredQuality, target, StringComparison.Ordinal)) return;
                qualityBox.IsEnabled = false;
                _notice.Text = "";
                bool ok = false;
                try { ok = await _manager.SetQualityAsync(id, target); }
                catch (Exception) { ok = false; }
                qualityBox.IsEnabled = true;
                if (!ok)
                {
                    syncingQuality = true;
                    qualityBox.SelectedIndex = initialIndex;
                    syncingQuality = false;
                    if (_window != null && string.IsNullOrEmpty(_notice.Text))
                        _notice.Text = T("音质偏好保存失败，请重试。", "Could not save quality preference. Please retry.");
                }
            };
            primaryRow.Children.Add(qualityBox);
        }

        if (preview != null)
        {
            box.Children.Add(Label($"{id} / {m.Package} · {PluginMediaHostPolicy.FormatForDisplay(m.MediaHost)} · {m.LoginHost}", muted: true));
            box.Children.Add(detail);
            _ = OpenPermissionEditor();
            return card;
        }

        // Primary contextual actions
        bool permissionsInPrimary = entry.Status is PluginStatus.Pairing or PluginStatus.NeedsConsent;
        if (permissionsInPrimary)
            ActionButton(primaryRow, approval == null ? T("配对", "Pair") : T("更改授权", "Permissions"), OpenPermissionEditor);
        if (entry.Status is PluginStatus.Connected or PluginStatus.Pairing)
        {
            var library = entry.Available & (Capability.Account | Capability.Playlists);
            if ((library & ~entry.Granted) != 0 && entry.Available.HasFlag(Capability.Playlists))
                ActionButton(primaryRow, T("连接我的歌单", "Connect playlists"), () => ReviewPermissions(library));
            if (entry.Status == PluginStatus.Connected && entry.Available.HasFlag(Capability.Resolve) &&
                !entry.Granted.HasFlag(Capability.Resolve))
            {
                card.ReviewPlayback = () => ReviewPermissions(Capability.Resolve);
                ActionButton(primaryRow, T("允许播放", "Allow playback"), card.ReviewPlayback);
            }
        }
        if (offerLaunch)
        {
            var launchError = Label(T("无法打开配套应用。请重新扫描，或从手机桌面打开后返回。",
                "Could not open the companion. Rescan or open it from your home screen and return."));
            launchError.IsVisible = false;
            box.Children.Add(launchError);
            ActionButton(primaryRow, T("打开配套应用", "Open companion app"), async () =>
            {
                if (_companionLaunchToken != null) return true;
                int attachment = _attachment;
                var token = _companionLaunchToken = new object();
                bool leftPage = false;
                var ancestors = box.GetSelfAndVisualAncestors().OfType<Visual>().ToArray();
                void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
                {
                    if (e.Property == IsVisibleProperty && !box.IsEffectivelyVisible)
                    {
                        leftPage = true;
                        if (_companionLaunchToken == token) _companionLaunchToken = null;
                    }
                }
                foreach (var ancestor in ancestors) ancestor.PropertyChanged += OnVisibilityChanged;
                launchError.IsVisible = false;
                ICompanionLaunch? launch = null;
                try
                {
                    try { launch = await Task.Run(() => _prepareCompanion!(plugin)); }
                    catch (Exception) { launch = null; }
                    if (leftPage || _companionLaunchToken != token || attachment != _attachment || _window == null ||
                        !box.IsEffectivelyVisible || !_rows.Contains(card) ||
                        !_manager.Snapshot.Listings.Contains(entry) ||
                        (approval != null && !_manager.Snapshot.Approvals.Contains(approval)))
                        return true;
                    var result = launch == null ? CompanionLaunchResult.Failed : launch.TryStart();
                    launchError.IsVisible = result == CompanionLaunchResult.Failed;
                    return true;
                }
                finally
                {
                    launch?.Dispose();
                    foreach (var ancestor in ancestors) ancestor.PropertyChanged -= OnVisibilityChanged;
                    if (_companionLaunchToken == token) _companionLaunchToken = null;
                }
            });
        }
        if (entry.Status == PluginStatus.Disabled)
            ActionButton(primaryRow, T("启用", "Enable"), () => _manager.EnableAsync(id, true));
        if (entry.Status is PluginStatus.Connected or PluginStatus.Ready or PluginStatus.Connecting)
            ActionButton(primaryRow, T("停用", "Disable"), () => _manager.EnableAsync(id, false));
        if (entry.Status == PluginStatus.Ready && entry.Attempts >= 3)
            ActionButton(primaryRow, T("重新连接", "Reconnect"), () => _manager.RetryAsync(id));

        bool removeInPrimary = (entry.Status == PluginStatus.Conflict && _manager.CanImport) ||
            (entry.Status == PluginStatus.Untrusted && approval != null);
        if (removeInPrimary)
            ActionButton(primaryRow, approval != null ? T("解除信任", "Forget") : T("移除本地包", "Remove package"), OpenForgetOrRemoveConfirm);

        bool appInfoInPrimary = _openAppInfo != null &&
            (entry.Failure != null || entry.Status is PluginStatus.Missing or PluginStatus.Ready or PluginStatus.Pairing);
        if (appInfoInPrimary)
            ActionButton(primaryRow, T("应用信息", "App info"), () => Task.FromResult(_openAppInfo!(plugin.Package)));

        // "More ▾" toggle button
        var moreButton = new Button { Content = T("更多 ▾", "More ▾"), MinHeight = 34 };
        moreButton.Click += (_, _) =>
        {
            morePanel.IsVisible = !morePanel.IsVisible;
            moreButton.Content = morePanel.IsVisible ? T("收起 ▴", "Less ▴") : T("更多 ▾", "More ▾");
        };
        primaryRow.Children.Add(moreButton);

        // 5. Collapsible "More" details & secondary actions
        // Primary pairing and identity decisions must be reviewable without expanding More.
        var identity = permissionsInPrimary || removeInPrimary ? box : morePanel;
        identity.Children.Add(Label($"{id}  /  {m.Package}", muted: true));
        identity.Children.Add(Label(T("媒体域名 ", "Media host ") + PluginMediaHostPolicy.FormatForDisplay(m.MediaHost), muted: true));
        if (m.LoginHost != null)
            identity.Children.Add(Label(T("登录域名 ", "Login host ") + m.LoginHost, muted: true));
        box.Children.Add(primaryRow);
        box.Children.Add(morePanel);
        box.Children.Add(detail);
        if (approval != null)
            morePanel.Children.Add(Label(T("上次授权 · ", "Last approved · ") + ShortNames(approval.Selected) +
                (approval.AllowDj ? T(" / AI DJ 自动推荐", " / AI DJ recommendations") : ""), muted: true));
        morePanel.Children.Add(Label(_manager.CanImport
            ? T("更新须使用同签名更高版本，替换后需重新授权。", "Update with a newer same-signer build; review permissions after replacement.")
            : T("在系统中更新配套应用后，点「重新扫描」重新核对授权。", "Update the companion app in Android, then rescan to review permissions."), muted: true));

        var secondaryRow = Row();
        morePanel.Children.Add(secondaryRow);

        if (!permissionsInPrimary && entry.Status is PluginStatus.Disabled or PluginStatus.Connected or PluginStatus.Ready)
            ActionButton(secondaryRow, T("更改授权", "Permissions"), OpenPermissionEditor);

        if (entry.Previous is { } previous)
            ActionButton(secondaryRow, T($"恢复 v{previous.Version}", $"Restore v{previous.Version}"), () =>
            {
                detail.Children.Clear();
                detail.Children.Add(Label(T($"将 v{m.Version} 替换为本机保留的 v{previous.Version} 并解除信任。恢复后请重新配对。",
                    $"Replace v{m.Version} with the local v{previous.Version} backup and forget this pairing. Pair again after recovery."), muted: true));
                detail.Children.Add(Label($"{previous.Manifest.DisplayName} · {PluginMediaHostPolicy.FormatForDisplay(previous.Manifest.MediaHost)}", muted: true));
                var actions = Row();
                detail.Children.Add(actions);
                ActionButton(actions, T("确认恢复", "Confirm restore"), () => _manager.RestoreAsync(plugin, previous));
                ActionButton(actions, T("取消", "Cancel"), () => { detail.Children.Clear(); return Task.FromResult(true); });
                return Task.FromResult(true);
            });

        ActionButton(secondaryRow, T("诊断", "Details"), () =>
        {
            detail.Children.Clear();
            detail.Children.Add(Label(T("协议版本 ", "Protocol ") + m.Protocol + " · " + status, muted: true));
            detail.Children.Add(Label("SHA-256  " + plugin.SignerSha256, muted: true));
            if (entry.Status != PluginStatus.Missing)
                detail.Children.Add(Label(T("申请权限 · ", "Requested · ") + ShortNames(m.Requested), muted: true));
            if (entry.Attempts > 0)
                detail.Children.Add(Label(T($"连续失败 {entry.Attempts} 次", $"Consecutive failures: {entry.Attempts}"), muted: true));
            var report = DiagnosticSummary(entry, approval);
            detail.Children.Add(Label(report, muted: true));
            var result = Label("", muted: true);
            var diagActions = Row();
            ActionButton(diagActions, T("复制诊断摘要", "Copy diagnostics"), async () =>
            {
                try
                {
                    if (_window?.Clipboard is not { } clipboard) throw new InvalidOperationException();
                    await clipboard.SetTextAsync(report);
                    result.Text = T("已复制上述摘要，未包含指纹或账号。", "Copied the summary without fingerprints or accounts.");
                }
                catch (Exception)
                {
                    result.Text = T("无法访问剪贴板，请检查系统权限。", "Clipboard unavailable. Check system permissions.");
                }
                return true;
            });
            ActionButton(diagActions, T("关闭", "Close"), () => { detail.Children.Clear(); return Task.FromResult(true); });
            detail.Children.Add(diagActions);
            detail.Children.Add(result);
            return Task.FromResult(true);
        });

        if (_openAppInfo != null && !appInfoInPrimary)
            ActionButton(secondaryRow, T("应用信息", "App info"), () => Task.FromResult(_openAppInfo(plugin.Package)));

        if (!removeInPrimary && (approval != null || (_manager.CanImport && entry.Status is PluginStatus.Pairing or PluginStatus.Conflict)))
            ActionButton(secondaryRow, approval != null ? T("解除信任", "Forget") : T("移除本地包", "Remove package"), OpenForgetOrRemoveConfirm);

        if (entry.Status is PluginStatus.Pairing or PluginStatus.NeedsConsent or PluginStatus.Disabled
            or PluginStatus.Connected or PluginStatus.Ready &&
            _drafts?.FirstOrDefault(d => d.Plugin == plugin && d.Approval == approval &&
                d.Available == entry.Available) is { } draft)
            _ = ReviewPermissions(draft.Requested, draft);
        return card;
    }

    // Avalonia.Android 11.3.9 fails when enumerating toggle providers. Expose the checked
    // state in the accessible name and offer a single invoke action on that platform.
    private sealed class PermissionCheck : CheckBox
    {
        protected override Type StyleKeyOverride => typeof(CheckBox);
        protected override Avalonia.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
            OperatingSystem.IsAndroid() ? new PermissionPeer(this) : base.OnCreateAutomationPeer();

        private sealed class PermissionPeer(PermissionCheck owner) :
            Avalonia.Automation.Peers.ContentControlAutomationPeer(owner), Avalonia.Automation.Provider.IInvokeProvider
        {
            public void Invoke() { EnsureEnabled(); owner.Toggle(); }
            protected override string GetNameCore() =>
                (owner.Content as TextBlock)?.Text + (owner.IsChecked == null ? T("，部分已选", ", partially selected") :
                    owner.IsChecked == true ? T("，已选", ", selected") : T("，未选", ", not selected"));
        }
    }
}
