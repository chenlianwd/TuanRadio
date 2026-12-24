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
    private readonly StackPanel _body = new() { Spacing = 8 };
    private readonly TextBlock _notice = Label("");
    private TopLevel? _window;
    private PluginSnapshot? _last;

    internal PluginManagementPanel(PluginManager manager)
    {
        _manager = manager;
        Spacing = 6;
        _body.IsVisible = false;
        _heading.Click += (_, _) =>
        {
            _body.IsVisible = !_body.IsVisible;
            _notice.Text = "";
            RenderSnapshot();
        };
        Children.Add(_heading);
        Children.Add(_body);
        Children.Add(_notice);
        AttachedToVisualTree += (_, _) =>
        {
            Detach();
            _window = TopLevel.GetTopLevel(this);
            if (_window == null) return;
            _window.Closed += Closed;
            _manager.Changed += Changed;
            AppLanguage.Changed += LanguageChanged;
            RenderSnapshot();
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
            && next.Failed.SequenceEqual(_last.Failed) && next.Rejected == _last.Rejected &&
            next.StorageError == _last.StorageError) return;
        RenderSnapshot();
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
            if (!success)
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
        return await _manager.ImportAsync(stream);
    }

    private void RenderSnapshot()
    {
        _last = _manager.Snapshot;
        _heading.Content = (_body.IsVisible ? "▾  " : "▸  ") + T("管理音乐插件", "Manage music plugins");
        _body.Children.Clear();
        if (!_body.IsVisible) return;
        var buttons = Row();
        if (_manager.CanImport) ActionButton(buttons, T("导入本地包", "Import package"), ImportAsync);
        ActionButton(buttons, T("重新扫描", "Rescan"), _manager.RefreshAsync);
        _body.Children.Add(buttons);
        if (_last.StorageError)
            _body.Children.Add(Label(T("无法读取配对记录，插件已停止。", "Cannot read pairing records. Plugins stopped.")));
        if (_last.Rejected > 0)
            _body.Children.Add(Label(T($"有 {_last.Rejected} 项未通过扫描。请检查签名和清单。",
                $"{_last.Rejected} rejected. Check signatures and manifests.")));
        if (_last.Listings.Length == 0)
            _body.Children.Add(Label(_manager.CanImport ?
                T("尚无插件。导入后需核对发布者并授权。", "No plugins. Verify the publisher after import.") :
                T("尚无插件。请先安装配套应用，再重新扫描。", "Install the companion app, then rescan.")));
        foreach (var entry in _last.Listings)
            AddPlugin(entry, _last.Approvals.FirstOrDefault(a => a.Manifest.ProviderId == entry.Plugin.Manifest.ProviderId));
    }

    private void AddPlugin(PluginListing entry, PluginApproval? approval)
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
            _ => T("连接失败", "Connection failed")
        };
        var box = new StackPanel { Spacing = 5, Margin = new Thickness(0, 6, 0, 4) };
        box.Children.Add(Label($"{m.DisplayName} · v{m.Version} · {status}"));
        box.Children.Add(Label($"{id}  /  {m.Package}"));
        box.Children.Add(Label(T("媒体域名 ", "Media host ") + m.MediaHost));
        if (m.LoginHost != null) box.Children.Add(Label(T("登录域名 ", "Login host ") + m.LoginHost));
        var options = new Dictionary<Capability, string>
        {
            [Capability.Search] = T("搜索（发送关键词）", "Search (sends queries)"),
            [Capability.Resolve] = T("取流（发送曲目标识）", "Resolve (sends track IDs)"),
            [Capability.Account] = T("登录与账号状态", "Sign-in and account status"),
            [Capability.Playlists] = T("读取歌单和曲目", "Read playlists and tracks")
        };
        if (approval != null)
        {
            box.Children.Add(Label(T("已授权 · ", "Granted · ") +
                string.Join(" / ", options.Where(o => approval.Selected.HasFlag(o.Key)).Select(o => o.Value))));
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
                foreach (var (flag, title) in options.Where(o => entry.Available.HasFlag(o.Key)))
                {
                    var check = new PermissionCheck { Content = Label(title), MinHeight = 40 };
                    checks.Add(flag, check);
                    detail.Children.Add(check);
                }
                var actions = Row();
                detail.Children.Add(actions);
                ActionButton(actions, T("确认并启用", "Confirm and enable"), async () =>
                {
                    var fingerprint = (pin.Text ?? "").Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();
                    var selected = checks.Where(c => c.Value.IsChecked == true)
                        .Aggregate(Capability.None, (mask, c) => mask | c.Key);
                    if (selected == Capability.None || fingerprint != plugin.SignerSha256)
                    {
                        _notice.Text = selected == Capability.None
                            ? T("请至少选择一项权限。", "Select at least one permission.")
                            : T("证书指纹不匹配，请向发布者核对。", "Fingerprint mismatch. Verify it with the publisher.");
                        return true;
                    }
                    bool paired = await _manager.PairAsync(plugin, fingerprint, selected);
                    if (paired) detail.Children.Clear();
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
        if (entry.Status == PluginStatus.Ready)
            ActionButton(row, T("重新连接", "Reconnect"), () => _manager.RetryAsync(id));
        ActionButton(row, T("诊断", "Details"), () =>
        {
            detail.Children.Clear();
            detail.Children.Add(Label(T("协议版本 ", "Protocol ") + m.Protocol + " · " + status));
            detail.Children.Add(Label("SHA-256  " + plugin.SignerSha256));
            if (_manager.Snapshot.Failed.Contains(id))
                detail.Children.Add(Label(T("连接中断或握手失败。检查插件是否可用及协议版本。", "Connection or handshake failed. Check availability and protocol.")));
            return Task.FromResult(true);
        });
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
        _body.Children.Add(box);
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
