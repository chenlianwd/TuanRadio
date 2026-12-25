using System;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Button = Avalonia.Controls.Button;
using Orientation = Avalonia.Layout.Orientation;
using static AIRadio.Desktop.Services.AppLanguage;

namespace AIRadio.Desktop.Views;

internal sealed class LegacyMusicCleanupPanel : StackPanel
{
    private enum CleanupState
    {
        Idle,
        Running,
        Done,
        Failed
    }

    private CleanupState _state = CleanupState.Idle;
    private bool _pendingConfirm;
    private bool _subscribedLanguage;
    private TopLevel? _hostTopLevel;

    private readonly TextBlock _startLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _confirmLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _cancelLabel = new() { TextWrapping = TextWrapping.Wrap };

    internal TextBlock ExplanationText { get; }
    internal Button StartButton { get; }
    internal Button ConfirmButton { get; }
    internal Button CancelButton { get; }

    public LegacyMusicCleanupPanel(Func<ISecureStorage?> storage, Func<IAppPaths?> paths)
    {
        Spacing = 8;
        ExplanationText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        StartButton = new Button { Content = _startLabel };
        ConfirmButton = new Button { Content = _confirmLabel, IsVisible = false };
        CancelButton = new Button { Content = _cancelLabel, IsVisible = false };
        var confirmRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { ConfirmButton, CancelButton }
        };

        StartButton.Click += (_, _) => SetPendingConfirm(true);
        CancelButton.Click += (_, _) => SetPendingConfirm(false);
        AttachedToVisualTree += (_, _) =>
        {
            AttachLifetimeSubscriptions();
            RefreshLabels();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            DetachLifetimeSubscriptions();
            SetPendingConfirm(false);
        };
        EffectiveViewportChanged += (_, _) =>
        {
            if (!IsEffectivelyVisible && _pendingConfirm)
                SetPendingConfirm(false);
        };
        ConfirmButton.Click += async (_, _) =>
        {
            if (_state is CleanupState.Running or CleanupState.Done)
                return;
            SetPendingConfirm(false);
            _state = CleanupState.Running;
            StartButton.IsEnabled = false;
            RefreshLabels();
            try
            {
                if (storage() is not { } store || paths() is not { } dirs)
                    throw new InvalidOperationException();
                await Task.Run(() => LegacyMusicData.ClearLocalAccounts(store, dirs));
                _state = CleanupState.Done;
                RefreshLabels();
            }
            catch (Exception)
            {
                _state = CleanupState.Failed;
                StartButton.IsEnabled = true;
                RefreshLabels();
            }
        };

        Children.Add(ExplanationText);
        Children.Add(StartButton);
        Children.Add(confirmRow);
        RefreshLabels();
    }

    internal void ResetPending() => SetPendingConfirm(false);

    private void AttachLifetimeSubscriptions()
    {
        if (!_subscribedLanguage)
        {
            AppLanguage.Changed += OnLanguageChanged;
            _subscribedLanguage = true;
        }
        var topLevel = TopLevel.GetTopLevel(this);
        if (!ReferenceEquals(_hostTopLevel, topLevel))
        {
            if (_hostTopLevel != null)
                _hostTopLevel.Closed -= OnTopLevelClosed;
            _hostTopLevel = topLevel;
            if (_hostTopLevel != null)
                _hostTopLevel.Closed += OnTopLevelClosed;
        }
    }

    private void DetachLifetimeSubscriptions()
    {
        if (_subscribedLanguage)
        {
            AppLanguage.Changed -= OnLanguageChanged;
            _subscribedLanguage = false;
        }
        if (_hostTopLevel != null)
        {
            _hostTopLevel.Closed -= OnTopLevelClosed;
            _hostTopLevel = null;
        }
    }

    private void OnTopLevelClosed(object? sender, EventArgs e)
    {
        DetachLifetimeSubscriptions();
        SetPendingConfirm(false);
    }

    private void SetPendingConfirm(bool pending)
    {
        _pendingConfirm = pending && _state is CleanupState.Idle or CleanupState.Failed;
        ConfirmButton.IsVisible = _pendingConfirm;
        CancelButton.IsVisible = _pendingConfirm;
        StartButton.IsVisible = !_pendingConfirm;
    }

    private void OnLanguageChanged()
    {
        if (Avalonia.Application.Current == null)
            return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnLanguageChanged);
            return;
        }
        if (_subscribedLanguage)
            RefreshLabels();
    }

    internal void RefreshLabels()
    {
        ExplanationText.Text = T(
            "本版不再内置网易云、酷狗和 SoundCloud。原收藏、歌单和队列仍保留，旧登录与凭据不会自动恢复。清理只删除本机的历史账号/API 凭据、酷狗设备标识和云歌单缓存，无法撤销平台授权。",
            "NetEase, Kugou and SoundCloud are no longer built in. Favorites, playlists and queues are retained. Previous sign-ins and credentials are inactive. Cleanup removes only local legacy credentials, the Kugou device ID and its playlist cache. It does not revoke access on any platform.");
        _confirmLabel.Text = T("确认删除本机数据", "Confirm local deletion");
        _cancelLabel.Text = T("取消", "Cancel");
        _startLabel.Text = _state switch
        {
            CleanupState.Running => T("正在清理…", "Clearing…"),
            CleanupState.Done => T("已清理本机旧账号和云歌单缓存", "Local legacy accounts and playlist cache cleared"),
            CleanupState.Failed => T("清理未完成，点击重试", "Cleanup incomplete. Retry"),
            _ => T("清理旧版音乐账号数据", "Clear previous music account data")
        };
    }
}
