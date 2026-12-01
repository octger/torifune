using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Services.Transfer;
using Torifune.Desktop;
using Torifune.ViewModels;

namespace Torifune.Core.Tests;

[Collection("Torifune desktop")]
public sealed class RandomTransferWindowTests(DesktopTestApplication app)
{
    [DesktopFact]
    public Task 独立ウィンドウのバインディングと転送操作が動作する() => app.RunAsync(RunWindowAsync);

    [DesktopFact]
    public Task メインウィンドウを一度閉じるとランダム転送ウィンドウも閉じる() => app.RunAsync(async () =>
    {
        await using var environment = new TransferTestEnvironment();
        var vm = new RandomTransferViewModel(environment.Service, new TransferSettingsStore(environment),
            NullLogger<RandomTransferViewModel>.Instance);
        var transfer = new RandomTransferWindow(vm, environment.Source);
        var main = new MainWindow();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        main.Closed += (_, _) => closed.TrySetResult();
        try
        {
            main.Show();
            main.ShowRandomTransferWindow(transfer);
            Assert.True(transfer.IsVisible);
            main.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(transfer.IsVisible);
        }
        finally
        {
            await transfer.StopAndCloseAsync();
            main.Close();
        }
    });

    private static async Task RunWindowAsync()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("sample - Artist [1234567890].mp4");
        var vm = new RandomTransferViewModel(environment.Service, new TransferSettingsStore(environment),
            NullLogger<RandomTransferViewModel>.Instance);
        var window = new RandomTransferWindow(vm, environment.Source);
        try
        {
            window.Show();
            Assert.True(window.IsVisible);
            Assert.Contains("ランダムSD転送", window.Title);
            Assert.Equal(environment.Source, window.FindControl<TextBox>("SourceDirectoryInput")!.Text);
            var destination = window.FindControl<TextBox>("DestinationDirectoryInput")!;
            destination.Text = environment.Destination;
            Assert.Equal(environment.Destination, vm.DestinationDirectory);
            var start = window.FindControl<Button>("StartTransferButton")!;
            Assert.False(start.IsEffectivelyEnabled);
            await vm.CreatePreviewCommand.ExecuteAsync(null);
            Assert.Single(window.FindControl<ListBox>("TransferEntriesList")!.Items);
            Assert.True(start.IsEffectivelyEnabled);

            var snapshotPath = Environment.GetEnvironmentVariable("TORIFUNE_UI_SMOKE_SNAPSHOT");
            if (!string.IsNullOrWhiteSpace(snapshotPath))
            {
                window.UpdateLayout();
                using var bitmap = new RenderTargetBitmap(new PixelSize((int)window.Bounds.Width, (int)window.Bounds.Height));
                bitmap.Render(window);
                bitmap.Save(snapshotPath, new PngBitmapEncoderOptions());
            }
            await vm.StartTransferCommand.ExecuteAsync(null);
            Assert.False(start.IsEffectivelyEnabled);
            Assert.True(File.Exists(Path.Combine(environment.Destination, "sample - Artist.mp4")));
            window.Close();
            await window.StopAndCloseAsync();
            Assert.False(window.IsVisible);
        }
        finally
        {
            await window.StopAndCloseAsync();
            Assert.False(window.IsVisible);
        }
    }
}

public sealed class DesktopFactAttribute : FactAttribute
{
    public DesktopFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("TORIFUNE_TEST_DESKTOP") != "1")
        {
            Skip = "Windowsのデスクトップ検証にはTORIFUNE_TEST_DESKTOP=1を指定してください。";
        }
    }
}
