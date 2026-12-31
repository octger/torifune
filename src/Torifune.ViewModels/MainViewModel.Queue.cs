using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Torifune.Core.Models;
using Torifune.Core.Services.Normalization;
using Torifune.Core.Services.Preview;
using Torifune.Core.Services.Queue;
using Torifune.Core.Services.Settings;
using Torifune.Core.Services.Tools;
using Torifune.Core.Services.VideoManagement;
using Torifune.Core.Services.Ytdlp;

namespace Torifune.ViewModels;

// キューへの追加と一覧表示
public partial class MainViewModel
{
    [RelayCommand(CanExecute = nameof(CanImportFilesFromOutputDirectory))]
    private async Task ImportFilesFromOutputDirectoryAsync()
    {
        IsImportingCompletedFiles = true;
        var directory = ResolveOutputDirectory();
        QueueMessage = $"保存先を走査しています: {directory}";
        try
        {
            var options = new DownloadOptions
            {
                Url = new Uri(directory).AbsoluteUri,
                OutputDirectory = directory,
                OutputTemplate = ResolveOutputTemplate(),
                NormalizeAudio = true,
                UpscaleToFhd = true,
                TargetLoudnessLufs = DefaultTargetLoudnessLufs,
                TargetTruePeakDb = DefaultTargetTruePeakDb,
                TargetLoudnessRange = DefaultTargetLoudnessRange,
                NormalizationMode = AudioNormalizationMode.LightReNormalize,
            };
            var importedCount = await _queue.ImportCompletedFilesAsync(directory, options);
            QueueMessage = importedCount > 0
                ? $"保存先から {importedCount} 件を取り込みました"
                : "保存先に未登録のメディアはありませんでした";
            ShowToast(QueueMessage, false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存先からのメディア取り込みに失敗");
            QueueMessage = $"保存先からの取り込みに失敗しました: {ex.Message}";
            ShowToast("保存先からの取り込みに失敗しました。", true);
        }
        finally
        {
            IsImportingCompletedFiles = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanReprocessCompletedVideos))]
    private async Task ReprocessCompletedVideosAsync()
    {
        IsReprocessingCompletedVideos = true;
        QueueMessage = "完了済み動画を再処理しています...";
        try
        {
            var processedCount = await _queue.ReprocessCompletedVideosAsync(
                ExcludeExtraMediaStreamsForCompletedReprocess);
            QueueMessage = processedCount > 0
                ? $"完了済み動画 {processedCount} 件を再処理しました"
                : "再処理できる完了済み動画はありませんでした";
            ShowToast(QueueMessage, false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "完了済み動画の一括再処理に失敗");
            QueueMessage = $"一括再処理に失敗しました: {ex.Message}";
            ShowToast("完了済み動画の一括再処理に失敗しました。", true);
        }
        finally
        {
            IsReprocessingCompletedVideos = false;
        }
    }

    /// <summary>単一動画をキューへ追加する。</summary>
    [RelayCommand(CanExecute = nameof(CanAddToQueue), IncludeCancelCommand = true)]
    private async Task AddToQueueAsync(CancellationToken ct)
    {
        var url = UrlInput.Trim();
        IsAddingToQueue = true;
        QueueMessage = "URL を解析しています...";

        try
        {
            var info = await ResolveMediaInfoAsync(url, ct);
            if (info.IsPlaylist)
            {
                UpdatePlaylistEntries(info);
                QueueMessage = "プレイリストが検出されました。下の一覧から項目を選んで追加してください。";
                return;
            }

            UpdateFormatOptions(info.Formats);
            if (!TryResolveClipRange(out var startSeconds, out var endSeconds, out var timeError))
            {
                QueueMessage = timeError;
                ShowToast(timeError, true);
                return;
            }

            var options = BuildDownloadOptions(
                url,
                SelectedFormatMode,
                SelectedVideoFormatOption?.FormatId,
                SelectedAudioFormatOption?.FormatId,
                NormalizeAudioForCurrent,
                UpscaleToFhdForCurrent,
                ExcludeExtraMediaStreamsForCurrent,
                startSeconds,
                endSeconds,
                info.Duration);
            await _queue.EnqueueAsync(info.Title ?? url, options, ct);
            QueueMessage = "キューに追加しました";
            ShowToast("キューに追加しました。", false);
            UrlInput = "";
            StartTimeText = "00:00:00";
            EndTimeText = "";
        }
        catch (OperationCanceledException)
        {
            QueueMessage = "URL解析をキャンセルしました";
            ShowToast("キュー追加をキャンセルしました。", false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "キューへの追加に失敗");
            QueueMessage = $"エラー: {ex.Message}";
            ShowToast("キューへの追加に失敗しました。", true);
        }
        finally
        {
            IsAddingToQueue = false;
        }
    }

