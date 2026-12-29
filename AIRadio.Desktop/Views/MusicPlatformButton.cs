using System;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.ViewModels;
using Avalonia.Controls;
using Avalonia.Layout;

namespace AIRadio.Desktop.Views;

internal sealed class MusicPlatformButton : Button
{
    protected override Type StyleKeyOverride => typeof(Button);

    public MusicPlatformButton()
    {
        AttachedToVisualTree += (_, _) => UpdateLabel();
        EffectiveViewportChanged += (_, _) => { if (IsEffectivelyVisible) UpdateLabel(); };
        DataContextChanged += (_, _) => UpdateLabel();
        Click += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm && TopLevel.GetTopLevel(this) is Window owner)
                _ = Show(vm, owner);
        };
    }

    /// <summary>
    /// 「我的音乐平台」对话框。带 <paramref name="packagePath"/> 时（双击 .trplugin 启动的）打开即把它送去审查，
    /// 装不装仍由用户在那张卡片上决定。不可用时返回 null。
    /// </summary>
    internal static Task? Show(MainWindowViewModel vm, Window owner, string? packagePath = null, string? playbackFor = null)
    {
        if (vm.SettingsVM.PluginBroker is not { PluginManager: { } manager } broker ||
            vm.SettingsVM.PluginAudio is not { } audio) return null;
        var panel = new StackPanel { Spacing = 12, Margin = new Avalonia.Thickness(18) };
        var dialog = new Window
        {
            Title = AppLanguage.T("我的音乐平台", "My music platforms"),
            Width = 480, Height = 570, MinWidth = 320, MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = panel }
        };
        var back = new Button { Content = AppLanguage.T("返回", "Back"), HorizontalAlignment = HorizontalAlignment.Right };
        back.Click += (_, _) => dialog.Close();
        // Detach the library as on navigation. Closing this dialog must not end queue pagination.
        dialog.Closing += (_, _) => dialog.Content = null;
        panel.Children.Add(back);
        if (vm.PlaylistVM.BatchRematchLabel.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = AppLanguage.T("原收藏和歌单已保留。连接平台后，可返回曲库选择「批量匹配」并核对歌曲版本。",
                    "Your favorites and playlists are retained. After connecting, return to Library and use Find versions."),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap
            });
        var plugins = new PluginManagementPanel(manager, expanded: true);
        panel.Children.Add(plugins);
        panel.Children.Add(new MusicPluginPanel(broker, audio));
        dialog.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape && !e.Handled) dialog.Close(); };
        if (packagePath != null)
        {
            if (!owner.IsVisible) owner.Show();
            if (owner.WindowState == WindowState.Minimized) owner.WindowState = WindowState.Normal;
            owner.Activate();
            dialog.Opened += (_, _) => _ = plugins.OpenPackageAsync(packagePath);
        }
        if (playbackFor != null) dialog.Opened += (_, _) => plugins.ReviewPlayback(playbackFor);
        return dialog.ShowDialog(owner);
    }

    private void UpdateLabel()
    {
        IsVisible = DataContext is MainWindowViewModel vm && vm.SettingsVM.PluginBroker?.PluginManager != null && vm.SettingsVM.PluginAudio != null;
        Content = AppLanguage.T("＋ 音乐平台", "＋ Platforms");
        ToolTip.SetTip(this, AppLanguage.T("添加音乐平台 / 我的歌单", "Add music platform / My playlists"));
    }
}
