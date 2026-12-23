using System;
using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using System.Reflection;
using System.Threading.Tasks;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moq;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

public class SettingsMusicProviderDragTests
{
    private static string CreateTempSettingsFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "settings.json");
    }

    [Fact]
    public async Task ReorderMusicProviderAsync_MovesDirectlyAcrossMultipleSlotsAndPersists()
    {
        var settingsFile = CreateTempSettingsFile();
        var dir = Path.GetDirectoryName(settingsFile)!;
        try
        {
            var mockLlm = new Mock<ILLMService>();
            var mockStorage = new Mock<ISecureStorage>();
            var broker = new MusicSourceBroker(
                new LocalLibraryProvider(Path.Combine(dir, "library.json")),
                new OpenSubsonicProvider(mockStorage.Object),
                new AudiusProvider(storage: mockStorage.Object),
                new JamendoProvider(storage: mockStorage.Object));

            using (var vm = new SettingsViewModel(mockLlm.Object, mockStorage.Object,
                       settingsFile, musicSearch: broker))
            {
                await vm.LoadAsync();
                Assert.Equal(new[] { "local", "opensubsonic", "audius", "jamendo" },
                    vm.MusicProviders.Select(p => p.Id).ToArray());

                // 一次操作把末尾音源直接拖到最优先
                await vm.ReorderMusicProviderAsync(3, 0);
                Assert.Equal(new[] { "jamendo", "local", "opensubsonic", "audius" },
                    vm.MusicProviders.Select(p => p.Id).ToArray());

                // 一次操作把首个音源拖到第 3 位（索引 2）
                await vm.ReorderMusicProviderAsync(0, 2);
                Assert.Equal(new[] { "local", "opensubsonic", "jamendo", "audius" },
                    vm.MusicProviders.Select(p => p.Id).ToArray());

                // 越界与原地不改变顺序
                await vm.ReorderMusicProviderAsync(-1, 0);
                await vm.ReorderMusicProviderAsync(99, 0);
                await vm.ReorderMusicProviderAsync(1, 1);
                Assert.Equal(new[] { "local", "opensubsonic", "jamendo", "audius" },
                    vm.MusicProviders.Select(p => p.Id).ToArray());
            }

            // 重新加载设置确认持久化生效
            var restoredBroker = new MusicSourceBroker(
                new LocalLibraryProvider(Path.Combine(dir, "library.json")),
                new OpenSubsonicProvider(mockStorage.Object),
                new AudiusProvider(storage: mockStorage.Object),
                new JamendoProvider(storage: mockStorage.Object));
            using var restored = new SettingsViewModel(mockLlm.Object, mockStorage.Object,
                settingsFile, musicSearch: restoredBroker);
            await restored.LoadAsync();
            Assert.Equal(new[] { "local", "opensubsonic", "jamendo", "audius" },
                restored.MusicProviders.Select(p => p.Id).ToArray());
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ComputeMusicProviderDropTarget_HandlesTopMiddleBottomAndNoOpSlots()
    {
        var rows = new (int Index, double Top, double Height)[]
        {
            (0, 0, 40),
            (1, 40, 40),
            (2, 80, 40),
            (3, 120, 40)
        };

        // 末尾项（3）拖到最顶行上半区 → 落点 0，指示线在 0
        var toTop = SettingsView.ComputeMusicProviderDropTarget(rows, y: 5, oldIndex: 3, totalCount: 4);
        Assert.Equal(0, toTop.TargetIndex);
        Assert.Equal(0, toTop.IndicatorY);

        // 首项（0）拖到最后一行下半区 → 落点 3，指示线在 160
        var toBottom = SettingsView.ComputeMusicProviderDropTarget(rows, y: 150, oldIndex: 0, totalCount: 4);
        Assert.Equal(3, toBottom.TargetIndex);
        Assert.Equal(160, toBottom.IndicatorY);

        // 首项（0）拖到第 3 行（index=3）上半区 → 移至 index 2，指示线在 120
        var toBeforeLast = SettingsView.ComputeMusicProviderDropTarget(rows, y: 130, oldIndex: 0, totalCount: 4);
        Assert.Equal(2, toBeforeLast.TargetIndex);
        Assert.Equal(120, toBeforeLast.IndicatorY);

        // 拖动项 1 到自身上半区或下半区 → 仍为 1（无变化）
        var selfUpper = SettingsView.ComputeMusicProviderDropTarget(rows, y: 50, oldIndex: 1, totalCount: 4);
        Assert.Equal(1, selfUpper.TargetIndex);
        var selfLower = SettingsView.ComputeMusicProviderDropTarget(rows, y: 70, oldIndex: 1, totalCount: 4);
        Assert.Equal(1, selfLower.TargetIndex);

        // 空列表安全返回
        var empty = SettingsView.ComputeMusicProviderDropTarget(Array.Empty<(int, double, double)>(), y: 10, oldIndex: 0, totalCount: 0);
        Assert.Equal(0, empty.TargetIndex);
    }

    [AvaloniaFact]
    public void ProviderRow_PointerPressLocksDragOrigin_AndToggleSwitchDoesNotStartDrag()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mockStorage = new Mock<ISecureStorage>();
        var broker = new MusicSourceBroker(
            new LocalLibraryProvider(Path.Combine(dir, "library.json")),
            new OpenSubsonicProvider(mockStorage.Object),
            new AudiusProvider(storage: mockStorage.Object));
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _, null, broker);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, Width = 800, Height = 1000, IsExplicitExit = true };
            window.Show();
            vm.IsSettingsOpen = true;
            vm.SettingsVM.TabIndex = 1;
            Dispatcher.UIThread.RunJobs();

            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");

            // 确认旧的 ↑/↓ 按钮已移除，改为拖拽行
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(),
                b => b.Content as string is "↑" or "↓");

            var rows = view.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains("provider-row"))
                .ToList();
            Assert.Equal(3, rows.Count);

            var originField = typeof(SettingsView).GetField("_providerDragOrigin",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            var oldIndexField = typeof(SettingsView).GetField("_providerDragOldIndex",
                BindingFlags.NonPublic | BindingFlags.Instance)!;

            // 1. 按下第 3 行（索引 2）的非开关区域 → 锁定拖拽起点与行索引
            var thirdRow = rows[2];
            thirdRow.BringIntoView();
            Dispatcher.UIThread.RunJobs();
            var rowPoint = thirdRow.TranslatePoint(new Point(12, thirdRow.Bounds.Height / 2), window)
                ?? throw new InvalidOperationException("cannot translate row position");
            window.MouseMove(rowPoint);
            window.MouseDown(rowPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(originField.GetValue(view));
            Assert.Equal(2, oldIndexField.GetValue(view));

            // 松手清理起点
            window.MouseUp(rowPoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(originField.GetValue(view));
            Assert.Equal(-1, oldIndexField.GetValue(view));

            // 2. 按下行内 ToggleSwitch → 不得触发拖拽起点锁定
            var toggle = thirdRow.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            var togglePoint = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window)
                ?? throw new InvalidOperationException("cannot translate toggle position");
            window.MouseMove(togglePoint);
            window.MouseDown(togglePoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Null(originField.GetValue(view));
            window.MouseUp(togglePoint, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact]
    public void ProviderRow_DragOverAndDrop_ReordersDirectlyToTopAndHidesIndicator()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var dir = Path.Combine(Path.GetTempPath(), "AIRadio.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var mockStorage = new Mock<ISecureStorage>();
        var broker = new MusicSourceBroker(
            new LocalLibraryProvider(Path.Combine(dir, "library.json")),
            new OpenSubsonicProvider(mockStorage.Object),
            new AudiusProvider(storage: mockStorage.Object));
        var vm = ChatAreaMicButtonTests.CreateViewModel(out _, null, broker);
        Window? window = null;
        var theme = new FluentTheme();
        var app = Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, Width = 800, Height = 720, IsExplicitExit = true };
            window.Show();
            vm.IsSettingsOpen = true;
            vm.SettingsVM.TabIndex = 1;
            Dispatcher.UIThread.RunJobs();

            var view = window.FindDescendantOfType<SettingsView>()
                ?? throw new InvalidOperationException("SettingsView not found");
            var host = view.FindControl<Grid>("MusicProvidersHost")
                ?? throw new InvalidOperationException("MusicProvidersHost not found");
            var indicator = view.FindControl<Border>("MusicProviderDropIndicator")
                ?? throw new InvalidOperationException("MusicProviderDropIndicator not found");

            Assert.Equal(new[] { "local", "opensubsonic", "audius" },
                vm.SettingsVM.MusicProviders.Select(p => p.Id).ToArray());

            var formatField = typeof(SettingsView).GetField("MusicProviderDragFormat",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            var format = (DataFormat<string>)formatField.GetValue(null)!;

            var transferItem = new DataTransferItem();
            transferItem.Set(format, "2"); // 拖起末尾的 audius（索引 2）
            var transfer = new DataTransfer();
            transfer.Add(transferItem);

            // 越界源索引应拒绝拖放且不显示指示线
            var invalidItem = new DataTransferItem();
            invalidItem.Set(format, "99");
            var invalidTransfer = new DataTransfer();
            invalidTransfer.Add(invalidItem);
            var invalidDragOver = new DragEventArgs(
                DragDrop.DragOverEvent, invalidTransfer, host, new Point(20, 2), KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Move
            };
            host.RaiseEvent(invalidDragOver);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(DragDropEffects.None, invalidDragOver.DragEffects);
            Assert.False(indicator.IsVisible);

            // DragOver 落在自身槽位（底部）→ 允许 Move 但不误亮指示线
            var selfDragOver = new DragEventArgs(
                DragDrop.DragOverEvent, transfer, host, new Point(20, Math.Max(0, host.Bounds.Height - 2)), KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Move
            };
            host.RaiseEvent(selfDragOver);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(DragDropEffects.Move, selfDragOver.DragEffects);
            Assert.False(indicator.IsVisible);

            // 拖起首项（索引 0）到底部槽位 → 指示线显示且底缘不超出容器高度（防 1px 布局抖动）
            var firstItem = new DataTransferItem();
            firstItem.Set(format, "0");
            var firstTransfer = new DataTransfer();
            firstTransfer.Add(firstItem);
            var bottomDragOver = new DragEventArgs(
                DragDrop.DragOverEvent, firstTransfer, host, new Point(20, host.Bounds.Height + 5), KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Move
            };
            host.RaiseEvent(bottomDragOver);
            Dispatcher.UIThread.RunJobs();
            Assert.True(indicator.IsVisible);
            Assert.True(indicator.Margin.Top + indicator.Height <= host.Bounds.Height + 0.5,
                $"指示线越界：Margin.Top={indicator.Margin.Top}, Height={indicator.Height}, hostHeight={host.Bounds.Height}");

            // DragLeave 应隐藏指示线
            var dragLeave = new DragEventArgs(
                DragDrop.DragLeaveEvent, firstTransfer, host, new Point(-10, -10), KeyModifiers.None);
            host.RaiseEvent(dragLeave);
            Dispatcher.UIThread.RunJobs();
            Assert.False(indicator.IsVisible);

            // DragOver 到顶部（y=2）→ 指示线显示且允许 Move
            var dragOver = new DragEventArgs(
                DragDrop.DragOverEvent,
                transfer,
                host,
                new Point(20, 2),
                KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Move
            };
            host.RaiseEvent(dragOver);
            Dispatcher.UIThread.RunJobs();

            Assert.True(indicator.IsVisible);
            Assert.Equal(DragDropEffects.Move, dragOver.DragEffects);

            // Drop 到顶部（y=2）→ 一次性把 audius 移到第 0 位并隐藏指示线
            var drop = new DragEventArgs(
                DragDrop.DropEvent,
                transfer,
                host,
                new Point(20, 2),
                KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Move
            };
            host.RaiseEvent(drop);
            Dispatcher.UIThread.RunJobs();

            Assert.False(indicator.IsVisible);
            Assert.Equal(new[] { "audius", "local", "opensubsonic" },
                vm.SettingsVM.MusicProviders.Select(p => p.Id).ToArray());
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
