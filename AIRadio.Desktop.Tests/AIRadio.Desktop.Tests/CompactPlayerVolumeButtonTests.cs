using System;
using System.Linq;
using System.Reactive.Concurrency;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 回归锚定（2026-10-19 用户反馈：音量按钮点击后整块变绿看不清字形、未点击时反而像 hover）：
/// 根因——Avalonia 类型选择器只匹配精确类型（headless 实证 Button 样式对 ToggleButton 不生效），
/// MainWindow 的 Button 样式族覆盖不到它，Fluent 默认未选中态=半透明白浅底（视觉近似 hover）、
/// 选中态=实心 Accent 填充（ToggleButtonBackgroundChecked=SystemControlHighlightAccentBrush，
/// 图标同为 AccentGreen → 绿底绿字）。修复后：基础/hover 与 Button 家族同款 token，
/// checked（音量弹层展开）用半透明强调色。
/// headless 无 FluentTheme：装配仅含 ContentPresenter#PART_ContentPresenter 的最小模板
/// （结构与 Fluent 一致，不带 Background 绑定——C# Bind 是 LocalValue 优先级，
/// 会压过条件样式触发器，测不出模板级样式效果），使模板级样式真实落点。
/// </summary>
public class CompactPlayerVolumeButtonTests
{
    [AvaloniaFact]
    public void VolumeButton_FourStates_FollowButtonFamilyNotFluentAccent()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            var view = new CompactPlayer { DataContext = vm };
            var button = view.FindNameScope()?.Find<ToggleButton>("CompactVolumeButton")
                ?? throw new InvalidOperationException("CompactVolumeButton not found in CompactPlayer");
            button.Theme = CreateMinimalToggleTheme();
            // 裸窗口无 Window 模板 → 无 OverlayLayer，Popup.Open 会抛异常；
            // 弹层开启联动是既有行为（非本次回归范围），解除绑定后 checked 态仍由
            // ToggleButton 伪类真实驱动
            var popup = (button.Parent as Panel)?.Children.OfType<Popup>().FirstOrDefault()
                ?? throw new InvalidOperationException("volume Popup not found next to button");
            // Bind 同属性会替换并释放 XAML 装入的 IsOpen 绑定（ClearValue 压不住已编译绑定的回推）
            popup.Bind(Popup.IsOpenProperty, System.Reactive.Linq.Observable.Return(false));
            window = new Window
            {
                Content = view,
                Width = 560,
                Height = 140,
                RequestedThemeVariant = ThemeVariant.Dark,
            };
            window.Resources.MergedDictionaries.Add((ResourceDictionary)AvaloniaXamlLoader.Load(
                new Uri("avares://AIRadio/Themes/Colors.axaml")));
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var presenter = button.FindDescendantOfType<ContentPresenter>()
                ?? throw new InvalidOperationException("PART_ContentPresenter not realized");

            // 基础态：Button 家族同款底色（控件级样式，不再吃 Fluent 半透明白浅底）
            AssertColor("#11121620", button.Background);