    private DownloadOptions BuildDownloadOptions(
        string url,
        FormatModeOption? mode,
        string? selectedVideoFormatId,
        string? selectedAudioFormatId,
        bool? normalizeOverride,
        bool upscaleToFhd,
        bool excludeExtraMediaStreams,
        int? startSeconds,
        int? endSeconds,
        TimeSpan? mediaDuration)
    {
        var key = mode?.Key ?? FormatModeAvcAac;
        var normalize = normalizeOverride ?? DefaultNormalizeAudio;
        var outputDirectory = ResolveOutputDirectory();
        var outputTemplate = ResolveOutputTemplate();
        var (effectiveStart, effectiveEnd) = NormalizeDownloadSectionRange(startSeconds, endSeconds, mediaDuration);

        return key switch
        {
            FormatModeBest => new DownloadOptions
            {
                Url = url,
                OutputDirectory = outputDirectory,
                OutputTemplate = outputTemplate,
                FormatSort = null,
                RemuxTo = null,
                MergeOutputFormat = null,
                StartTimeSeconds = effectiveStart,
                EndTimeSeconds = effectiveEnd,
                NormalizeAudio = normalize,
                UpscaleToFhd = upscaleToFhd,
                ExcludeExtraMediaStreams = excludeExtraMediaStreams,
                TargetLoudnessLufs = DefaultTargetLoudnessLufs,
                TargetTruePeakDb = DefaultTargetTruePeakDb,
                TargetLoudnessRange = DefaultTargetLoudnessRange,
                NormalizeStartTimeSeconds = startSeconds,
                NormalizeEndTimeSeconds = endSeconds,
                NormalizationMode = DefaultNormalizationMode,
            },
            FormatModeAudioOnly => new DownloadOptions
            {
                Url = url,
                OutputDirectory = outputDirectory,
                OutputTemplate = outputTemplate,
                AudioOnly = true,
                AudioFormat = "m4a",
                FormatSort = null,
                RemuxTo = null,
                MergeOutputFormat = null,
                StartTimeSeconds = effectiveStart,
                EndTimeSeconds = effectiveEnd,
                NormalizeAudio = normalize,
                UpscaleToFhd = false,
                ExcludeExtraMediaStreams = false,
                TargetLoudnessLufs = DefaultTargetLoudnessLufs,
                TargetTruePeakDb = DefaultTargetTruePeakDb,
                TargetLoudnessRange = DefaultTargetLoudnessRange,
                NormalizeStartTimeSeconds = startSeconds,
                NormalizeEndTimeSeconds = endSeconds,
                NormalizationMode = DefaultNormalizationMode,
            },
            FormatModeSelect => new DownloadOptions
            {
                Url = url,
                OutputDirectory = outputDirectory,
                OutputTemplate = outputTemplate,
                FormatString = BuildSelectedFormatString(selectedVideoFormatId, selectedAudioFormatId),
                FormatSort = null,
                RemuxTo = null,
                MergeOutputFormat = null,
                StartTimeSeconds = effectiveStart,
                EndTimeSeconds = effectiveEnd,
                NormalizeAudio = normalize,
                UpscaleToFhd = upscaleToFhd,
                ExcludeExtraMediaStreams = excludeExtraMediaStreams,
                TargetLoudnessLufs = DefaultTargetLoudnessLufs,
                TargetTruePeakDb = DefaultTargetTruePeakDb,
                TargetLoudnessRange = DefaultTargetLoudnessRange,
                NormalizeStartTimeSeconds = startSeconds,
                NormalizeEndTimeSeconds = endSeconds,
                NormalizationMode = DefaultNormalizationMode,
            },
            _ => new DownloadOptions
            {
                Url = url,
                OutputDirectory = outputDirectory,
                OutputTemplate = outputTemplate,
                StartTimeSeconds = effectiveStart,
                EndTimeSeconds = effectiveEnd,
                NormalizeAudio = normalize,
                UpscaleToFhd = upscaleToFhd,
                ExcludeExtraMediaStreams = excludeExtraMediaStreams,
                TargetLoudnessLufs = DefaultTargetLoudnessLufs,
                TargetTruePeakDb = DefaultTargetTruePeakDb,
                TargetLoudnessRange = DefaultTargetLoudnessRange,
                NormalizeStartTimeSeconds = startSeconds,
                NormalizeEndTimeSeconds = endSeconds,
                NormalizationMode = DefaultNormalizationMode,
            },
        };
    }

