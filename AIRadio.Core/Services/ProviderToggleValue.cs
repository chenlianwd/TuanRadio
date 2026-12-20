using System;
using System.Collections.Generic;
using System.Linq;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

/// <summary>一张确认卡片上的音源启停要一起校验。卡片保留原顺序，执行时先开后关。</summary>
public sealed record ProviderToggleValue(string ProviderId, bool Enabled)
{
    public static bool WouldDisableAll(IEnumerable<ChatSettingActionItem> items, IEnumerable<string> enabledIds)
    {
        var changes = items.Select(item => item.NewValue).OfType<ProviderToggleValue>().ToArray();
        if (changes.Length == 0)
            return false;

        var remaining = enabledIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            if (change.Enabled)
                remaining.Add(change.ProviderId);
            else
                remaining.Remove(change.ProviderId);
        }
        return remaining.Count == 0;
    }

    public static IEnumerable<ChatSettingActionItem> ExecutionOrder(IEnumerable<ChatSettingActionItem> items)
        => items.OrderBy(item => item.NewValue is ProviderToggleValue { Enabled: false });
}
