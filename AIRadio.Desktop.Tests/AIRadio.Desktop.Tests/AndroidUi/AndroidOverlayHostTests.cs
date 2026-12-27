using System;
using System.Collections.Generic;
using System.Linq;
using AIRadio.Android.UI;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AIRadio.Desktop.Tests.AndroidUi;

/// <summary>
/// 安卓各页共用的弹层宿主：底部抽屉、操作菜单、确认弹窗、轻提示。
/// 退出账号、清空队列这些危险操作都靠它的确认弹窗，所以这里盯着「只有点了确认才执行、点完一定收起」。
/// </summary>
public sealed class AndroidOverlayHostTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly MobileOverlayHost Overlay = new();
        public readonly Window Window;
        private readonly FluentTheme _theme = new();
        private readonly string _language = AppLanguage.Current;

        public Fixture()
        {
            Application.Current!.Styles.Add(_theme);
            AppLanguage.Apply("zh");
            Window = new Window { Content = Overlay, Width = 400, Height = 800 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        // 抽屉里的内容要等排过版才进视觉树：每次找之前排一次
        public void Settle()
        {
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }

        // 抽屉里的操作按钮（圆角 14、文字标签），从上到下；右上角的「×」不算
        public string[] ButtonLabels
        {
            get
            {
                Settle();
                return Overlay.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Content is string && b.CornerRadius == new CornerRadius(14))
                    .Select(b => (string)b.Content!)
                    .ToArray();
            }
        }

        public Button ButtonNamed(string label)
        {
            Settle();
            return Overlay.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, label) && b.CornerRadius == new CornerRadius(14));
        }

        public TextBlock? TextOnScreen(string text)
        {
            Settle();
            return Overlay.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == text);
        }

        public void Click(Control target)
        {
            var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window);
            Assert.NotNull(point);
            Window.MouseMove(point.Value);
            Window.MouseDown(point.Value, MouseButton.Left);
            Window.MouseUp(point.Value, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            Application.Current!.Styles.Remove(_theme);
            AppLanguage.Apply(_language);
        }
    }

    [AvaloniaFact]
    public void ConfirmDialog_RunsTheActionOnlyWhenConfirmed_AndAlwaysCloses()
    {
        using var f = new Fixture();
        var confirmed = 0;
        f.Overlay.ShowConfirm("退出账号？", "退出后要重新扫码登录。", "退出", () => confirmed++);

        Assert.True(f.Overlay.IsSheetOpen);
        Assert.Equal(new[] { "取消", "退出" }, f.ButtonLabels);
        Assert.NotNull(f.TextOnScreen("退出账号？"));
        Assert.NotNull(f.TextOnScreen("退出后要重新扫码登录。"));

        f.Click(f.ButtonNamed("取消"));
        Assert.False(f.Overlay.IsSheetOpen);
        Assert.Equal(0, confirmed);

        f.Overlay.ShowConfirm("退出账号？", "退出后要重新扫码登录。", "退出", () => confirmed++);
        f.Click(f.ButtonNamed("退出"));
        Assert.Equal(1, confirmed);
        Assert.False(f.Overlay.IsSheetOpen);
        // 收起后抽屉里的按钮也摘掉了，点不到第二次
        Assert.Empty(f.ButtonLabels);

        // 已经收着了：再收一次什么都不做，也不会再执行
        f.Overlay.CloseSheet();
        Assert.Equal(1, confirmed);
    }

    [AvaloniaFact]
    public void ActionSheet_ListsTheActionsInOrder_AndRunsOnlyTheOneTapped()
    {
        using var f = new Fixture();
        var ran = new List<string>();
        f.Overlay.ShowActions("选一首", "共三首",
        [
            new SheetAction("播放", () => ran.Add("播放"), IsPrimary: true),
            new SheetAction("收藏", () => ran.Add("收藏")),
            new SheetAction("删除", () => ran.Add("删除"), IsDestructive: true),
        ]);

        Assert.Equal(new[] { "播放", "收藏", "删除" }, f.ButtonLabels);
        Assert.NotNull(f.TextOnScreen("选一首"));
        Assert.NotNull(f.TextOnScreen("共三首"));

        f.Click(f.ButtonNamed("删除"));
        Assert.Equal(new[] { "删除" }, ran);
        Assert.False(f.Overlay.IsSheetOpen);

        // 没有副标题就不多出一行
        f.Overlay.ShowActions("再来一次", null, [new SheetAction("播放", () => ran.Add("播放"))]);
        Assert.Equal(new[] { "播放" }, f.ButtonLabels);
    }

    [AvaloniaFact]
    public void AnotherSheetOnTop_TellsThePreviousOne_AndTheBackKeyClosesWhatIsOpen()
    {
        using var f = new Fixture();
        Assert.False(f.Overlay.TryHandleBack());

        var firstClosed = 0;
        f.Overlay.ShowSheet("甲", new TextBlock { Text = "甲的内容" }, onClosed: () => firstClosed++);
        Assert.True(f.Overlay.IsSheetOpen);
        // 返回键：有抽屉开着就收掉它，并告诉系统「这次返回我处理了」
        Assert.True(f.Overlay.TryHandleBack());
        Assert.False(f.Overlay.IsSheetOpen);
        Assert.Equal(1, firstClosed);

        // 甲还开着时又开一张：甲的那一次「关掉了」要交代清楚，新的一张照常开着
        f.Overlay.ShowSheet("甲", new TextBlock { Text = "甲的内容" }, onClosed: () => firstClosed++);
        f.Overlay.ShowSheet("乙", new TextBlock { Text = "乙的内容" });
        Assert.Equal(2, firstClosed);
        Assert.True(f.Overlay.IsSheetOpen);
        Assert.Null(f.TextOnScreen("甲的内容"));
        Assert.NotNull(f.TextOnScreen("乙的内容"));

        // 开着的时候换内容；收起之后换内容不算
        f.Overlay.UpdateSheetContent("乙二", new TextBlock { Text = "乙二的内容" });
        Assert.Null(f.TextOnScreen("乙的内容"));
        Assert.NotNull(f.TextOnScreen("乙二的内容"));
        Assert.True(f.Overlay.TryHandleBack());
        f.Overlay.UpdateSheetContent("丙", new TextBlock { Text = "丙的内容" });
        Assert.False(f.Overlay.IsSheetOpen);
        Assert.Null(f.TextOnScreen("丙的内容"));
    }

    [AvaloniaFact]
    public void Toast_ShowsTheMessageOnTheNextTick_AndIgnoresBlanks()
    {
        using var f = new Fixture();
        f.Overlay.ShowToast("已收藏");
        Dispatcher.UIThread.RunJobs();
        var pill = Assert.IsType<Border>(f.TextOnScreen("已收藏")!.Parent);
        Assert.True(pill.IsVisible);

        // 空白提示不改掉正在显示的那一句
        f.Overlay.ShowToast("   ");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("已收藏", f.TextOnScreen("已收藏")!.Text);
    }

    [AvaloniaFact]
    public void Keyboard_LiftsTheSheetAndTheToastAboveIt()
    {
        using var f = new Fixture();
        f.Overlay.ShowConfirm("改名字", "请输入新的名字。", "保存", () => { });
        // 轻提示平时停在底部导航上方（留 96）
        var toast = f.Overlay.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Margin == new Thickness(20, 0, 20, 96));

        f.Overlay.SetMiniPlayerHeight(66);
        Assert.Equal(162, toast.Margin.Bottom);
        f.Overlay.SetKeyboardInset(300);
        Assert.Equal(new Thickness(20, 0, 20, 316), toast.Margin);
        Assert.Contains(f.Overlay.GetVisualDescendants().OfType<Border>(), b => b.Margin == new Thickness(0, 0, 0, 300));

        f.Overlay.SetKeyboardInset(0);
        Assert.Equal(162, toast.Margin.Bottom);
        f.Overlay.SetMiniPlayerHeight(0);
        Assert.Equal(new Thickness(20, 0, 20, 96), toast.Margin);
        Assert.DoesNotContain(f.Overlay.GetVisualDescendants().OfType<Border>(), b => b.Margin.Bottom == 300);
    }
}
