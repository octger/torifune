using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using Torifune.ViewModels;

namespace Torifune.Desktop;

public partial class ClipEditorView : UserControl
{
    private const double MinVideoListHeight = 240;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Dictionary<string, ClipEditorViewModel> _editors = new(StringComparer.OrdinalIgnoreCase);
    private VideoListSearchViewModel? _videoSearch;
    private MediaPlayer? _player;
    private (long Time, bool Resume)? _restart;
    private bool _syncing;
    private bool _isVideoAttached;

    public ClipEditorView()
    {
        InitializeComponent();
        // Do not inherit the host window's view model; an editor is assigned per file.
        DataContext = null;
        _timer.Tick += SyncPlayer;
        Video.AttachedToVisualTree += (_, _) =>
        {
            _isVideoAttached = true;
            ResumePreview();
        };
        Video.DetachedFromVisualTree += (_, _) =>
        {
            _isVideoAttached = false;
            SuspendPreview();
        };
        // The host scrolls vertically, so the list would otherwise grow to show every file.
        EditorArea.SizeChanged += (_, e) => VideoList.MaxHeight = Math.Max(MinVideoListHeight, e.NewSize.Height);
        UpdateEditorVisibility();
    }

    internal LibVLC? Vlc { get; set; }

    internal Func<string, ClipEditorViewModel>? EditorFactory { get; set; }

    internal VideoListSearchViewModel? VideoSearch
    {
        get => _videoSearch;
        set
        {
            if (_videoSearch is not null)
            {
                _videoSearch.PropertyChanged -= OnSearchChanged;
                _videoSearch.Videos.CollectionChanged -= OnVideosChanged;
            }
            _videoSearch = value;
            if (value is not null)
            {
                value.PropertyChanged += OnSearchChanged;
                value.Videos.CollectionChanged += OnVideosChanged;
            }
            RefreshVideoList();
        }
    }

    internal bool IsExporting => Editor?.ExportCommand.IsRunning == true;

    private ClipEditorViewModel? Editor => DataContext as ClipEditorViewModel;

    internal void Open(string path)
    {
        if (Editor is { ExportCommand.IsRunning: true } current)
        {
            current.Message = "書き出し中です。完了または中止してから動画を選び直してください。";
            return;
        }
        if (!string.Equals(Editor?.SourcePath, path, StringComparison.OrdinalIgnoreCase) && EditorFactory is { } create)
        {
            // Reuse the editor so times entered for a file survive switching between list items.
            if (!_editors.TryGetValue(path, out var editor))
            {
                editor = create(path);
                _editors.Add(path, editor);
            }
            DataContext = editor;
        }
        VideoList.SelectedItem = FindVideo(path);
    }

    internal async Task CancelExportAsync()
    {
        if (Editor is { ExportCommand.ExecutionTask: { IsCompleted: false } task } vm)
        {
            vm.ExportCommand.Cancel();
            await task;
        }
    }