            var center = button.TranslatePoint(
                new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseMove(center);
            Dispatcher.UIThread.RunJobs();

            // hover：家族同款 hover 底色
            AssertColor("#24212632", presenter.Background);

            // 点击 → checked（音量弹层展开）：半透明强调色，而非 Fluent 实心 Accent #FF56F5C4
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(":checked", button.Classes);
            AssertColor("#6656F5C4", presenter.Background); // checked + 指针仍在按钮上

            // 指针移开：checked 态仍保持半透明强调色
            window.MouseMove(new Point(10, 10));
            Dispatcher.UIThread.RunJobs();
            AssertColor("#3356F5C4", presenter.Background);

            // 再点 → 取消选中，回归普通按钮形态（hover→移开回基础底色）
            window.MouseMove(center);
            Dispatcher.UIThread.RunJobs();
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(":checked", button.Classes);
            AssertColor("#24212632", presenter.Background); // 未选中 + 指针悬停
            window.MouseMove(new Point(10, 10));
            Dispatcher.UIThread.RunJobs();
            AssertColor("#11121620", presenter.Background);
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    private static ControlTheme CreateMinimalToggleTheme()
    {
        var theme = new ControlTheme(typeof(ToggleButton));
        // ControlTheme 的模板经 Setter 注入（Template 属性不在 ControlTheme 上）。
        // ContentPresenter 背景走 TemplateBinding（Template 优先级）：非空才可命中
        // （同频谱命中层结论）、基态回落控件 Background、条件样式（StyleTrigger）可覆盖。
        theme.Setters.Add(new Setter(TemplatedControl.TemplateProperty,
            new FuncControlTemplate<ToggleButton>((control, _) =>
            {
                var presenter = new ContentPresenter { Name = "PART_ContentPresenter" };
                // Template 优先级绑定控件 Background（TemplateBinding 同语义）：
                // 基态回落控件底色、条件样式（StyleTrigger）可覆盖、解除后回落
                presenter.Bind(ContentPresenter.BackgroundProperty,
                    control.GetObservable(TemplatedControl.BackgroundProperty),
                    BindingPriority.Template);
                return presenter;
            })));
        return theme;
    }

    private static void AssertColor(string expected, IBrush? brush)
    {
        var solid = Assert.IsAssignableFrom<ISolidColorBrush>(brush);
        Assert.Equal(Color.Parse(expected), solid.Color);
    }

    [Theory]
    [InlineData(0.80f, 0.0, 1.0, 0.85f)]
    [InlineData(0.80f, 0.0, -1.0, 0.75f)]
    [InlineData(0.80f, 0.0, 2.0, 0.90f)]
    [InlineData(0.80f, 0.0, 0.2, 0.81f)]
    [InlineData(0.98f, 0.0, 1.0, 1.00f)]
    [InlineData(0.02f, 0.0, -1.0, 0.00f)]
    [InlineData(0.50f, 1.0, 0.0, 0.55f)]
    [InlineData(0.50f, -1.0, 0.0, 0.45f)]
    public void TryComputeWheelVolume_AppliesStepAndClamps(
        float current, double deltaX, double deltaY, float expected)
    {
        var ok = CompactPlayer.TryComputeWheelVolume(current, new Vector(deltaX, deltaY), out var next);

        Assert.True(ok);
        Assert.Equal(expected, next, precision: 4);
    }

    [Fact]
    public void TryComputeWheelVolume_IgnoresZeroAndNonFiniteDelta_AndAvoidsDriftOverTwentySteps()
    {
        Assert.False(CompactPlayer.TryComputeWheelVolume(0.5f, new Vector(0, 0), out var unchanged));
        Assert.Equal(0.5f, unchanged);
        Assert.False(CompactPlayer.TryComputeWheelVolume(0.5f, new Vector(0, double.NaN), out unchanged));
        Assert.Equal(0.5f, unchanged);
        Assert.False(CompactPlayer.TryComputeWheelVolume(0.5f, new Vector(1.0, double.NaN), out unchanged));
        Assert.Equal(0.5f, unchanged);
        Assert.False(CompactPlayer.TryComputeWheelVolume(0.5f, new Vector(double.NaN, 1.0), out unchanged));
        Assert.Equal(0.5f, unchanged);
        Assert.False(CompactPlayer.TryComputeWheelVolume(0.5f, new Vector(0, double.PositiveInfinity), out unchanged));
        Assert.Equal(0.5f, unchanged);

        var volume = 0f;
        for (var i = 0; i < 20; i++)
        {
            Assert.True(CompactPlayer.TryComputeWheelVolume(volume, new Vector(0, 1), out volume));
        }
        Assert.Equal(1f, volume, precision: 4);

        for (var i = 0; i < 20; i++)
        {
            Assert.True(CompactPlayer.TryComputeWheelVolume(volume, new Vector(0, -1), out volume));
        }
        Assert.Equal(0f, volume, precision: 4);
    }

    [AvaloniaFact]
    public void VolumeWheel_AdjustsVolumeOnlyWhenPopupIsOpen_AndDoesNotDoubleStep()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        var theme = new FluentTheme();
        Avalonia.Application.Current!.Styles.Add(theme);
        Window? window = null;
        try
        {
            vm.IsCompactMode = true;
            vm.PlayerVM.Volume = 0.50f;

            window = new MainWindow
            {
                DataContext = vm,
                Width = 460,
                Height = 120,
                RequestedThemeVariant = ThemeVariant.Dark,
                IsExplicitExit = true,
            };
            window.Resources.MergedDictionaries.Add((ResourceDictionary)AvaloniaXamlLoader.Load(
                new Uri("avares://AIRadio/Themes/Colors.axaml")));
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var view = window.FindDescendantOfType<CompactPlayer>()
                ?? throw new InvalidOperationException("CompactPlayer not found in MainWindow");
            var button = view.FindNameScope()?.Find<ToggleButton>("CompactVolumeButton")
                ?? throw new InvalidOperationException("CompactVolumeButton not found");
            var popup = view.FindNameScope()?.Find<Popup>("CompactVolumePopup")
                ?? throw new InvalidOperationException("CompactVolumePopup not found");
            var popupContent = view.FindNameScope()?.Find<Border>("CompactVolumePopupContent")
                ?? throw new InvalidOperationException("CompactVolumePopupContent not found");
            var slider = view.FindNameScope()?.Find<Slider>("CompactVolumeSlider")
                ?? throw new InvalidOperationException("CompactVolumeSlider not found");

            Assert.Equal(0.05, slider.SmallChange);
            Assert.Equal(0.1, slider.LargeChange);

            var pointer = new Pointer(1, PointerType.Mouse, true);

            // 1. 音量弹层未点开：在音量按钮上滚轮不应误改音量，也不应吞掉事件
            var closedWheel = CreateWheelEvent(button, pointer, new Vector(0, 1));
            button.RaiseEvent(closedWheel);
            Assert.False(closedWheel.Handled);
            Assert.Equal(0.50f, vm.PlayerVM.Volume, precision: 4);

            // 2. 点开音量按钮，弹出真实 Popup
            var buttonCenter = button.TranslatePoint(
                new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(buttonCenter, MouseButton.Left);
            window.MouseUp(buttonCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(button.IsChecked);
            Assert.True(popup.IsOpen);

            // 3. 在弹层滑块上向上滚轮 1 格：精确 +5%（验证不经 Popup 冒泡到宿主造成 +10% 双倍步进）
            var sliderUp = CreateWheelEvent(slider, pointer, new Vector(0, 1));
            slider.RaiseEvent(sliderUp);
            Dispatcher.UIThread.RunJobs();
            Assert.True(sliderUp.Handled);
            Assert.Equal(0.55f, vm.PlayerVM.Volume, precision: 4);
            Assert.Equal(0.55, slider.Value, precision: 4);
            Assert.True(popup.IsOpen);

            // 4. 在弹层内容边框上向下滚轮 2 格：精确 -10%
            var borderDown = CreateWheelEvent(popupContent, pointer, new Vector(0, -2));
            popupContent.RaiseEvent(borderDown);
            Dispatcher.UIThread.RunJobs();
            Assert.True(borderDown.Handled);
            Assert.Equal(0.45f, vm.PlayerVM.Volume, precision: 4);
            Assert.Equal(0.45, slider.Value, precision: 4);

            // 5. 鼠标仍停在音量按钮上经真实窗口输入管线直接向上滚轮 1 格：同样精确 +5%
            window.MouseWheel(buttonCenter, new Vector(0, 1));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.50f, vm.PlayerVM.Volume, precision: 4);
            Assert.Equal(0.50, slider.Value, precision: 4);

            // 5b. 经真实窗口输入管线直接滚在弹层内滑块坐标上：验证 OverlayLayer 模式下单次精确 +5%，不与 TopLevel 双倍叠加
            var sliderCenter = slider.TranslatePoint(
                new Point(slider.Bounds.Width / 2, slider.Bounds.Height / 2), window);
            Assert.NotNull(sliderCenter);
            window.MouseWheel(sliderCenter.Value, new Vector(0, 1));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0.55f, vm.PlayerVM.Volume, precision: 4);
            Assert.Equal(0.55, slider.Value, precision: 4);

            // 6. 顶边钳制到 100% 仍消费事件；关闭弹层后不再响应滚轮
            vm.PlayerVM.Volume = 0.98f;
            var clampUp = CreateWheelEvent(slider, pointer, new Vector(0, 1));
            slider.RaiseEvent(clampUp);
            Dispatcher.UIThread.RunJobs();
            Assert.True(clampUp.Handled);
            Assert.Equal(1.00f, vm.PlayerVM.Volume, precision: 4);

            // 6b. 音量弹层处于打开态时切回标准模式：不误改音量、也不吞掉标准模式的滚轮事件
            vm.IsCompactMode = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.IsVisible);
            var standardWheel = CreateWheelEvent(window, pointer, new Vector(0, -1));
            window.RaiseEvent(standardWheel);
            Assert.False(standardWheel.Handled);
            Assert.Equal(1.00f, vm.PlayerVM.Volume, precision: 4);

            // 切回简洁模式并关闭弹层后，再滚轮不再响应
            vm.IsCompactMode = true;
            Dispatcher.UIThread.RunJobs();
            button.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(popup.IsOpen);

            window.MouseWheel(buttonCenter, new Vector(0, -1));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1.00f, vm.PlayerVM.Volume, precision: 4);

            var afterClose = CreateWheelEvent(button, pointer, new Vector(0, -1));
            button.RaiseEvent(afterClose);
            Assert.False(afterClose.Handled);
            Assert.Equal(1.00f, vm.PlayerVM.Volume, precision: 4);
        }
        finally
        {
            window?.Close();
            Avalonia.Application.Current!.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    private static PointerWheelEventArgs CreateWheelEvent(InputElement source, Pointer pointer, Vector delta)
        => new(
            source,
            pointer,
            source,
            new Point(5, 5),
            0,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
            KeyModifiers.None,
            delta);
}
