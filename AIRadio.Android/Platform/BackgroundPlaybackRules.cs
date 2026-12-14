using System;
using System.Collections.Generic;

namespace AIRadio.Android.Platform;

/// <summary>系统现在对后台应用的态度，由平台层从系统服务读出来。</summary>
public readonly record struct BackgroundPlaybackState(
    bool PowerSaveMode,
    bool ExemptFromOptimization,
    string Manufacturer);

/// <summary>这台手机会不会掐后台播放。</summary>
public enum BackgroundPlaybackVerdict
{
    /// <summary>没发现会打断后台播放的限制。</summary>
    Unrestricted,

    /// <summary>省电模式开着，系统会限制后台应用。</summary>
    PowerSave,

    /// <summary>这家厂商的系统默认会清理后台应用，而应用还没进电池优化白名单。</summary>
    VendorRestriction,
}

/// <summary>引导里能打开的系统设置页。</summary>
public enum BackgroundPlaybackPage
{
    /// <summary>直接弹「允许应用一直后台运行」的系统对话框；系统不给弹时退到下一项。</summary>
    BatteryOptimizationRequest,

    /// <summary>电池优化列表，用户自己在里面找这个应用。</summary>
    BatteryOptimizationList,

    /// <summary>厂商的自启动 / 后台运行管理页；这家厂商没有已知入口时退到应用信息页。</summary>
    Autostart,

    /// <summary>应用信息页，各条路径的最后一道兜底。</summary>
    AppDetails,
}

/// <summary>
/// 判断要不要给省电引导。设计文档 §5.3：引导只给受限的设备，所以进了白名单就一律不提醒；
/// 没进白名单时，省电模式开着、或者这家厂商的系统默认会清后台，才算受限。
/// 厂商名单是真机验收时可以调整的那一项。
/// </summary>
public static class BackgroundPlaybackRules
{
    // 报的是系统名而不是品牌名：红米与 POCO 报 xiaomi，iQOO 报 vivo，一加与 realme 在新系统上多报 oppo
    private static readonly HashSet<string> RestrictiveManufacturers = new(StringComparer.OrdinalIgnoreCase)
    {
        "xiaomi", "huawei", "honor", "oppo", "realme", "oneplus", "vivo", "meizu", "nubia", "zte",
    };

    public static bool IsRestrictiveManufacturer(string? manufacturer)
        => !string.IsNullOrWhiteSpace(manufacturer) && RestrictiveManufacturers.Contains(manufacturer.Trim());

    // 各家系统里「自启动 / 后台运行管理」页的已知入口（包名/类名），新的在前。
    // 没有公开的查询办法，平台层只能挨个试；都打不开时退到应用信息页
    private static readonly Dictionary<string, string[]> AutostartComponents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["xiaomi"] =
        [
            "com.miui.securitycenter/com.miui.permcenter.autostart.AutoStartManagementActivity",
        ],
        ["huawei"] =
        [
            "com.huawei.systemmanager/com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity",
            "com.huawei.systemmanager/com.huawei.systemmanager.appcontrol.activity.StartupAppControlActivity",
            "com.huawei.systemmanager/com.huawei.systemmanager.optimize.process.ProtectActivity",
        ],
        ["honor"] =
        [
            "com.hihonor.systemmanager/com.hihonor.systemmanager.startupmgr.ui.StartupNormalAppListActivity",
            "com.hihonor.systemmanager/com.hihonor.systemmanager.appcontrol.activity.StartupAppControlActivity",
        ],
        ["oppo"] =
        [
            "com.coloros.safecenter/com.coloros.safecenter.permission.startup.StartupAppListActivity",
            "com.coloros.safecenter/com.coloros.safecenter.startupapp.StartupAppListActivity",
            "com.oppo.safe/com.oppo.safe.permission.startup.StartupAppListActivity",
        ],
        ["realme"] =
        [
            "com.coloros.safecenter/com.coloros.safecenter.permission.startup.StartupAppListActivity",
            "com.coloros.safecenter/com.coloros.safecenter.startupapp.StartupAppListActivity",
            "com.oppo.safe/com.oppo.safe.permission.startup.StartupAppListActivity",
        ],
        ["oneplus"] =
        [
            "com.oneplus.security/com.oneplus.security.chainlaunch.view.ChainLaunchAppListActivity",
            "com.coloros.safecenter/com.coloros.safecenter.permission.startup.StartupAppListActivity",
            "com.coloros.safecenter/com.coloros.safecenter.startupapp.StartupAppListActivity",
        ],
        ["vivo"] =
        [
            "com.vivo.permissionmanager/com.vivo.permissionmanager.activity.BgStartUpManagerActivity",
            "com.iqoo.secure/com.iqoo.secure.ui.phoneoptimize.BgStartUpManager",
            "com.iqoo.secure/com.iqoo.secure.safeguard.PurviewTabActivity",
        ],
        ["meizu"] =
        [
            "com.meizu.safe/com.meizu.safe.security.SHOW_APPSEC",
        ],
    };

    /// <summary>这家厂商已知的自启动管理页入口；没有记录时为空。</summary>
    public static IReadOnlyList<string> AutostartComponentsFor(string? manufacturer)
        => !string.IsNullOrWhiteSpace(manufacturer) && AutostartComponents.TryGetValue(manufacturer.Trim(), out var components)
            ? components
            : Array.Empty<string>();

    public static BackgroundPlaybackVerdict Evaluate(BackgroundPlaybackState state)
    {
        if (state.ExemptFromOptimization)
            return BackgroundPlaybackVerdict.Unrestricted;
        if (state.PowerSaveMode)
            return BackgroundPlaybackVerdict.PowerSave;
        return IsRestrictiveManufacturer(state.Manufacturer)
            ? BackgroundPlaybackVerdict.VendorRestriction
            : BackgroundPlaybackVerdict.Unrestricted;
    }
}
