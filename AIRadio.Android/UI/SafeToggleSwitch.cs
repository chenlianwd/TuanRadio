using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Styling;

namespace AIRadio.Android.UI;

/// <summary>
/// 安卓各设置页用的开关。
/// Avalonia 11.3.9 的安卓无障碍实现给开关的对等节点挂「切换」提供者，填状态时反射调用把目标传错，
/// 读屏软件或界面自动化一读到开关，应用就崩（已发布的 11.3.x 都没修）。
/// 这里换成只提供「点按」的对等节点：安卓那一侧按对等节点实现的接口挑提供者，就不会碰它。
/// 通过可访问名称提供设置名和当前状态，保留点按操作。
/// </summary>
internal sealed class SafeToggleSwitch : ToggleSwitch
{
    public SafeToggleSwitch()
    {
        // 控件主题按精确类型套，子类拿不到 ToggleSwitch 的模板（套模板时会找不到部件而崩）：显式套上
        Theme = (ControlTheme)Avalonia.Application.Current!.FindResource(typeof(ToggleSwitch))!;
    }

    internal System.Func<string>? AccessibleTitle { get; init; }

    protected override AutomationPeer OnCreateAutomationPeer() => new ClickOnlyPeer(this);

    private sealed class ClickOnlyPeer(SafeToggleSwitch owner) : ContentControlAutomationPeer(owner), IInvokeProvider
    {
        public void Invoke()
        {
            EnsureEnabled();
            owner.Toggle();
        }

        protected override string GetNameCore()
        {
            var title = owner.AccessibleTitle?.Invoke() ?? base.GetNameCore();
            var state = owner.IsChecked == true
                ? AIRadio.Desktop.Services.AppLanguage.T("已开启", "On")
                : AIRadio.Desktop.Services.AppLanguage.T("已关闭", "Off");
            return string.IsNullOrWhiteSpace(title) ? state : $"{title} · {state}";
        }

        protected override string GetClassNameCore() => nameof(ToggleSwitch);
    }
}
