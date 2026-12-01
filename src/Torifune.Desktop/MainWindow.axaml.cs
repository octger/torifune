using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using LibVLCSharp.Shared;
using Microsoft.Extensions.DependencyInjection;
using Torifune.Core.Services.PostProcessing;
using Torifune.Desktop.Diagnostics;
using Torifune.ViewModels;

namespace Torifune.Desktop;

public partial class MainWindow : Window
{
    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _mediaPlayer;
    private readonly DispatcherTimer _positionTimer;
    private MainViewModel? _currentVm;
    private bool _isPreviewViewAttached;
    private string? _pendingPreviewPath;
    private bool _isSeekBarDragging;
    private bool _isUpdatingSeekBarFromPlayback;
    private bool _pausePreviewWhenReady;
    private DateTimeOffset _lastQueueIndicatorRefreshAt = DateTimeOffset.MinValue;
    private readonly DebugConsoleLogStore? _debugLogStore;
    private DebugConsoleWindow? _debugConsoleWindow;
    private RandomTransferWindow? _randomTransferWindow;
    private bool _closingPendingWork;
    private readonly Size _designMinSize;
    private Screens? _screens;

    public MainWindow()
    {
        InitializeComponent();
        _designMinSize = new Size(MinWidth, MinHeight);

        LibVLCSharp.Shared.Core.Initialize();
        _libVlc = new LibVLC("--quiet");
        _mediaPlayer = new MediaPlayer(_libVlc);
        _mediaPlayer.Volume = 0;
        ClipEditor.Vlc = _libVlc;

        if (Application.Current is App app)
        {
            _debugLogStore = app.Services.GetService(typeof(DebugConsoleLogStore)) as DebugConsoleLogStore;
            ClipEditor.EditorFactory = path =>
            {
                var editor = new ClipEditorViewModel(app.Services.GetRequiredService<VideoClipService>(), path);
                editor.Exported += (_, clip) => (DataContext as MainViewModel)?.AddClipToManagedVideos(path, clip);
                return editor;
            };
        }

        PreviewVideoView.AttachedToVisualTree += (_, _) =>
        {
            _isPreviewViewAttached = true;
            PreviewVideoView.MediaPlayer = _mediaPlayer;

            if (!string.IsNullOrWhiteSpace(_pendingPreviewPath))
            {
                var path = _pendingPreviewPath;
                _pendingPreviewPath = null;
                OpenPreviewVideo(path);
            }
        };
        PreviewVideoView.DetachedFromVisualTree += (_, _) =>
        {
            _isPreviewViewAttached = false;
            PreviewVideoView.MediaPlayer = null;
        };

        _positionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _positionTimer.Tick += (_, _) => SyncPreviewPlaybackState();
        _positionTimer.Start();

        DataContextChanged += OnDataContextChanged;
        Closing += async (_, e) =>
        {
            if (_randomTransferWindow is null && !ClipEditor.IsExporting)
            {
                return;
            }
            e.Cancel = true;
            if (_closingPendingWork)
            {
                return;
            }
            _closingPendingWork = true;
            await ClipEditor.CancelExportAsync();
            if (_randomTransferWindow is { } transferWindow)
            {
                await transferWindow.StopAndCloseAsync();
                _randomTransferWindow = null;
            }
            Close();
        };

        // ウィンドウ表示後にツールのセットアップを開始する
        Opened += (_, _) =>
        {
            ApplyDisplayBounds();
            _screens = Screens;
            _screens.Changed += OnScreensChanged;

            if (DataContext is MainViewModel vm)
            {
                vm.InitializeCommand.Execute(null);
            }
        };
        ScalingChanged += (_, _) => ApplyDisplayBounds();
        Resized += (_, e) =>
        {
            // Leave manual resizing alone; only correct growth caused by tab or content changes.
            if (e.Reason != WindowResizeReason.User)
            {
                KeepBottomInWorkingArea();
            }
        };

        Closed += (_, _) =>
        {
            if (_screens is not null)
            {
                _screens.Changed -= OnScreensChanged;
                _screens = null;
            }
            if (_debugConsoleWindow is { } debugWindow)
            {
                debugWindow.Close();
                _debugConsoleWindow = null;
            }

            _positionTimer.Stop();
            ClipEditor.ReleasePlayer();
            _mediaPlayer.Dispose();
            _libVlc.Dispose();
        };
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_currentVm is not null)
        {
            _currentVm.PropertyChanged -= OnViewModelPropertyChanged;
            _currentVm = null;
        }

        if (DataContext is not MainViewModel vm)
        {
            ClipEditor.VideoSearch = null;
            return;
        }