    private static (int? Start, int? End) NormalizeDownloadSectionRange(
        int? startSeconds,
        int? endSeconds,
        TimeSpan? mediaDuration)
    {
        // 解析すると終了欄に動画の長さが入る。末尾まで取得するなら終了は未指定と同じ。
        if (mediaDuration is { TotalSeconds: > 0 } duration && endSeconds >= duration.TotalSeconds)
        {
            endSeconds = null;
        }

        // 0秒開始かつ終了未指定は全体ダウンロードとみなし、区間指定を付けない。
        if ((startSeconds ?? 0) <= 0 && endSeconds is null)
        {
            return (null, null);
        }

        return (startSeconds, endSeconds);
    }

    private void OnQueueItemsChanged(object? sender, IReadOnlyList<DownloadQueueItem> items)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => ApplyQueueSnapshot(items), null);
            return;
        }

        ApplyQueueSnapshot(items);
    }

    private void ApplyQueueSnapshot(IReadOnlyList<DownloadQueueItem> items)
    {
        var byId = QueueItems.ToDictionary(item => item.Id);
        foreach (var item in items)
        {
            if (byId.Remove(item.Id, out var existing))
            {
                existing.Update(item);
            }
            else
            {
                QueueItems.Add(new DownloadQueueItemViewModel(_queue, item));
            }
        }

        foreach (var removed in byId.Values)
        {
            QueueItems.Remove(removed);
        }

        HasQueueItems = QueueItems.Count > 0;
        RebuildQueueBuckets();
        UpdateQueueSummary();
    }

    private void RebuildQueueBuckets()
    {
        var active = QueueItems
            .Where(item => item.Snapshot.Status != DownloadQueueStatus.Completed)
            .ToArray();
        var completed = QueueItems
            .Where(item => item.Snapshot.Status == DownloadQueueStatus.Completed)
            .OrderByDescending(item => item.Snapshot.CompletedAt ?? DateTimeOffset.MinValue)
            .ToArray();

        ReplaceQueueItems(ActiveQueueItems, active);
        ReplaceQueueItems(CompletedQueueItems, completed);

        HasActiveQueueItems = ActiveQueueItems.Count > 0;
        HasCompletedQueueItems = CompletedQueueItems.Count > 0;
    }

    private static void ReplaceQueueItems(
        ObservableCollection<DownloadQueueItemViewModel> target,
        IReadOnlyList<DownloadQueueItemViewModel> source)
    {
        // 進捗のたびに呼ばれる。作り直すと選択とスクロール位置が失われるため、差分だけを反映する。
        var remaining = source.ToHashSet();
        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!remaining.Contains(target[index]))
            {
                target.RemoveAt(index);
            }
        }

        for (var index = 0; index < source.Count; index++)
        {
            if (index < target.Count && ReferenceEquals(target[index], source[index]))
            {
                continue;
            }

            var current = target.IndexOf(source[index]);
            if (current >= 0)
            {
                target.Move(current, index);
            }
            else
            {
                target.Insert(index, source[index]);
            }
        }
    }

    private void UpdateQueueSummary()
    {
        var items = QueueItems.Select(vm => vm.Snapshot).ToArray();
        var active = items.Count(item => item.Status is
            DownloadQueueStatus.Running or DownloadQueueStatus.PostProcessing or DownloadQueueStatus.Normalizing or DownloadQueueStatus.Upscaling);
        var waiting = items.Count(item => item.Status == DownloadQueueStatus.Queued);
        HasRunningQueueItems = active > 0;

        QueueSummary = items.Length == 0
            ? "キューは空です"
            : $"実行中 {active}/{_queue.MaxConcurrentDownloads}  待機 {waiting}  合計 {items.Length}";
    }

    public void RefreshQueueLiveIndicators()
    {
        foreach (var item in ActiveQueueItems)
        {
            item.RefreshLiveIndicators();
        }
    }
}