    internal void ReleasePlayer()
    {
        _timer.Stop();
        _restart = null;
        if (_player is null)
        {
            return;
        }
        Video.MediaPlayer = null;
        _player.Dispose();
        _player = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Hiding keeps the control attached, so release the file the same way as leaving the tab.
        if (change.Property == IsVisibleProperty)
        {
            if (IsVisible)
            {
                ResumePreview();
            }
            else
            {
                SuspendPreview();
            }
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        ReleasePlayer();
        _syncing = true;
        SeekBar.Value = 0;
        SeekBar.Maximum = 1;
        _syncing = false;
        PlaybackControls.IsEnabled = false;
        PreviewStatus.Text = "プレビューを準備しています…";
        PlayPause.Content = "再生";
        UpdateEditorVisibility();
        ResumePreview();
    }

    private void UpdateEditorVisibility()
    {
        var hasVideos = _videoSearch?.Videos.Count > 0;
        ListEmptyState.IsVisible = !hasVideos;
        SearchEmptyState.IsVisible = _videoSearch?.HasNoMatches == true;
        VideoList.IsVisible = _videoSearch?.Results.Count > 0;
        EmptyState.IsVisible = Editor is null;
        EditorPanel.IsVisible = Editor is not null;
    }

    private void VideoList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (VideoList.SelectedItem is ManagedVideoItemViewModel video &&
            !string.Equals(Editor?.SourcePath, video.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            Open(video.FilePath);
        }
    }

    private void OnVideosChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            // Loading a folder replaces the list; an export in progress keeps its editor until it finishes.
            _editors.Clear();
            if (!IsExporting)
            {
                DataContext = null;
            }
        }
        UpdateEditorVisibility();
    }

    private void OnSearchChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoListSearchViewModel.Results))
        {
            RefreshVideoList();
        }
    }

    private void RefreshVideoList()
    {
        VideoList.ItemsSource = _videoSearch?.Results;
        if (Editor is { } editor)
        {
            VideoList.SelectedItem = FindVideo(editor.SourcePath);
        }
        UpdateEditorVisibility();
    }

    private ManagedVideoItemViewModel? FindVideo(string path) =>
        _videoSearch?.Results.FirstOrDefault(video => string.Equals(video.FilePath, path, StringComparison.OrdinalIgnoreCase));

    private void ResumePreview()
    {
        if (!_isVideoAttached || !IsVisible || Editor is not { } vm || Vlc is not { } vlc)
        {
            return;
        }
        if (_player is null)
        {
            _player = new MediaPlayer(vlc);
            Video.MediaPlayer = _player;
            using var media = new Media(vlc, vm.SourcePath, FromType.FromPath);
            media.AddOption(":start-paused");
            if (!_player.Play(media))
            {
                ShowPreviewError();
                return;
            }
        }
        else
        {
            // The native window is recreated after a tab switch, so the player must be reattached.
            Video.MediaPlayer = _player;
            if (!_player.Play())
            {
                ShowPreviewError();
                return;
            }
        }
        _timer.Start();
    }

    private void SuspendPreview()
    {
        _timer.Stop();
        if (_player is not { } player)
        {
            return;
        }
        // Stop releases the file while the tab is hidden; reopening resumes paused at the same position.
        if (_restart.HasValue || player.Length > 0)
        {
            _restart = (_restart?.Time ?? (player.State == VLCState.Ended ? 0 : Math.Max(0, player.Time)), false);
        }
        player.Stop();
        Video.MediaPlayer = null;
        PlaybackControls.IsEnabled = false;
        PlayPause.Content = "再生";
    }

    private void SyncPlayer(object? sender, EventArgs e)
    {
        if (_player is not { } player)
        {
            return;
        }
        if (player.State == VLCState.Error)
        {
            ShowPreviewError();
            return;
        }
        if (player.Length <= 0)
        {
            return;
        }
        if (_restart is { } restart)
        {
            // Opening with :start-paused is asynchronous; libVLC ignores seeks before then.
            if (player.State != VLCState.Paused)
            {
                return;
            }
            _restart = null;
            player.Time = restart.Time;
            if (restart.Resume)
            {
                player.SetPause(false);
            }
        }
        _syncing = true;
        SeekBar.Maximum = player.Length / 1000d;
        SeekBar.Value = player.State == VLCState.Ended ? SeekBar.Maximum : Math.Max(0, player.Time / 1000d);
        _syncing = false;
        PlaybackControls.IsEnabled = true;
        PreviewStatus.Text = $"{ClipTimeInput.FormatClock(SeekBar.Value)} / {ClipTimeInput.FormatClock(SeekBar.Maximum)}";
        PlayPause.Content = player.IsPlaying ? "一時停止" : "再生";
    }

    private void ShowPreviewError()
    {
        _timer.Stop();
        PlaybackControls.IsEnabled = false;
        PreviewStatus.Text = "プレビューを再生できません。時刻を直接入力してください。";
    }

    private void Seek_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_syncing && _player is { } player)
        {
            if (_restart.HasValue || player.State == VLCState.Ended)
            {
                RestartAt(player, (long)(e.NewValue * 1000), resume: _restart?.Resume ?? false);
                return;
            }
            player.Time = (long)(e.NewValue * 1000);
        }
    }

    private void PlayPause_Click(object? sender, RoutedEventArgs e)
    {
        if (_player is not { } player)
        {
            return;
        }
        if (_restart is { } pending)
        {
            // Unpausing while the restarted media is still opening would skip the pending seek,
            // so only flip what happens once SyncPlayer applies it.
            _restart = (pending.Time, !pending.Resume);
            PlayPause.Content = pending.Resume ? "再生" : "一時停止";
            return;
        }
        if (player.State == VLCState.Ended)
        {
            RestartAt(player, 0, resume: true);
        }
        else
        {
            player.SetPause(player.IsPlaying);
        }
    }

    private void RestartAt(MediaPlayer player, long time, bool resume)
    {
        var opening = _restart.HasValue;
        _restart = (time, resume);
        if (!opening)
        {
            player.Stop();
            if (!player.Play())
            {
                ShowPreviewError();
            }
        }
    }

    private void MarkStart_Click(object? sender, RoutedEventArgs e) => Editor?.MarkStart(SeekBar.Value);

    private void MarkEnd_Click(object? sender, RoutedEventArgs e) => Editor?.MarkEnd(SeekBar.Value);
}
