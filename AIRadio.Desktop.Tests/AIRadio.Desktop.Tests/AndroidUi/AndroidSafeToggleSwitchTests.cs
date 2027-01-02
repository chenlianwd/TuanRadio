using System.Collections.Generic;
using AIRadio.Android.UI;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

/// <summary>
/// 安卓端的开关：对等节点只能带「点按」、不能带「切换」。
/// Avalonia 11.3.9 的安卓无障碍入口按对等节点实现的接口挑提供者，带切换的那个在填状态时抛异常——
/// 真机上读屏软件或界面自动化一读到开关，应用就崩。
/// </summary>
public sealed class AndroidSafeToggleSwitchTests
{
    // 与应用里一样先挂上 Fluent 主题：子类要靠它拿到开关的模板
    [AvaloniaFact]
    public void AutomationPeer_OffersClickOnly_NeverToggle()
    {
        using var _ = new Fluent();
        var peer = ControlAutomationPeer.CreatePeerForElement(new SafeToggleSwitch());

        Assert.DoesNotContain(typeof(IToggleProvider), peer.GetType().GetInterfaces());
        Assert.IsAssignableFrom<IInvokeProvider>(peer);
        Assert.Equal(nameof(ToggleSwitch), peer.GetClassName());
    }

    // 读屏软件上点一下，开关照常切换
    [AvaloniaFact]
    public void ClickFromAccessibility_TogglesTheSwitch()
    {
        using var _ = new Fluent();
        var toggle = new SafeToggleSwitch { AccessibleTitle = () => "Radio" };
        var peer = ControlAutomationPeer.CreatePeerForElement(toggle);
        var off = peer.GetName();
        Assert.StartsWith("Radio · ", off);
        var changes = new List<bool?>();
        toggle.IsCheckedChanged += (_, _) => changes.Add(toggle.IsChecked);
        var click = (IInvokeProvider)ControlAutomationPeer.CreatePeerForElement(toggle);

        click.Invoke();
        Assert.NotEqual(off, peer.GetName());
        click.Invoke();
        Assert.Equal(off, peer.GetName());

        Assert.Equal([true, false], changes);
        Assert.False(toggle.IsChecked);
    }

    // 外观与原来的开关一致：子类也要套上 Fluent 的开关模板（套不上时排版就崩，真机上设置页一打开就闪退）
    [AvaloniaFact]
    public void StillUsesTheFluentToggleSwitchTemplate()
    {
        using var _ = new Fluent();
        var toggle = new SafeToggleSwitch();
        var window = new Window { Content = toggle, Width = 300, Height = 200 };
        try
        {
            window.Show();
            window.UpdateLayout();

            Assert.Contains(toggle.GetVisualDescendants(), part => part.Name == "PART_MovingKnobs");
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class Fluent : IDisposable
    {
        private readonly FluentTheme _theme = new();

        public Fluent() => Application.Current!.Styles.Add(_theme);

        public void Dispose() => Application.Current!.Styles.Remove(_theme);
    }
}
