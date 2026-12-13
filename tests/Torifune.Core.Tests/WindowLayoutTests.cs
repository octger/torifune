using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Services.Transfer;
using Torifune.Desktop;
using Torifune.Desktop.Diagnostics;
using Torifune.ViewModels;

namespace Torifune.Core.Tests;

[Collection("Torifune desktop")]
public sealed class WindowLayoutTests(DesktopTestApplication app)
{
    [DesktopFact]
    public Task 各画面のGridは定義した行と列の範囲に子要素を配置する() => app.RunAsync(async () =>
    {
        await using var env = new TransferTestEnvironment();
        var transferVm = new RandomTransferViewModel(env.Service, new TransferSettingsStore(env),
            NullLogger<RandomTransferViewModel>.Instance);
        var main = new MainWindow();
        Window[] windows = [main, new RandomTransferWindow(transferVm, env.Source), new DebugConsoleWindow(new DebugConsoleLogStore())];
        try
        {
            var grids = windows.SelectMany(window => window.GetLogicalDescendants().OfType<Grid>()).ToArray();
            Assert.Contains(main.FindControl<Grid>("SettingsGrid"), grids);
            // Grid clamps out-of-range indexes to the last cell, which silently stacks controls on top of each other.
            var misplaced = grids
                .SelectMany(grid => grid.Children.Select(child => (Grid: grid, Child: child)))
                .Where(pair =>
                    Grid.GetRow(pair.Child) + Grid.GetRowSpan(pair.Child) > Math.Max(1, pair.Grid.RowDefinitions.Count) ||
                    Grid.GetColumn(pair.Child) + Grid.GetColumnSpan(pair.Child) > Math.Max(1, pair.Grid.ColumnDefinitions.Count))
                .Select(pair => $"{Describe(pair.Grid)} > {Describe(pair.Child)} (Row={Grid.GetRow(pair.Child)}, Column={Grid.GetColumn(pair.Child)})");
            Assert.Empty(misplaced);
        }
        finally
        {
            foreach (var window in windows)
            {
                window.Close();
            }
        }
    });

    [Fact]
    public void 作業領域は物理ピクセルからDIPへ換算してウィンドウの上限を決める()
    {
        // 125% scaling: 3840x2100 px is 3072x1680 DIP.
        var limits = WindowPlacement.FitClientSize(
            new Size(1080, 840), new PixelRect(0, 0, 3840, 2100), 1.25, new Size(16, 39));

        Assert.Equal(new WindowSizeLimits(1080, 840, 3032, 1617), limits);
    }

    [Fact]
    public void 最小サイズより狭い作業領域では最小サイズを画面に収める()
    {
        var limits = WindowPlacement.FitClientSize(
            new Size(1080, 840), new PixelRect(0, 0, 1366, 728), 1, new Size(16, 39));

        Assert.Equal(new WindowSizeLimits(1080, 665, 1326, 665), limits);
    }

    [Theory]
    [InlineData(439, 1888, 212)]
    [InlineData(100, 1200, 100)]
    [InlineData(-50, 1200, 0)]
    [InlineData(300, 2400, 0)]
    public void 下端が作業領域からはみ出したウィンドウだけを上へ移動する(int top, int height, int expectedTop)
    {
        var position = WindowPlacement.KeepBottomInside(
            new PixelRect(120, top, 1700, height), new PixelRect(0, 0, 3840, 2100));

        Assert.Equal(new PixelPoint(120, expectedTop), position);
    }

    private static string Describe(Control control) =>
        string.IsNullOrEmpty(control.Name) ? control.GetType().Name : $"{control.GetType().Name}#{control.Name}";
}
