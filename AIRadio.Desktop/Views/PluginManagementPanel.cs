using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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
    private readonly StackPanel _body = new() { Spacing = 8 };
    private readonly TextBlock _overview = Label("");
    private readonly Button _filter = new() { MinHeight = 36 };
    private bool _attentionOnly;
    private readonly TextBlock _notice = Label("");
    private readonly StackPanel _cards = new() { Spacing = 12 };
    private readonly StackPanel _summary = new() { Spacing = 5 };
    private sealed record Card(PluginListing Entry, PluginApproval? Approval, Control View);
    private readonly List<Card> _rows = new();
    private TopLevel? _window;
    private PluginSnapshot? _last;
    private string? _renderedLanguage;

    internal PluginManagementPanel(PluginManager manager, Func<string, bool>? openAppInfo = null)
    {
        _manager = manager;
        _openAppInfo = openAppInfo;
        Spacing = 6;
        _body.IsVisible = false;
        _filter.Click += (_, _) =>
        {
            _attentionOnly = !_attentionOnly;
            ApplyFilter();
        };
        _heading.Click += (_, _) =>
        {
            _body.IsVisible = !_body.IsVisible;
            _attentionOnly = false;
            _notice.Text = "";
            RenderSnapshot();
        };
        Children.Add(_heading);
        Children.Add(_overview);
        Children.Add(_notice);
        Children.Add(_body);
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
        if (_window != null) _window.Closed -= Closed;
        _window = null;
        _manager.Changed -= Changed;
        AppLanguage.Changed -= LanguageChanged;
    }

    private void LanguageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_window == null) return;
        _notice.Text = "";
        RenderSnapshot();
    });

    private void Changed() => Dispatcher.UIThread.Post(() =>
    {
        if (_window == null) return;
        var next = _manager.Snapshot;
        if (_last != null && next.Listings.SequenceEqual(_last.Listings) && next.Approvals.SequenceEqual(_last.Approvals)
            && next.Rejected == _last.Rejected &&
            next.StorageError == _last.StorageError) return;
        RenderSnapshot(refresh: true);
    });

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static WrapPanel Row() => new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };

    private void ActionButton(Panel row, string title, Func<Task<bool>> action)
    {
        var button = new Button { Content = title, MinHeight = 36 };
        button.Click += async (_, _) =>
        {
            if (!button.IsEnabled) return;
            button.IsEnabled = false;
            _notice.Text = "";
            bool success;
            try { success = await action(); }
            catch (Exception) { success = false; }
            if (_window == null) return;
            button.IsEnabled = true;
            if (!success && string.IsNullOrEmpty(_notice.Text))
                _notice.Text = T("操作未完成。请核对文件、指纹和存储权限后重试。", "Check the file, fingerprint and storage permissions, then retry.");
        };
        row.Children.Add(button);
    }

    private async Task<bool> ImportAsync()
    {
        if (_window == null) return false;
        var files = await _window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = T("选择本地音乐插件", "Choose a local music plugin"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("TuanRadio") { Patterns = ["*.trplugin"] }]
        });
        if (files.Count == 0) return true;
        using var file = files[0];
        await using var stream = await file.OpenReadAsync();
        bool imported = await _manager.ImportAsync(stream);
        if (!imported) _notice.Text = T("导入未完成。请核对证书有效期、包名、协议和版本，重新扫描确认安装状态。",
            "Import incomplete. Check certificate validity, package, protocol and version, then rescan.");
        return imported;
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
        PluginStatus.Pairing => T("核对发布者证书指纹后，选择需要的权限并配对。",
            "Verify the publisher fingerprint, then select permissions and pair."),
        PluginStatus.Missing => T("这里只显示上次配对信息。请确认插件已安装且签名有效，再重新扫描。",
            "Showing the last pairing. Check installation and signature, then rescan."),
        PluginStatus.Conflict => T("有插件的标识、包名或显示名重复。请只保留可信的一份，再重新扫描。",
            "Duplicate ID, package or display name. Keep only the trusted copy, then rescan."),
        PluginStatus.Downgrade => T("请安装同一发布者的已授权版本或更新版本，再重新扫描。",
            "Install the approved version or a newer one from the same publisher, then rescan."),
        PluginStatus.Untrusted => T("请向发布者核实签名、包名及域名的变化。确认可信后，解除旧信任并重新配对。",
            "Verify changes to the signer, package and domains with the publisher. Only then forget the old pairing and pair again."),
        _ => null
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
        _overview.Text = _last.StorageError ? T("无法读取配对记录，插件已停止。请检查存储权限后重新扫描。",
            "Cannot read pairings. Plugins stopped. Check storage access and rescan.") :
            T($"已连接 {live} / {total} · 待处理 {attention} · 已停用 {disabled}",
              $"Connected {live} / {total} · Needs attention {attention} · Disabled {disabled}");
        if (_last.Rejected > 0)
            _overview.Text += T($" · 扫描未通过 {_last.Rejected}", $" · Rejected {_last.Rejected}");
        _overview.IsVisible = total > 0 || _last.StorageError || _last.Rejected > 0;
        if (!_body.IsVisible) return;
        _filter.IsVisible = attention > 0 && total > attention;
        if (!_filter.IsVisible) _attentionOnly = false;
        if (!refresh)
        {
            var buttons = Row();
            if (_manager.CanImport) ActionButton(buttons, T("导入或更新", "Import or update"), ImportAsync);
            ActionButton(buttons, T("重新扫描", "Rescan"), _manager.RefreshAsync);
            _body.Children.Add(buttons);
            _body.Children.Add(_filter);
            _body.Children.Add(_summary);
            _body.Children.Add(_cards);
        }
        _summary.Children.Clear();
        if (total > 0) _summary.Children.Add(Label(_manager.CanImport
            ? T("更新须使用同一签名的更高版本。替换后需重新授权，保留上一版副本。",
                "Use a newer version with the same signer. Review permissions again after replacement. One backup is kept.")
            : T("请在系统中更新配套应用。更新后重新扫描并核对授权。若更新失败，请安装同签名的修复版。",
                "Update the companion app in Android, then rescan and review permissions. For recovery install a newer fix with the same signer.")));
        if (_last.Rejected > 0)
            _summary.Children.Add(Label(T($"有 {_last.Rejected} 项未通过扫描。请检查签名和清单。",
                $"{_last.Rejected} rejected. Check signatures and manifests.")));
        if (total == 0 && !_last.StorageError)
        {
            _summary.Children.Add(Label(_manager.CanImport
                ? T("① 从可信发布者取得 .trplugin 文件，点「导入或更新」。",
                    "1. Get a .trplugin file from a trusted publisher and choose Import or update.")
                : T("① 从可信发布者取得配套 APK，安装并打开一次，再点「重新扫描」。",
                    "1. Install the companion APK from a trusted publisher, open it once, then tap Rescan.")));
            _summary.Children.Add(Label(T("② 点「配对」，通过独立渠道核对证书指纹。要搜歌并播放，请勾选搜索和取流。",
                "2. Choose Pair and verify the fingerprint independently. Select Search and Resolve to find and play songs.")));
            _summary.Children.Add(Label(T("③ 确认后到音乐搜索选择该音源。需要登录时，授权账号并打开「查看账号」。",
                "3. Confirm, then select the source in music search. If sign-in is needed, allow account access and open Account.")));
        }
        // A peer reconnecting must not discard a fingerprint being entered for another plugin.
        var remaining = _rows.ToList();
        _rows.Clear();
        foreach (var entry in _last.Listings)
        {
            var approval = approvals.GetValueOrDefault(entry.Plugin.Manifest.ProviderId);
            var card = remaining.Find(c => c.Entry == entry && c.Approval == approval);
            if (card == null) card = new(entry, approval, CreateCard(entry, approval));
            else remaining.Remove(card);
            _rows.Add(card);
        }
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

    private Control CreateCard(PluginListing entry, PluginApproval? approval)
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
        var box = new StackPanel { Spacing = 5, Margin = new Thickness(0, 6, 0, 4) };
        var title = Label($"{m.DisplayName} · v{m.Version} · {status}");
        title.FontWeight = FontWeight.SemiBold;
        box.Children.Add(title);
        if (Guidance(entry.Status) is { } guidance) box.Children.Add(Label(guidance));
        if (entry.Failure != null)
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
            }));
        if (entry.Attempts >= 3) box.Children.Add(Label(T("自动重试已停止，可手动重新连接。", "Automatic retries stopped. Reconnect manually.")));
        box.Children.Add(Label($"{id}  /  {m.Package}"));
        if (PluginMediaHostPolicy.IsOffline(m.MediaHost))
            box.Children.Add(Label(T("离线演示 · 仅提供样本和模拟登录，不能播放音乐。请勿使用真实账号。",
                "Offline demo · Samples and simulated login only. No audio. Do not use a real account.")));
        else if (entry.Status == PluginStatus.Connected)
        {
            box.Children.Add(Label(entry.Granted.HasFlag(Capability.Search | Capability.Resolve)
                ? T("在音乐搜索中选择此音源。迁移旧收藏时可在「批量匹配」中指定它。",
                    "Select this source in music search or in Find versions for older favorites.")
                : T("要搜歌并播放，请检查搜索和取流权限。", "Check Search and Resolve permissions to find and play music.")));
        }
        box.Children.Add(Label(T("媒体域名 ", "Media host ") + PluginMediaHostPolicy.FormatForDisplay(m.MediaHost)));
        if (m.LoginHost != null) box.Children.Add(Label(T("登录域名 ", "Login host ") + m.LoginHost));
        var options = new Dictionary<Capability, string>
        {
            [Capability.Search] = T("搜索（发送关键词）", "Search (sends queries)"),
            [Capability.Resolve] = T("取流（发送曲目标识）", "Resolve (sends track IDs)"),
            [Capability.Account] = T("登录与账号状态", "Sign-in and account status"),
            [Capability.Playlists] = T("读取歌单和曲目", "Read playlists and tracks"),
            [Capability.Lyrics] = T("读取歌词与翻译（仅限本源曲目）", "Read lyrics and translations (this source only)"),
            [Capability.Artwork] = T("读取专辑封面（仅限本源曲目）", "Read cover art (this source only)")
        };
        string Names(Capability flags) => string.Join(" / ", options.Where(o => flags.HasFlag(o.Key)).Select(o => o.Value));
        if (approval != null)
        {
            box.Children.Add(Label(T("上次授权 · ", "Last approved · ") + Names(approval.Selected) +
                (approval.AllowDj ? T(" / AI DJ 自动推荐", " / AI DJ recommendations") : "")));
            if (!PluginMediaHostPolicy.IsOffline(m.MediaHost) && approval.Selected.HasFlag(Capability.Resolve))
            {
                var qualityLabel = approval.PreferredQuality switch
                {
                    "standard" => T("标准 (128k)", "Standard (128k)"),
                    "high" => T("高品 (320k)", "High (320k)"),
                    "lossless" => T("无损 (FLAC)", "Lossless (FLAC)"),
                    _ => T("自动", "Auto")
                };
                box.Children.Add(Label(T("音质偏好 · ", "Quality preference · ") + qualityLabel));
                if (entry.Status is PluginStatus.Connected or PluginStatus.Ready or PluginStatus.Disabled)
                {
                    var qualityRow = Row();
                    foreach (var (code, caption) in new (string? Code, string Caption)[]
                    {
                        (null, T("自动", "Auto")),
                        ("standard", T("标准", "Standard")),
                        ("high", T("高品", "High")),
                        ("lossless", T("无损", "Lossless"))
                    })
                    {
                        var selectedCode = code;
                        var text = approval.PreferredQuality == selectedCode ? $"✓ {caption}" : caption;
                        ActionButton(qualityRow, text, () => _manager.SetQualityAsync(id, selectedCode));
                    }
                    box.Children.Add(qualityRow);
                }
            }
            if (entry.Status == PluginStatus.Connected && (approval.Selected & ~entry.Granted) != Capability.None)
            {
                box.Children.Add(Label(T("当前可用 · ", "Active · ") + Names(entry.Granted)));
                box.Children.Add(Label(T("已授权但插件未提供 · ", "Approved but unavailable · ") + Names(approval.Selected & ~entry.Granted)));
            }
            if (entry.Status == PluginStatus.NeedsConsent)
            {
                box.Children.Add(Label(T($"上次确认 v{approval.Manifest.Version}，请重新核对本次安装。", $"Last approved v{approval.Manifest.Version}. Review this installation.")));
                var added = m.Requested & ~approval.Manifest.Requested;
                var removed = approval.Manifest.Requested & ~m.Requested;
                if (added != Capability.None)
                    box.Children.Add(Label(T("新增申请 · ", "New requests · ") + Names(added)));
                if (removed != Capability.None)
                    box.Children.Add(Label(T("不再申请 · ", "No longer requested · ") + Names(removed)));
                var mediaChanged = !string.Equals(m.MediaHost, approval.Manifest.MediaHost, StringComparison.Ordinal);
                var loginChanged = !string.Equals(m.LoginHost, approval.Manifest.LoginHost, StringComparison.Ordinal);
                if (mediaChanged)
                    box.Children.Add(Label(T("媒体域名已变更 · ", "Media host changed · ") +
                        PluginMediaHostPolicy.FormatForDisplay(approval.Manifest.MediaHost) + " → " +
                        PluginMediaHostPolicy.FormatForDisplay(m.MediaHost)));
                if (loginChanged)
                    box.Children.Add(Label(T("登录域名已变更 · ", "Login host changed · ") +
                        (approval.Manifest.LoginHost ?? T("无", "None")) + " → " +
                        (m.LoginHost ?? T("无", "None"))));
                if (added == Capability.None && removed == Capability.None && !mediaChanged && !loginChanged)
                    box.Children.Add(Label(T("申请权限未变，仍需核对指纹并确认。",
                        "Requested permissions are unchanged. Verify the fingerprint and confirm.")));
            }
        }
        var row = Row();
        box.Children.Add(row);
        var detail = new StackPanel { Spacing = 5 };
        box.Children.Add(detail);
        if (entry.Status is PluginStatus.Pairing or PluginStatus.NeedsConsent or PluginStatus.Disabled
            or PluginStatus.Connected or PluginStatus.Ready)
        {
            ActionButton(row, approval == null ? T("配对", "Pair") : T("更改授权", "Permissions"), () =>
            {
                detail.Children.Clear();
                detail.Children.Add(Label(T("从独立可信渠道获取发布者证书 SHA-256 指纹。仅勾选需要的权限。",
                    "Get the publisher certificate SHA-256 fingerprint independently. Select only necessary permissions.")));
                if (_manager.CanImport)
                    detail.Children.Add(Label(T("插件将以当前用户权限运行，可访问本机文件。", "Plugins run with your user privileges and can access local files.")));
                var pin = new TextBox { Watermark = T("粘贴 SHA-256 指纹", "Paste SHA-256 fingerprint"), MaxLength = 128 };
                TextInputOptions.SetShowSuggestions(pin, false);
                TextInputOptions.SetAutoCapitalization(pin, false);
                TextInputOptions.SetContentType(pin, TextInputContentType.Url);
                detail.Children.Add(pin);
                var checks = new Dictionary<Capability, CheckBox>();
                foreach (var (flag, caption) in options.Where(o => entry.Available.HasFlag(o.Key)))
                {
                    var check = new PermissionCheck { Content = Label(caption), MinHeight = 40,
                        IsChecked = approval?.Selected.HasFlag(flag) == true };
                    checks.Add(flag, check);
                    detail.Children.Add(check);
                }
                PermissionCheck? dj = null;
                if (PluginRegistry.CanApproveDj(m, entry.Available))
                {
                    dj = new PermissionCheck
                    {
                        Content = Label(T("允许 AI DJ 自动推荐（发送生成的搜索词和曲目标识）",
                            "Allow AI DJ recommendations (sends generated queries and track IDs)")),
                        MinHeight = 40,
                        IsChecked = entry.Status != PluginStatus.NeedsConsent && approval?.AllowDj == true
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
                    detail.Children.Add(Label(T("需同时授权搜索和取流。关闭后仍可手动搜索。",
                        "Requires Search and Resolve. Leave off for manual searches only.")));
                }
                var feedback = Label("");
                detail.Children.Add(feedback);
                var actions = Row();
                detail.Children.Add(actions);
                ActionButton(actions, T("确认并启用", "Confirm and enable"), async () =>
                {
                    var fingerprint = (pin.Text ?? "").Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();
                    var selected = checks.Where(c => c.Value.IsChecked == true)
                        .Aggregate(Capability.None, (mask, c) => mask | c.Key);
                    if (selected == Capability.None || fingerprint != plugin.SignerSha256)
                    {
                        feedback.Text = selected == Capability.None
                            ? T("请至少选择一项权限。", "Select at least one permission.")
                            : T("证书指纹不匹配，请向发布者核对。", "Fingerprint mismatch. Verify it with the publisher.");
                        return true;
                    }
                    feedback.Text = "";
                    bool paired = await _manager.PairAsync(plugin, fingerprint, selected, dj?.IsChecked == true, approval?.PreferredQuality);
                    if (paired) detail.Children.Clear();
                    else feedback.Text = T("授权未完成。请重新扫描并检查配对记录。", "Could not pair. Rescan and check pairing records.");
                    return paired;
                });
                ActionButton(actions, T("取消", "Cancel"), () => { detail.Children.Clear(); return Task.FromResult(true); });
                return Task.FromResult(true);
            });
        }
        if (entry.Status == PluginStatus.Disabled)
            ActionButton(row, T("启用", "Enable"), () => _manager.EnableAsync(id, true));
        if (entry.Status is PluginStatus.Connected or PluginStatus.Ready or PluginStatus.Connecting)
            ActionButton(row, T("停用", "Disable"), () => _manager.EnableAsync(id, false));
        if (entry.Status == PluginStatus.Ready && entry.Attempts >= 3)
            ActionButton(row, T("重新连接", "Reconnect"), () => _manager.RetryAsync(id));
        if (entry.Previous is { } previous)
            ActionButton(row, T($"恢复 v{previous.Version}", $"Restore v{previous.Version}"), () =>
            {
                detail.Children.Clear();
                detail.Children.Add(Label(T($"将 v{m.Version} 替换为本机保留的 v{previous.Version} 并解除信任。恢复后请重新配对。",
                    $"Replace v{m.Version} with the local v{previous.Version} backup and forget this pairing. Pair again after recovery.")));
                detail.Children.Add(Label($"{previous.Manifest.DisplayName} · {PluginMediaHostPolicy.FormatForDisplay(previous.Manifest.MediaHost)}"));
                var actions = Row();
                detail.Children.Add(actions);
                ActionButton(actions, T("确认恢复", "Confirm restore"), () => _manager.RestoreAsync(plugin, previous));
                ActionButton(actions, T("取消", "Cancel"), () => { detail.Children.Clear(); return Task.FromResult(true); });
                return Task.FromResult(true);
            });
        ActionButton(row, T("诊断", "Details"), () =>
        {
            detail.Children.Clear();
            detail.Children.Add(Label(T("协议版本 ", "Protocol ") + m.Protocol + " · " + status));
            detail.Children.Add(Label("SHA-256  " + plugin.SignerSha256));
            if (entry.Status != PluginStatus.Missing)
                detail.Children.Add(Label(T("申请权限 · ", "Requested · ") + Names(m.Requested)));
            if (entry.Attempts > 0)
                detail.Children.Add(Label(T($"连续失败 {entry.Attempts} 次", $"Consecutive failures: {entry.Attempts}")));
            var report = DiagnosticSummary(entry, approval);
            detail.Children.Add(Label(report));
            var result = Label("");
            ActionButton(detail, T("复制诊断摘要", "Copy diagnostics"), async () =>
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
            detail.Children.Add(result);
            return Task.FromResult(true);
        });
        if (_openAppInfo != null)
            ActionButton(row, T("应用信息", "App info"), () => Task.FromResult(_openAppInfo(plugin.Package)));
        if (approval != null || (_manager.CanImport && entry.Status is PluginStatus.Pairing or PluginStatus.Conflict))
            ActionButton(row, approval != null ? T("解除信任", "Forget") : T("移除本地包", "Remove package"), () =>
            {
                detail.Children.Clear();
                detail.Children.Add(Label(approval != null
                    ? T("断开插件并删除配对？插件中的账号数据仍保留。", "Disconnect and forget this pairing? Account data stays in the plugin.")
                    : T("删除宿主管理的插件副本？原始安装包不变。", "Delete the imported copy? The original package will be kept.")));
                var actions = Row();
                detail.Children.Add(actions);
                ActionButton(actions, approval != null ? T("确认解除", "Confirm removal") : T("确认删除", "Confirm deletion"),
                    () => approval != null ? _manager.ForgetAsync(id) : _manager.RemoveAsync(plugin));
                ActionButton(actions, T("取消", "Cancel"), () => { detail.Children.Clear(); return Task.FromResult(true); });
                return Task.FromResult(true);
            });
        return box;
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
                (owner.Content as TextBlock)?.Text + (owner.IsChecked == true ? T("，已选", ", selected") : T("，未选", ", not selected"));
        }
    }
}
