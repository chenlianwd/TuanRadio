using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Win32;
using Moq;
using Xunit;

namespace AIRadio.Desktop.Tests;

// 双击 .trplugin 文件：系统再启动一个本程序并带路径。这里盖住「参数里取包」「交给已在运行的实例」
// 「送到我的音乐平台里只审查不安装」三段；卸载测试使用临时键，不修改系统文件关联。
public sealed class PluginPackageOpeningTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("tuanradio.pluginpackage", true)]
    [InlineData("Other.Handler", false)]
    public void RegistrationPreservesOtherHandlers(string? owner, bool allowed) =>
        Assert.Equal(allowed, PluginFileAssociation.CanRegisterDefault(owner));

    [Theory]
    [InlineData("TuanRadio.PluginPackage", false, false, false)]
    [InlineData("tuanradio.pluginpackage", true, false, true)]
    [InlineData("TuanRadio.PluginPackage", false, true, true)]
    [InlineData("Other.Handler", false, false, true)]
    [InlineData(null, false, false, true)]
    public void UnregisterRemovesOnlyOurEmptyAssociation(string? owner, bool extraValue, bool child, bool keep)
    {
        var path = $@"Software\TuanRadioTests-{Guid.NewGuid():N}";
        try
        {
            using var classes = Registry.CurrentUser.CreateSubKey(path, true, RegistryOptions.Volatile);
            using (var ext = classes.CreateSubKey(PluginFileAssociation.Extension, true, RegistryOptions.Volatile))
            {
                if (owner != null) ext.SetValue("", owner);
                if (extraValue) ext.SetValue("Content Type", "test");
                if (child) ext.CreateSubKey("OpenWithProgids", true, RegistryOptions.Volatile).Dispose();
            }
            PluginFileAssociation.RemoveAssociation(classes);
            PluginFileAssociation.RemoveAssociation(classes);
            using var result = classes.OpenSubKey(PluginFileAssociation.Extension);
            Assert.Equal(keep, result != null);
            if (result == null) return;
            Assert.Equal(owner == "Other.Handler" ? owner : null, result.GetValue(""));
            if (extraValue) Assert.Equal("test", result.GetValue("Content Type"));
            if (child) Assert.Contains("OpenWithProgids", result.GetSubKeyNames());
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void MultipleRequestsBeforeStartupAreDeliveredOnce()
    {
        var dir = Directory.CreateTempSubdirectory("plugin-open-burst-");
        try
        {
            var name = "Local\\AIRadio.Tests." + Guid.NewGuid().ToString("N");
            var paths = Enumerable.Range(0, 12).Select(i => Path.Combine(dir.FullName, $"{i}.trplugin")).ToArray();
            foreach (var path in paths)
            {
                using var sender = new PluginOpenRequest(dir.FullName, name);
                sender.Send(path);
            }
            var received = new List<string>();
            using var running = new PluginOpenRequest(dir.FullName, name);
            running.Start(received.Add);
            Assert.Equal(paths.Order(), received.Order());
            Assert.Empty(dir.GetFiles("*", SearchOption.AllDirectories));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FindPackage_TakesTheFirstExistingTrplugin_AndIgnoresEverythingElse()
    {
        var dir = Directory.CreateTempSubdirectory("plugin-open-args-");
        try
        {
            var package = Path.Combine(dir.FullName, "Demo.trplugin");
            File.WriteAllBytes(package, [1]);
            var notes = Path.Combine(dir.FullName, "notes.txt");
            File.WriteAllText(notes, "x");
            Assert.Equal(package, PluginOpenRequest.FindPackage(
                ["--veloapp-uninstall", Path.Combine(dir.FullName, "Missing.trplugin"), package, notes]));
            Assert.Null(PluginOpenRequest.FindPackage([notes]));
            Assert.Null(PluginOpenRequest.FindPackage([]));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task ASecondInstanceHandsItsPackageToTheRunningOne_EvenIfThatOneIsStillStarting()
    {
        var dir = Directory.CreateTempSubdirectory("plugin-open-ipc-");
        var name = "Local\\AIRadio.Tests." + Guid.NewGuid().ToString("N");
        var requestFolder = Path.Combine(dir.FullName, "plugin-open-requests");
        try
        {
            var package = Path.Combine(dir.FullName, "Demo.trplugin");
            File.WriteAllBytes(package, [1]);

            // 运行中的实例已经起了监听，第二个实例把路径交过来
            using (var running = new PluginOpenRequest(dir.FullName, name))
            {
                var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                running.Start(received.SetResult);
                using var second = new PluginOpenRequest(dir.FullName, name);
                second.Send(package);
                Assert.Equal(package, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            Assert.Empty(Directory.GetFiles(requestFolder));

            // 第二个实例先到、运行中的那个还没起监听：路径留在文件里，不丢
            var other = Path.Combine(dir.FullName, "Other.trplugin");
            File.WriteAllBytes(other, [1]);
            using (var early = new PluginOpenRequest(dir.FullName, name)) early.Send(other);
            using var late = new PluginOpenRequest(dir.FullName, name);
            var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            late.Start(pending.SetResult);
            Assert.Equal(other, await pending.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(Directory.GetFiles(requestFolder));
        }
        finally { Directory.Delete(dir.FullName, true); }
    }

    [AvaloniaFact]
    public async Task APackageOpenedFromExplorerIsReviewedInThePlatformsDialog_AndNothingIsInstalled()
    {
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        var app = Avalonia.Application.Current!;
        app.Styles.Add(theme);
        var dir = Directory.CreateTempSubdirectory("plugin-open-dialog-");
        var downloads = Directory.CreateTempSubdirectory("plugin-open-downloads-");
        var broker = new MusicSourceBroker();
        using var platform = new WindowsPluginPlatform(dir.FullName);
        using var manager = new PluginManager(broker, Path.Combine(dir.FullName, "permissions.json"), platform);
        using var vm = SearchDrawerTests.CreateViewModel(new Mock<IMusicSearchService>(), dir.FullName, broker);
        var owner = new MainWindow { DataContext = vm, IsExplicitExit = true };
        try
        {
            owner.Show();
            Dispatcher.UIThread.RunJobs();
            // 包放在安装目录之外，像从下载目录双击的那样（放进安装目录的包会被当成已安装）
            var package = Path.Combine(downloads.FullName, "Demo.trplugin");
            await File.WriteAllBytesAsync(package, WindowsPluginTests.Package(false, false).ToArray());

            // 没接插件平台的界面不开这个对话框
            using var plain = SearchDrawerTests.CreateViewModel(new Mock<IMusicSearchService>(), dir.FullName);
            Assert.Null(MusicPlatformButton.Show(plain, owner, package));
            Assert.Empty(owner.OwnedWindows);

            owner.Hide();
            Assert.False(owner.IsVisible);
            Assert.NotNull(MusicPlatformButton.Show(vm, owner, package));
            Assert.True(owner.IsVisible);
            var dialog = Assert.Single(owner.OwnedWindows);
            var panel = dialog.FindDescendantOfType<PluginManagementPanel>()!;
            // 主窗口模型构造时会按已存的设置切语言，这里两种语言都认
            bool HasAgree() => panel.GetVisualDescendants().OfType<Button>()
                .Any(b => b.Content is "同意并安装" or "Agree and install");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!HasAgree())
            {
                await Task.Delay(10, timeout.Token);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(), t =>
                t.Text is "确认前不会安装或替换插件。" or "Nothing is installed or replaced until you confirm.");
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.trplugin"));
            Assert.Single(Directory.GetFiles(dir.FullName, "*.tmp"));

            // 关掉对话框等于放弃这次审查：临时包跟着撤掉
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.tmp"));
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.trplugin"));
        }
        finally
        {
            owner.Close();
            app.Styles.Remove(theme);
            dir.Delete(true);
            downloads.Delete(true);
        }
    }
}
