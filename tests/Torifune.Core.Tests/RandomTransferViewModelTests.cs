using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Services.Transfer;
using Torifune.ViewModels;

namespace Torifune.Core.Tests;

public sealed class RandomTransferViewModelTests
{
    [Fact]
    public async Task プレビュー必須で設定変更後は再プレビューが必要になる()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        var vm = Create(environment);
        Assert.False(vm.CreatePreviewCommand.CanExecute(null));
        await vm.InitializeAsync(environment.Source);
        vm.DestinationDirectory = environment.Destination;
        Assert.True(vm.CreatePreviewCommand.CanExecute(null));
        Assert.False(vm.StartTransferCommand.CanExecute(null));
        await vm.CreatePreviewCommand.ExecuteAsync(null);
        Assert.Single(vm.Entries);
        Assert.True(vm.StartTransferCommand.CanExecute(null));
        vm.ArtistCooldownText = "2";
        Assert.Empty(vm.Entries);
        Assert.False(vm.StartTransferCommand.CanExecute(null));
        await vm.CreatePreviewCommand.ExecuteAsync(null);
        Assert.False(vm.TransferStatus.IsVisible);
        await vm.StartTransferCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(environment.Destination, "new.mp4")));
        Assert.False(vm.StartTransferCommand.CanExecute(null));
        Assert.False(vm.IsBusy);
        Assert.Contains("転送完了", vm.StatusMessage);
        Assert.True(vm.TransferStatus.IsCompleted);
        Assert.Equal((1, 1, 1d), (vm.TransferStatus.CompletedCount, vm.TransferStatus.TotalCount, vm.TransferStatus.OverallValue));
        vm.ArtistCooldownText = "1";
        Assert.False(vm.TransferStatus.IsVisible);
    }

    [Fact]
    public async Task 全消去の追加確認は毎プレビューで必要になる()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        environment.DestinationFile("old.mp4");
        var vm = Create(environment);
        await vm.InitializeAsync(environment.Source);
        vm.DestinationDirectory = environment.Destination;
        vm.ResetWhenNewFilesExist = true;
        await vm.CreatePreviewCommand.ExecuteAsync(null);
        Assert.True(vm.RequiresResetConfirmation);
        Assert.False(vm.StartTransferCommand.CanExecute(null));
        vm.ConfirmReset = true;
        Assert.True(vm.StartTransferCommand.CanExecute(null));
        await vm.CreatePreviewCommand.ExecuteAsync(null);
        Assert.False(vm.ConfirmReset);
        Assert.False(vm.StartTransferCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("invalid", "1")]
    [InlineData("", "-1")]
    [InlineData("9223372036854775808", "1")]
    public async Task 入力エラーを表示し実行不可にする(string seed, string cooldown)
    {
        await using var environment = new TransferTestEnvironment();
        var vm = Create(environment);
        await vm.InitializeAsync(environment.Source);
        vm.DestinationDirectory = environment.Destination;
        vm.SeedText = seed;
        vm.ArtistCooldownText = cooldown;
        await vm.CreatePreviewCommand.ExecuteAsync(null);
        Assert.False(vm.IsBusy);
        Assert.Contains("失敗", vm.StatusMessage);
        Assert.False(vm.StartTransferCommand.CanExecute(null));
        Assert.False(Directory.Exists(environment.Destination));
    }

    private static RandomTransferViewModel Create(TransferTestEnvironment environment) =>
        new(environment.Service, new TransferSettingsStore(environment), NullLogger<RandomTransferViewModel>.Instance);
}