        _currentVm = vm;
        _currentVm.PropertyChanged += OnViewModelPropertyChanged;
        ClipEditor.VideoSearch = vm.ClipVideoSearch;
        ClipEditor.IsVisible = !vm.IsProcessingManagedVideos;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainViewModel vm)
        {
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.IsProcessingManagedVideos))
        {
            ClipEditor.IsVisible = !vm.IsProcessingManagedVideos;
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.PreviewVideoPath))
        {
            OpenPreviewVideo(vm.PreviewVideoPath);
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.PreviewSeekRequestId))
        {
            SeekPreview(vm.PreviewSeekTargetSeconds);
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.PreviewTogglePlaybackRequestId))
        {
            TogglePreviewPlayback();
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.PreviewPlaybackVolumePercent))
        {
            _mediaPlayer.Volume = Math.Clamp(vm.PreviewPlaybackVolumePercent, 0, 100);
        }
    }

    private void OpenPreviewVideo(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path))
        {
            _pendingPreviewPath = null;
            _mediaPlayer.Stop();
            return;
        }

        if (!_isPreviewViewAttached)
        {
            _pendingPreviewPath = path;
            return;
        }

        if (!ReferenceEquals(PreviewVideoView.MediaPlayer, _mediaPlayer))
        {
            PreviewVideoView.MediaPlayer = _mediaPlayer;
        }

        _pausePreviewWhenReady = true;
        using var media = new Media(_libVlc, new Uri(path));
        _mediaPlayer.Play(media);
    }

    private void SeekPreview(double seconds)
    {
        if (_mediaPlayer.Media is null)
        {
            return;
        }

        var targetMs = Math.Max(0, (long)(seconds * 1000));
        _mediaPlayer.Time = targetMs;
    }

    private void SyncPreviewPlaybackState()
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastQueueIndicatorRefreshAt >= TimeSpan.FromSeconds(1))
        {
            vm.RefreshQueueLiveIndicators();
            _lastQueueIndicatorRefreshAt = now;
        }

        vm.IsPreviewPlaying = _mediaPlayer.IsPlaying;
        if (!_isSeekBarDragging)
        {
            _isUpdatingSeekBarFromPlayback = true;
            vm.PreviewCurrentPositionSeconds = _mediaPlayer.Time > 0 ? _mediaPlayer.Time / 1000.0 : 0;
            _isUpdatingSeekBarFromPlayback = false;
        }

        if (_pausePreviewWhenReady && _mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
            _pausePreviewWhenReady = false;
            vm.IsPreviewPlaying = false;
        }

        var lengthMs = _mediaPlayer.Length;
        if (lengthMs > 0)
        {
            vm.PreviewDurationSeconds = lengthMs / 1000.0;
        }
    }

    private void PreviewSeekBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _isSeekBarDragging = true;
    }

    private void PreviewSeekBar_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _isSeekBarDragging = false;

        if (sender is Slider slider)
        {
            SeekPreview(slider.Value);
        }
    }

    private void PreviewSeekBar_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isSeekBarDragging = false;
    }

    private void PreviewSeekBar_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingSeekBarFromPlayback)
        {
            return;
        }

        SeekPreview(e.NewValue);
    }

    private void TogglePreviewPlayback()
    {
        if (_mediaPlayer.Media is null)
        {
            return;
        }

        if (_mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
        }
        else
        {
            _mediaPlayer.SetPause(false);
            _mediaPlayer.Play();
        }
    }

    private void PreviewVideoOverlay_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            TogglePreviewPlayback();
            e.Handled = true;
        }
    }

    private void PreviewHistogramBeforeHost_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        vm.PreviewHistogramBeforeDisplayWidth = Math.Max(120, e.NewSize.Width);
    }

    private void OnScreensChanged(object? sender, EventArgs e) => ApplyDisplayBounds();

    private void ApplyDisplayBounds()
    {
        var screen = Screens.ScreenFromVisual(this);
        if (screen is null)
        {
            return;
        }

        var limits = WindowPlacement.FitClientSize(_designMinSize, screen.WorkingArea, screen.Scaling, GetFrameExtent());
        MinWidth = limits.MinWidth;
        MinHeight = limits.MinHeight;
        MaxWidth = limits.MaxWidth;
        MaxHeight = limits.MaxHeight;

        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);

        ApplyQueueListBounds(screen.WorkingArea.Height / screen.Scaling);
        KeepBottomInWorkingArea();
    }

    private Size GetFrameExtent() => FrameSize is { } frame
        ? new Size(Math.Max(0, frame.Width - ClientSize.Width), Math.Max(0, frame.Height - ClientSize.Height))
        : default;

    private void KeepBottomInWorkingArea()
    {
        if (WindowState != WindowState.Normal || FrameSize is not { } frame ||
            Screens.ScreenFromVisual(this) is not { } screen)
        {
            return;
        }

        var bounds = new PixelRect(Position, PixelSize.FromSize(frame, DesktopScaling));
        var position = WindowPlacement.KeepBottomInside(bounds, screen.WorkingArea);
        if (position != Position)
        {
            Position = position;
        }
    }

    private void ApplyQueueListBounds(double workingAreaHeight)
    {
        var listMaxHeight = Math.Clamp(workingAreaHeight * 0.42, 220, 520);
        ActiveQueueList.MaxHeight = listMaxHeight;
        CompletedQueueList.MaxHeight = listMaxHeight;
        ManagedVideoList.MaxHeight = listMaxHeight;
    }

    private async void BrowseOutputDirectory_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var start = string.IsNullOrWhiteSpace(vm.DefaultOutputDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : vm.DefaultOutputDirectory;
        var suggested = await StorageProvider.TryGetFolderFromPathAsync(start);

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "保存先フォルダを選択",
            SuggestedStartLocation = suggested,
            AllowMultiple = false,
        });

        var selected = folders.FirstOrDefault();
        if (selected is null)
        {
            return;
        }

        await vm.SetOutputDirectoryCommand.ExecuteAsync(selected.Path.LocalPath);
    }

    private async void BrowseVideoManagementDirectory_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var start = string.IsNullOrWhiteSpace(vm.VideoManagementDirectory)
            ? vm.DefaultOutputDirectory
            : vm.VideoManagementDirectory;
        var suggested = string.IsNullOrWhiteSpace(start)
            ? null
            : await StorageProvider.TryGetFolderFromPathAsync(start);
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "動画管理フォルダを選択",
            SuggestedStartLocation = suggested,
            AllowMultiple = false,
        });

        var selected = folders.FirstOrDefault();
        if (selected is not null)
        {
            await vm.LoadVideoManagementDirectoryCommand.ExecuteAsync(selected.Path.LocalPath);
        }
    }

    private async void BrowseVideoManagementOutputDirectory_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var start = string.IsNullOrWhiteSpace(vm.VideoManagementOutputDirectory)
            ? vm.VideoManagementDirectory
            : vm.VideoManagementOutputDirectory;
        var suggested = string.IsNullOrWhiteSpace(start)
            ? null
            : await StorageProvider.TryGetFolderFromPathAsync(start);
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "変換後ファイルの出力先を選択",
            SuggestedStartLocation = suggested,
            AllowMultiple = false,
        });

        var selected = folders.FirstOrDefault();
        if (selected is not null)
        {
            vm.SetVideoManagementOutputDirectoryCommand.Execute(selected.Path.LocalPath);
        }
    }

    private async void OutputDirectoryTextBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            await vm.SetOutputDirectoryCommand.ExecuteAsync(vm.DefaultOutputDirectory);
        }
    }

    private void EditCompletedClip_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadQueueItemViewModel item } && item.Snapshot.OutputPath is { } path)
        {
            QueueTabs.SelectedItem = ClipEditorTab;
            ClipEditor.Open(path);
        }
    }

    private void QueueTabs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // SelectionChanged also bubbles from the queue lists inside the tabs.
        if (ReferenceEquals(e.Source, QueueTabs) && ReferenceEquals(QueueTabs.SelectedItem, ClipEditorTab) &&
            _mediaPlayer.IsPlaying)
        {
            _mediaPlayer.SetPause(true);
        }
    }

    private void OpenRandomTransfer_Click(object? sender, RoutedEventArgs e)
    {
        if (_randomTransferWindow is null && Application.Current is App app)
        {
            var source = (DataContext as MainViewModel)?.DefaultOutputDirectory ?? "";
            ShowRandomTransferWindow(new RandomTransferWindow(
                app.Services.GetRequiredService<RandomTransferViewModel>(), source));
        }
        _randomTransferWindow?.Activate();
    }

    internal void ShowRandomTransferWindow(RandomTransferWindow window)
    {
        _randomTransferWindow = window;
        window.Closed += (_, _) => _randomTransferWindow = null;
        window.Show(this);
    }

    private void OpenDebugConsole_Click(object? sender, RoutedEventArgs e)
    {
        if (_debugLogStore is null)
        {
            return;
        }

        if (_debugConsoleWindow is null)
        {
            _debugConsoleWindow = new DebugConsoleWindow(_debugLogStore);
            _debugConsoleWindow.Closed += (_, _) => _debugConsoleWindow = null;
        }

        if (!_debugConsoleWindow.IsVisible)
        {
            _debugConsoleWindow.Show(this);
        }
        _debugConsoleWindow.Activate();
    }
}
