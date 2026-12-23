using System;
using System.Linq;
using System.Reactive.Concurrency;
using AIRadio.Desktop.ViewModels;
using AIRadio.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;
using Avalonia.VisualTree;
using ReactiveUI;
using Xunit;

namespace AIRadio.Desktop.Tests;

/// <summary>
/// 回归（2026-12-01 用户截图反馈）：
/// 1. 随机播放按钮图标曾使用两条 45° 直线交叉（形似缩放/斜叉），与主流音乐软件的
///    「水平进出 + 中段交叉 + 双右向箭头」随机图标语义不符；
/// 2. 在窗口最小宽度（700px）附近，中部 6 枚播控按钮总宽（276px）超出中列实际可用宽（257px，
///    左列 165px、右列曲库+音量实测 204px），导致右侧心形收藏按钮溢出并与右列曲库按钮重叠约 19px。
/// </summary>
public class PlayerDeckTransportLayoutTests
{
    [AvaloniaTheory]
    [InlineData(700)]
    [InlineData(720)]
    [InlineData(760)]
    [InlineData(943)]
    public void TransportRow_DoesNotOverlapLibraryButton_AndPreservesClearGroupSeparation(double windowWidth)
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        var theme = new FluentTheme();
        var app = Application.Current!;
        app.Styles.Add(theme);
        try
        {
            window = new MainWindow { DataContext = vm, Width = windowWidth, Height = 760, IsExplicitExit = true };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var deck = window.FindDescendantOfType<PlayerDeck>()
                ?? throw new InvalidOperationException("PlayerDeck not found");
            var transportRow = deck.FindControl<StackPanel>("TransportRow")
                ?? throw new InvalidOperationException("TransportRow not found");
            var shuffle = deck.FindControl<Button>("ShuffleButton")
                ?? throw new InvalidOperationException("ShuffleButton not found");
            var repeat = deck.FindControl<Button>("RepeatButton")
                ?? throw new InvalidOperationException("RepeatButton not found");
            var favorite = deck.FindControl<Button>("FavoriteButton")
                ?? throw new InvalidOperationException("FavoriteButton not found");
            var library = deck.FindControl<Button>("LibraryButton")
                ?? throw new InvalidOperationException("LibraryButton not found");

            var deckGrid = Assert.IsType<Grid>(transportRow.Parent);
            var col0Width = deckGrid.ColumnDefinitions[0].ActualWidth;
            var col0Right = deckGrid.TranslatePoint(new Point(col0Width, 0), deck)!.Value.X;

            // 播控组内 6 枚按钮必须按顺序排布且互不重叠、保持一致间距
            var transportButtons = transportRow.Children.OfType<Button>().ToList();
            Assert.Equal(6, transportButtons.Count);
            for (var i = 0; i < transportButtons.Count - 1; i++)
            {
                var curRight = transportButtons[i].TranslatePoint(new Point(transportButtons[i].Bounds.Width, 0), deck)!.Value.X;
                var nextLeft = transportButtons[i + 1].TranslatePoint(new Point(0, 0), deck)!.Value.X;
                var intraGap = nextLeft - curRight;
                Assert.True(intraGap >= 5.5,
                    $"Window {windowWidth}: intra-group gap [{i}->{i + 1}] is {intraGap:F1}px (expected >= 5.5px)");
            }

            var shuffleLeft = shuffle.TranslatePoint(new Point(0, 0), deck)!.Value.X;
            var repeatRight = repeat.TranslatePoint(new Point(repeat.Bounds.Width, 0), deck)!.Value.X;
            var favLeft = favorite.TranslatePoint(new Point(0, 0), deck)!.Value.X;
            var favRight = favorite.TranslatePoint(new Point(favorite.Bounds.Width, 0), deck)!.Value.X;
            var libraryLeft = library.TranslatePoint(new Point(0, 0), deck)!.Value.X;

            var intraRepeatFavGap = favLeft - repeatRight;
            var leftClusterGap = shuffleLeft - col0Right;
            var rightClusterGap = libraryLeft - favRight;

            Assert.True(leftClusterGap >= intraRepeatFavGap,
                $"Window {windowWidth}: Shuffle left ({shuffleLeft:F1}) vs Col0 right ({col0Right:F1}) " +
                $"gap is {leftClusterGap:F1}px, smaller than intra-group gap {intraRepeatFavGap:F1}px");
            Assert.True(rightClusterGap >= intraRepeatFavGap,
                $"Window {windowWidth}: Favorite right ({favRight:F1}) vs Library left ({libraryLeft:F1}) " +
                $"gap is {rightClusterGap:F1}px, smaller than Repeat-Favorite gap {intraRepeatFavGap:F1}px (overlap or hugging)");
        }
        finally
        {
            window?.Close();
            app.Styles.Remove(theme);
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }

    [AvaloniaFact]
    public void ShuffleButton_UsesStandardCrossingArrowGeometry()
    {
        var originalScheduler = RxApp.MainThreadScheduler;
        RxApp.MainThreadScheduler = CurrentThreadScheduler.Instance;
        var vm = ChatAreaMicButtonTests.CreateViewModel();
        Window? window = null;
        try
        {
            window = new MainWindow { DataContext = vm, Width = 760, Height = 760, IsExplicitExit = true };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var deck = window.FindDescendantOfType<PlayerDeck>()
                ?? throw new InvalidOperationException("PlayerDeck not found");
            var shuffle = deck.FindControl<Button>("ShuffleButton")
                ?? throw new InvalidOperationException("ShuffleButton not found");
            var paths = shuffle.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().ToList();

            Assert.Equal(2, paths.Count);
            foreach (var path in paths)
            {
                Assert.NotNull(path.Data);
                Assert.Equal(PenLineCap.Round, path.StrokeLineCap);
                Assert.Equal(PenLineJoin.Round, path.StrokeJoin);
                // 标准音乐播放器随机图标（2..21 × 1.5..22.5）：水平进出 + 中段平滑交叉 + 双右向箭头（>），
                // 区别于旧版 45° 直线斜叉（4..21 × 3..21，平头直角）
                var bounds = path.Data!.Bounds;
                Assert.InRange(bounds.X, 1.9, 2.1);
                Assert.InRange(bounds.Y, 1.4, 1.6);
                Assert.InRange(bounds.Width, 18.9, 19.1);
                Assert.InRange(bounds.Height, 20.9, 21.1);
            }
        }
        finally
        {
            window?.Close();
            vm.Dispose();
            RxApp.MainThreadScheduler = originalScheduler;
        }
    }
}
