using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using Torifune.ViewModels;

namespace Torifune.Desktop;

public partial class RandomTransferWindow : Window
{
    private readonly RandomTransferViewModel _viewModel;
    private Task _initialization = Task.CompletedTask;
    private Task? _closeTask;
    private bool _allowClose;

    public RandomTransferWindow()
        : this(Application.Current is App app
            ? app.Services.GetRequiredService<RandomTransferViewModel>()
            : throw new InvalidOperationException("Torifuneの初期化が必要です。"), "")
    {
    }

    public RandomTransferWindow(RandomTransferViewModel viewModel, string defaultSource)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Opened += (_, _) => _initialization = viewModel.InitializeAsync(defaultSource);
        Closing += OnClosing;
    }

    private async void BrowseSource_Click(object? sender, RoutedEventArgs e) => await BrowseAsync(source: true);
    private async void BrowseDestination_Click(object? sender, RoutedEventArgs e) => await BrowseAsync(source: false);

    private async Task BrowseAsync(bool source)
    {
        try
        {
            var current = source ? _viewModel.SourceDirectory : _viewModel.DestinationDirectory;
            var suggested = string.IsNullOrWhiteSpace(current)
                ? null : await StorageProvider.TryGetFolderFromPathAsync(current);
            var selected = (await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = source ? "転送する動画のフォルダを選択" : "転送先のSD・専用フォルダを選択",
                SuggestedStartLocation = suggested,
                AllowMultiple = false,
            })).FirstOrDefault();
            if (selected is null)
            {
                return;
            }
            var path = selected.TryGetLocalPath()
                ?? throw new InvalidOperationException("ローカルフォルダを選択してください。");
            if (source)
            {
                _viewModel.SourceDirectory = path;
            }
            else
            {
                _viewModel.DestinationDirectory = path;
            }
        }
        catch (Exception ex)
        {
            _viewModel.ShowError("フォルダの選択", ex);
        }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }
        e.Cancel = true;
        await StopAndCloseAsync();
    }

    public Task StopAndCloseAsync() => _closeTask ??= StopAndCloseCoreAsync();

    private async Task StopAndCloseCoreAsync()
    {
        await _initialization;
        await _viewModel.StopAsync();
        _allowClose = true;
        Close();
    }
}
