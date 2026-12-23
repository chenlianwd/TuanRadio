using System;
using System.Collections.Generic;
using AIRadio.Android.UI;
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
/// 安卓聊天页「轻点空白处收起软键盘」：键盘收不收起只看输入框还有没有焦点，
/// 所以这里用真实的指针管线盯着「什么时候放掉焦点、什么时候不放」，以及放掉之后草稿和光标还在。
/// 页面布局照着聊天页搭：消息滚动区、里面带一个点按复制功能的回复气泡和一个按钮，下面是输入坞。
/// </summary>
public sealed class AndroidChatKeyboardDismissTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly Grid Root;
        public readonly ScrollViewer Messages;
        public readonly Panel InputDock;
        public readonly TextBox Input;
        public readonly Button ConfirmButton;
        public readonly Button PromptButton;
        public readonly Button SendButton;
        public readonly Border ReplyBubble;
        public readonly Window Window;
        public readonly List<string> Actions = new();
        private readonly FluentTheme _theme = new();

        public Fixture()
        {
            Application.Current!.Styles.Add(_theme);

            var replyText = new TextBlock { Text = "这是 DJ 的回复" };
            ReplyBubble = new Border
            {
                Background = Brushes.Gray,
                Padding = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = replyText
            };
            ReplyBubble.Tapped += (_, _) => Actions.Add("copy");

            ConfirmButton = new Button { Content = "确认修改" };
            ConfirmButton.Click += (_, _) => Actions.Add("confirm");
            // 不抢焦点的按钮（触屏界面常见）：点了也不算点空白处
            PromptButton = new Button { Content = "快捷提问", Focusable = false };
            PromptButton.Click += (_, _) => Actions.Add("prompt");

            var messagesPanel = new StackPanel
            {
                Spacing = 10,
                Children = { ReplyBubble, ConfirmButton, PromptButton }
            };
            // 消息区的空白处要能被点到（透明背景），否则轻点落到页面外面，没人响应；
            // 也因为能被点到，从空白处起手拖动才滚得动列表
            Messages = new ScrollViewer { Content = messagesPanel, Background = Brushes.Transparent };

            Input = new TextBox { MinHeight = 40 };
            SendButton = new Button { Content = "发送" };
            SendButton.Click += (_, _) => Actions.Add("send");
            var inputGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 8,
                Children = { Input, SendButton }
            };
            Grid.SetColumn(SendButton, 1);
            InputDock = new Panel
            {
                Children = { new Border { Padding = new Thickness(8), Background = Brushes.Gray, Child = inputGrid } }
            };

            // 根网格的透明背景管的是行与行之间那几条缝（比如输入框正上方）
            Root = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                RowSpacing = 8,
                Background = Brushes.Transparent,
                Children = { Messages, InputDock }
            };
            Grid.SetRow(InputDock, 1);
            ChatKeyboardDismiss.Attach(Root, InputDock);

            Window = new Window { Content = Root, Width = 400, Height = 800 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        public bool InputHasFocus => Input.IsFocused;

        public IInputElement? Focused => Window.FocusManager?.GetFocusedElement();

        public Point CenterOf(Control control)
        {
            var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window);
            Assert.NotNull(point);
            return point.Value;
        }

        // 消息列表下面的空白处（气泡和按钮都排在顶上）
        public Point BlankArea
        {
            get
            {
                var bottom = Messages.TranslatePoint(new Point(0, Messages.Bounds.Height), Window)!.Value.Y;
                return new Point(Window.Bounds.Width / 2, bottom - 120);
            }
        }

        // 消息区与输入坞之间那条 8 像素的缝，也就是输入框正上方
        public Point GapAboveInput
        {
            get
            {
                var bottom = Messages.TranslatePoint(new Point(0, Messages.Bounds.Height), Window)!.Value.Y;
                return new Point(Window.Bounds.Width / 2, bottom + 4);
            }
        }

        public void Press(Point point) => Window.MouseDown(point, MouseButton.Left);

        public void Release(Point point) => Window.MouseUp(point, MouseButton.Left);

        public void Tap(Point point)
        {
            Window.MouseMove(point);
            Press(point);
            Release(point);
            Dispatcher.UIThread.RunJobs();
        }

        public void Drag(Point from, Point to)
        {
            Window.MouseMove(from);
            Press(from);
            Window.MouseMove(from + new Vector(0, 20));
            Window.MouseMove(to);
            Release(to);
            Dispatcher.UIThread.RunJobs();
        }

        public void FocusInputWithDraft()
        {
            Tap(CenterOf(Input));
            Assert.True(InputHasFocus);
            Input.Text = "draft with caret here";
            Input.CaretIndex = 7;
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            Application.Current!.Styles.Remove(_theme);
        }
    }

    [AvaloniaFact]
    public void TappingTheBlankArea_ReleasesInputFocus_KeepsTheDraft_AndTappingTheInputBringsFocusBack()
    {
        using var f = new Fixture();

        // 来回两轮：点空白收起、再点输入框继续编辑
        for (var round = 0; round < 2; round++)
        {
            f.FocusInputWithDraft();
            f.Tap(f.BlankArea);

            Assert.False(f.InputHasFocus);
            Assert.Null(f.Focused);
            Assert.Equal("draft with caret here", f.Input.Text);
            Assert.Equal(7, f.Input.CaretIndex);

            f.Tap(f.CenterOf(f.Input));
            Assert.True(f.InputHasFocus);
            Assert.Equal("draft with caret here", f.Input.Text);
        }
    }

    [AvaloniaFact]
    public void ScrollingTheMessages_DoesNotReleaseInputFocus()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();

        f.Drag(f.CenterOf(f.ReplyBubble), f.BlankArea);

        Assert.True(f.InputHasFocus);
        Assert.Equal("draft with caret here", f.Input.Text);
        Assert.Empty(f.Actions);
    }

    [AvaloniaFact]
    public void TappingInsideTheInput_NeverReleasesFocus()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();
        var inputTopLeft = f.Input.TranslatePoint(new Point(0, 0), f.Window)!.Value;
        var middle = inputTopLeft + new Vector(0, f.Input.Bounds.Height / 2);

        // 点输入框靠左、靠右两处，再在里面按着拖一段（选文字）：焦点都不放
        f.Tap(middle + new Vector(6, 0));
        Assert.True(f.InputHasFocus);
        f.Tap(middle + new Vector(f.Input.Bounds.Width - 6, 0));
        Assert.True(f.InputHasFocus);
        f.Drag(middle + new Vector(8, 0), middle + new Vector(120, 0));
        Assert.True(f.InputHasFocus);
        Assert.Equal("draft with caret here", f.Input.Text);
    }

    // 发送键在输入坞里：点它就是发送，收起逻辑不插手
    //（点完焦点挪到按钮上是 Avalonia 自己的规则：指针按下时把焦点给最近的可聚焦控件）
    [AvaloniaFact]
    public void TappingTheSendButton_SendsOnce_AndLeavesTheDraftAlone()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();

        f.Tap(f.CenterOf(f.SendButton));

        Assert.Equal(new[] { "send" }, f.Actions);
        Assert.Equal("draft with caret here", f.Input.Text);
    }

    [AvaloniaFact]
    public void TappingAButtonInTheMessages_RunsItOnce_AndIsNotTreatedAsABlankTap()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();

        f.Tap(f.CenterOf(f.ConfirmButton));

        Assert.Equal(new[] { "confirm" }, f.Actions);
        // 按钮按下时焦点自己就挪到了按钮上，输入框不再占着焦点
        Assert.False(f.InputHasFocus);
        Assert.Same(f.ConfirmButton, f.Focused);

        // 这时再点空白处：输入框本来就没占着焦点，别的控件上的焦点不去动
        f.Tap(f.BlankArea);
        Assert.Same(f.ConfirmButton, f.Focused);
    }

    [AvaloniaFact]
    public void TappingAButtonThatKeepsTheInputFocused_RunsItOnce_AndDoesNotDismiss()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();

        f.Tap(f.CenterOf(f.PromptButton));

        Assert.Equal(new[] { "prompt" }, f.Actions);
        Assert.True(f.InputHasFocus);
    }

    [AvaloniaFact]
    public void TappingAReplyBubble_StillCopies_AndReleasesInputFocus()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();

        f.Tap(f.CenterOf(f.ReplyBubble));

        Assert.Equal(new[] { "copy" }, f.Actions);
        Assert.False(f.InputHasFocus);
        Assert.Equal("draft with caret here", f.Input.Text);
    }

    [AvaloniaFact]
    public void TappingTheNarrowGapRightAboveTheInput_AlsoReleasesFocus()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();

        f.Tap(f.GapAboveInput);

        Assert.False(f.InputHasFocus);
        Assert.Equal("draft with caret here", f.Input.Text);
    }

    [AvaloniaFact]
    public void TappingTheBlankArea_WhenNothingIsFocused_LeavesFocusAlone()
    {
        using var f = new Fixture();
        Assert.Null(f.Focused);

        f.Tap(f.BlankArea);

        Assert.Null(f.Focused);
        Assert.Empty(f.Actions);
    }

    [AvaloniaFact]
    public void HidingThePage_ReleasesInputFocus_AndShowingItAgainDoesNotStealFocusBack()
    {
        using var f = new Fixture();
        f.FocusInputWithDraft();

        // 切到别的页签就是把这一页藏起来；切回来是再显示
        f.Root.IsVisible = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(f.InputHasFocus);

        f.Root.IsVisible = true;
        Dispatcher.UIThread.RunJobs();
        Assert.False(f.InputHasFocus);
        Assert.Equal("draft with caret here", f.Input.Text);
    }
}
