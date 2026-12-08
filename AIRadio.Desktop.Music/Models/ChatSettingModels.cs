using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AIRadio.Desktop.Services;

namespace AIRadio.Desktop.Models;

/// <summary>设置变更风险分级：仅 Low 可直接执行，Confirm 需用户点击卡片确认，未注册/敏感项硬拒绝。</summary>
public enum DjSettingRiskTier
{
    Low,
    Confirm
}

/// <summary>模型通过 &lt;cmd&gt; set_pref 产出的原始单条设置变更意图。</summary>
public sealed record DjSettingChangeRequest(string Key, JsonElement RawValue);

/// <summary>气泡内设置回执/确认卡片的生命周期状态。</summary>
public enum ChatSettingGroupState
{
    PendingConfirm,
    Applied,
    Reverted,
    Cancelled
}

/// <summary>气泡内单条设置变更记录（含前值/后值快照与按语言重译委托）。</summary>
public sealed class ChatSettingActionItem : INotifyPropertyChanged
{
    private readonly Func<string> _labelFactory;
    private readonly Func<object?, string> _valueFormatter;
    private object? _previousValue;
    private object? _newValue;

    public string Key { get; }
    public DjSettingRiskTier RiskTier { get; }

    /// <summary>归一化后的目标值（供中风险确认执行时消费）。</summary>
    public object? NewValue
    {
        get => _newValue;
        set
        {
            _newValue = value;
            NotifyDisplayChanged();
        }
    }

    /// <summary>执行前捕获的精确旧值（供一键撤销原子回滚）。</summary>
    public object? PreviousValue
    {
        get => _previousValue;
        set
        {
            _previousValue = value;
            NotifyDisplayChanged();
        }
    }

    /// <summary>附加回滚上下文（如天气坐标快照、目标主播 ID 等）。</summary>
    public object? RevertPayload { get; set; }

    /// <summary>该条目是否真的经由本次应用/确认落地变更；撤销仅回滚 WasApplied=true 的项，避免误覆写失败或无变化项。</summary>
    public bool WasApplied { get; set; }

    public string Label => _labelFactory();
    public string OldValueText => _valueFormatter(_previousValue);
    public string NewValueText => _valueFormatter(_newValue);
    public string DisplayLine => AppLanguage.T(
        $"{Label}：{OldValueText} → {NewValueText}",
        $"{Label}: {OldValueText} → {NewValueText}");
    public string RevertedLine => AppLanguage.T(
        $"{Label}：已恢复为 {OldValueText}",
        $"{Label}: restored to {OldValueText}");

    public event PropertyChangedEventHandler? PropertyChanged;

    public ChatSettingActionItem(
        string key,
        DjSettingRiskTier riskTier,
        Func<string> labelFactory,
        Func<object?, string> valueFormatter,
        object? previousValue,
        object? newValue,
        object? revertPayload = null,
        bool wasApplied = false)
    {
        Key = key;
        RiskTier = riskTier;
        _labelFactory = labelFactory;
        _valueFormatter = valueFormatter;
        _previousValue = previousValue;
        _newValue = newValue;
        RevertPayload = revertPayload;
        WasApplied = wasApplied;
    }

    public void RefreshLocalization() => NotifyDisplayChanged();

    private void NotifyDisplayChanged()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(OldValueText));
        OnPropertyChanged(nameof(NewValueText));
        OnPropertyChanged(nameof(DisplayLine));
        OnPropertyChanged(nameof(RevertedLine));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>挂在 ChatMessage 下的设置回执条或待确认卡片组（纯内存 UI 态，不送进 LLM 对话历史）。</summary>
public sealed class ChatSettingActionGroup : INotifyPropertyChanged
{
    private ChatSettingGroupState _state;
    private bool _isBusy;
    private string _errorMessage = string.Empty;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public IReadOnlyList<ChatSettingActionItem> Items { get; }

    public ChatSettingGroupState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            NotifyStateChanged();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanConfirm));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanRevert));
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_errorMessage, next, StringComparison.Ordinal)) return;
            _errorMessage = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);
    public bool IsPendingConfirm => _state == ChatSettingGroupState.PendingConfirm;
    public bool IsApplied => _state == ChatSettingGroupState.Applied;
    public bool IsReverted => _state == ChatSettingGroupState.Reverted;
    public bool IsCancelled => _state == ChatSettingGroupState.Cancelled;
    public bool IsActiveDisplay => _state is ChatSettingGroupState.PendingConfirm or ChatSettingGroupState.Applied;
    public bool CanConfirm => _state == ChatSettingGroupState.PendingConfirm && !_isBusy;
    public bool CanCancel => _state == ChatSettingGroupState.PendingConfirm && !_isBusy;
    public bool CanRevert => _state == ChatSettingGroupState.Applied && !_isBusy;

    public string HeaderText => _state switch
    {
        ChatSettingGroupState.PendingConfirm => AppLanguage.T("确认修改设置", "Confirm setting change"),
        ChatSettingGroupState.Applied => AppLanguage.T("已调整设置", "Setting updated"),
        ChatSettingGroupState.Reverted => AppLanguage.T("已撤销修改", "Change reverted"),
        ChatSettingGroupState.Cancelled => AppLanguage.T("已取消修改", "Change cancelled"),
        _ => string.Empty
    };

    public string ConfirmButtonText => AppLanguage.T("确认修改", "Confirm");
    public string CancelButtonText => AppLanguage.T("取消", "Cancel");
    public string RevertButtonText => AppLanguage.T("撤销", "Undo");

    public event PropertyChangedEventHandler? PropertyChanged;

    public ChatSettingActionGroup(IReadOnlyList<ChatSettingActionItem> items, ChatSettingGroupState initialState)
    {
        Items = items;
        _state = initialState;
    }

    public void RefreshLocalization()
    {
        foreach (var item in Items)
            item.RefreshLocalization();
        OnPropertyChanged(nameof(HeaderText));
        OnPropertyChanged(nameof(ConfirmButtonText));
        OnPropertyChanged(nameof(CancelButtonText));
        OnPropertyChanged(nameof(RevertButtonText));
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(IsPendingConfirm));
        OnPropertyChanged(nameof(IsApplied));
        OnPropertyChanged(nameof(IsReverted));
        OnPropertyChanged(nameof(IsCancelled));
        OnPropertyChanged(nameof(IsActiveDisplay));
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRevert));
        OnPropertyChanged(nameof(HeaderText));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
