using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reflection;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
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
/// 标题栏更新入口的无头界面宿主：真实主窗口（带着窗口级样式）、配色资源与词条字典，
/// 更新服务与发布说明是替身——不联网、不下载、不重启。宿主不起自动检查的调度。
/// </summary>
internal sealed class TitleBarUpdateTestHost : IDisposable
{
    private static readonly MethodInfo ButtonOnClick =
        typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Button.OnClick not found");

    private readonly FluentTheme _theme = new();
    private readonly ResourceDictionary _colors;
    private readonly ResourceDictionary _strings = new();
    private readonly System.Reactive.Concurrency.IScheduler _oldScheduler;
    private readonly Action _onLanguageChanged;
    private readonly string _dir;
    private readonly ResourceDictionary DarkColors;

    public FakeUpdateService Service { get; }
    public ScriptedNotes Notes { get; } = new();
    public List<string> Opened { get; } = new();
    public MainWindowViewModel Vm { get; }
    public SettingsViewModel Settings => Vm.SettingsVM;
    public MainWindow Window { get; }
    public TitleBar TitleBar { get; }
    public Button UpdateButton { get; }
    public Flyout Flyout { get; }

    private TitleBarUpdateTestHost(string? dir)
    {
        AppLanguage.Apply("zh");
        _dir = dir ?? UpdateTestHost.NewTempDir();
        Service = new FakeUpdateService();
        Vm = UpdateTestHost.CreateMainViewModel(Service, _dir, out _, Notes, url => Opened.Add(url));

        _oldScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        Application.Current!.Styles.Add(_theme);
        // 与应用默认一致：深色档
        Window = new MainWindow { DataContext = Vm, Width = 943, Height = 893, RequestedThemeVariant = ThemeVariant.Dark, IsExplicitExit = true };
        _colors = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://AIRadio/Themes/Colors.axaml"));
        DarkColors = (ResourceDictionary)_colors.ThemeDictionaries[ThemeVariant.Dark];
        Window.Resources.MergedDictionaries.Add(_colors);
        Window.Resources.MergedDictionaries.Add(_strings);
        // 与宿主应用同一套做法：语言变了就原地重填字符串字典，界面上的词条跟着换语言
        FillStrings();
        _onLanguageChanged = FillStrings;
        AppLanguage.Changed += _onLanguageChanged;
        Window.Show();
        Dispatcher.UIThread.RunJobs();

        TitleBar = Window.GetVisualDescendants().OfType<TitleBar>().Single();
        UpdateButton = TitleBar.FindControl<Button>("UpdateButton")
                       ?? throw new InvalidOperationException("UpdateButton not found");
        Flyout = Assert.IsType<Flyout>(UpdateButton.Flyout);
    }

    /// <summary>dir 留空就新建一个临时目录；要接着用上一个窗口留下的记录时传它的目录。</summary>
    public static TitleBarUpdateTestHost Create(string? dir = null) => new(dir);

    /// <summary>成功检查后落盘的记录（与设置文件同一个目录）。</summary>
    public string StateRecordPath => Path.Combine(_dir, "update-state.json");

    public string Dir => _dir;

    public void Dispose()
    {
        AppLanguage.Changed -= _onLanguageChanged;
        Window.Close();
        Application.Current!.Styles.Remove(_theme);
        Vm.Dispose();
        RxApp.MainThreadScheduler = _oldScheduler;
        AppLanguage.Apply("zh");
        // 临时目录不在这里删：留给测试进程退出时统一清理，记录要能被下一个窗口接着用
    }

    private void FillStrings()
    {
        _strings.Clear();
        foreach (var pair in AppLanguage.GetStringTable(AppLanguage.Current))
            _strings[pair.Key] = pair.Value;
    }

    // ───────────── 取控件 ─────────────

    public T TitleBarControl<T>(string name) where T : Control
        => TitleBar.FindControl<T>(name) ?? throw new InvalidOperationException($"{name} not found");

    public StackPanel Card => Assert.IsType<StackPanel>(Flyout.Content);

    /// <summary>配色里的一个键（存的是颜色，深色档）。</summary>
    public Color ColorOf(string key)
        => Assert.IsType<Color>(DarkColors[key]);

    public Color AccentColor => ColorOf("AccentGreen");

    public static Color BrushColor(IBrush? brush)
        => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    /// <summary>此刻露在外面的那一个主操作按钮（同一时刻只有一个）。</summary>
    public Button PrimaryButton
        => Card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("update-primary") && b.IsVisible);

    /// <summary>「稍后再说」：只挂 Click、没有 Command。</summary>
    public Button LaterButton
        => Card.GetVisualDescendants().OfType<Button>()
           .Single(b => b.Classes.Contains("update-secondary") && b.Command is null);

    public Button RecheckButton
        => Card.GetVisualDescendants().OfType<Button>()
           // 没有目标时主操作也是这个命令，所以只认次要按钮里的那一个
           .Single(b => b.Classes.Contains("update-secondary")
                      && ReferenceEquals(b.Command, Settings.CheckForUpdatesCommand));

    public Button ChangelogButton
        => Card.GetVisualDescendants().OfType<Button>()
           .Single(b => ReferenceEquals(b.Command, Settings.OpenUpdateReleasePageCommand));

    /// <summary>卡片里与设置页同一份进度的那条进度条（检查中的那条是不定进度）。</summary>
    public ProgressBar CardProgressBar
        => Card.GetVisualDescendants().OfType<ProgressBar>().Single(bar => !bar.IsIndeterminate);

    /// <summary>卡片的弹层呈现器（展开后才挂在视觉树上）。</summary>
    public FlyoutPresenter CardPresenter => Card.GetVisualAncestors().OfType<FlyoutPresenter>().First();

    public IReadOnlyList<string> CardTexts
        => Card.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsVisible).Select(t => t.Text ?? string.Empty).ToList();

    // ───────────── 输入 ─────────────

    public Point UpdateButtonCenter
        => UpdateButton.TranslatePoint(
            new Point(UpdateButton.Bounds.Width / 2, UpdateButton.Bounds.Height / 2), Window)!.Value;

    public Point TitleTextCenter
        => TitleBar.TranslatePoint(new Point(60, TitleBar.Bounds.Height / 2), Window)!.Value;

    public void ClickAt(Point point)
    {
        Window.MouseMove(point);
        Dispatcher.UIThread.RunJobs();
        Window.MouseDown(point, MouseButton.Left);
        Window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>像用户那样点标题栏的更新入口，并确认卡片展开了。</summary>
    public StackPanel OpenCardByClicking()
    {
        ClickAt(UpdateButtonCenter);
        Assert.True(Flyout.IsOpen, "点更新入口没有展开卡片");
        return Card;
    }

    public void ClickCardButton(Button button)
    {
        ButtonOnClick.Invoke(button, null);
        Dispatcher.UIThread.RunJobs();
    }

    public void SwitchLanguage(string language)
    {
        AppLanguage.Apply(language);
        Dispatcher.UIThread.RunJobs();
    }

    public void ShowSettings()
    {
        Vm.IsSettingsOpen = true;
        Dispatcher.UIThread.RunJobs();
    }
}
