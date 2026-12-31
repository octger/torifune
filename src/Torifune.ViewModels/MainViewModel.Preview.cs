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

// プレビューの取得・再生・音量表示
public partial class MainViewModel
{
    [RelayCommand(CanExecute = nameof(CanGenerateSnapshot))]
    private async Task GenerateSnapshotAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(UrlInput))
        {
            SelectionTimeMessage = "先に URL を入力してください。";
            ShowToast("先に URL を入力してください。", true);
            return;
        }

        await PreparePreviewForCurrentRangeAsync(UrlInput.Trim(), ct, reportProgress: true);
    }

    private async Task PreparePreviewForCurrentRangeAsync(string url, CancellationToken ct, bool reportProgress)
    {
        if (!TryResolveClipRange(out var startSeconds, out var endSeconds, out var error))
        {
            SelectionTimeMessage = error;
            ShowToast(error, true);
            return;
        }

        IsGeneratingSnapshot = true;
        HasPreviewGenerationError = false;
        SelectionTimeMessage = "確認用動画を準備しています...";
        IsPreviewSourceDownloading = false;
        PreviewSourceProgressPercent = null;
        PreviewSourceProgressText = "";
        PreviewSourceEtaText = "";
        PreviewSourceSpeedText = "";

        try
        {
            var sourcePath = await EnsurePreviewSourceVideoAsync(url, ct, reportProgress: reportProgress);
            PreviewVideoPath = sourcePath;
            var previewDurationSeconds = await _previewSourceService.ProbeDurationSecondsAsync(sourcePath, ct);
            PreviewDurationSeconds = previewDurationSeconds ?? 0;

            var rawStartSeconds = startSeconds ?? 0;
            var rawEndSeconds = endSeconds ?? rawStartSeconds;
            PreviewSegmentStartSeconds = ClampFrameOffset(rawStartSeconds, previewDurationSeconds);
            PreviewSegmentEndSeconds = ClampFrameOffset(rawEndSeconds, previewDurationSeconds);
            RequestPreviewSeek(PreviewSegmentStartSeconds);

            PreviewNormalizationProgressText = "動画全体の正規化前後を解析しています...";
            await EnsurePreviewHistogramAsync(url, sourcePath, null, null, ct);

            SelectionTimeMessage = "動画プレビューを準備しました。先頭フレームで停止表示しています。音量ヒストグラムは全体表示済みです。開始/終了を変更した場合は反映ボタンで再解析してください。";
        }
        catch (OperationCanceledException)
        {
            SelectionTimeMessage = "プレビュー生成をキャンセルしました。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "プレビュー生成に失敗");
            HasPreviewGenerationError = true;
            SelectionTimeMessage = $"プレビュー生成に失敗しました: {ex.Message}";
            ShowToast("プレビュー生成に失敗しました。Retry で再実行できます。", true);
        }
        finally
        {
            IsGeneratingSnapshot = false;
            IsPreviewSourceDownloading = false;
            PreviewSourceProgressPercent = null;
            PreviewSourceEtaText = "";
            PreviewSourceSpeedText = "";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetryPreview), IncludeCancelCommand = true)]
    private async Task RetryPreviewAsync(CancellationToken ct)
    {
        await GenerateSnapshotAsync(ct);
    }

    [RelayCommand(CanExecute = nameof(CanRefreshPreviewNormalization), IncludeCancelCommand = true)]
    private async Task RefreshPreviewNormalizationAsync(CancellationToken ct)
    {
        if (!TryResolveClipRange(out var startSeconds, out var endSeconds, out var error))
        {
            SelectionTimeMessage = error;
            ShowToast(error, true);
            return;
        }

        if (string.IsNullOrWhiteSpace(UrlInput))
        {
            SelectionTimeMessage = "先に URL を入力してください。";
            ShowToast("先に URL を入力してください。", true);
            return;
        }

        var url = UrlInput.Trim();
        try
        {
            var sourcePath = await EnsurePreviewSourceVideoAsync(url, ct, reportProgress: true);
            UpdatePreviewSegmentBounds(startSeconds, endSeconds);
            PreviewNormalizationProgressText = "選択範囲の正規化結果を再計算しています...";
            await EnsurePreviewHistogramAsync(url, sourcePath, startSeconds, endSeconds, ct);
            SelectionTimeMessage = "現在の開始/終了時刻に合わせて正規化前後表示を更新しました。";
        }
        catch (OperationCanceledException)
        {
            SelectionTimeMessage = "正規化前後表示の更新をキャンセルしました。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "正規化前後表示の更新に失敗");
            SelectionTimeMessage = $"正規化前後表示の更新に失敗しました: {ex.Message}";
            ShowToast("正規化前後表示の更新に失敗しました。", true);
        }
        finally
        {
            IsPreviewSourceDownloading = false;
        }
    }

    [RelayCommand]
    private void TogglePreviewMute()
    {
        IsPreviewMuted = !IsPreviewMuted;
        if (IsPreviewMuted)
        {
            PreviewPlaybackVolumePercent = 0;
        }
        else if (PreviewPlaybackVolumePercent == 0)
        {
            PreviewPlaybackVolumePercent = _settings.DefaultPreviewVolumePercent > 0 ? _settings.DefaultPreviewVolumePercent : 30;
        }
    }

    [RelayCommand]
    private void ClearPreviewCaches()
    {
        IsPreviewCacheBusy = true;
        try
        {
            // 再生中のファイルは削除できないため、先にプレビューを閉じる。
            PreviewVideoPath = null;
            PreviewHistogramBeforeImagePath = null;
            PreviewHistogramAfterImagePath = null;
            var previewCacheRoot = Path.Combine(Path.GetTempPath(), "torifune-preview-cache");
            var histogramCacheRoot = Path.Combine(Path.GetTempPath(), "torifune-preview-hist-cache");
            if (Directory.Exists(previewCacheRoot))
            {
                Directory.Delete(previewCacheRoot, recursive: true);
            }

            if (Directory.Exists(histogramCacheRoot))
            {
                Directory.Delete(histogramCacheRoot, recursive: true);
            }

            _previewSourceUrl = null;
            _previewSourceVideoPath = null;
            _previewSourceFormatString = null;
            _previewHistogramCacheKey = null;
            SettingsMessage = "プレビュー/正規化表示キャッシュを削除しました。";
            ShowToast("キャッシュを削除しました。", false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "プレビューキャッシュの削除に失敗");
            SettingsMessage = $"使用中のファイルがあり、キャッシュの一部を削除できませんでした: {ex.Message}";
            ShowToast("キャッシュの一部を削除できませんでした。", true);
        }
        finally
        {
            IsPreviewCacheBusy = false;
        }
    }

    [RelayCommand]
    private void SeekPreviewToStart() => RequestPreviewSeek(PreviewSegmentStartSeconds);

    [RelayCommand]
    private void SeekPreviewToEnd() => RequestPreviewSeek(PreviewSegmentEndSeconds);

    [RelayCommand]
    private void SeekPreviewBackward() => RequestPreviewSeek(Math.Max(0, PreviewCurrentPositionSeconds - 3));

    [RelayCommand]
    private void SeekPreviewForward() => RequestPreviewSeek(PreviewCurrentPositionSeconds + 3);

    [RelayCommand]
    private void TogglePreviewPlayback() => PreviewTogglePlaybackRequestId++;

    [RelayCommand]
    private void SetStartTimeFromPreviewPosition()
    {
        StartTimeText = FormatClock(PreviewCurrentPositionSeconds);
        SelectionTimeMessage = "現在の再生位置を開始時刻に反映しました。";
    }

    [RelayCommand]
    private void SetEndTimeFromPreviewPosition()
    {
        EndTimeText = FormatClock(PreviewCurrentPositionSeconds);
        SelectionTimeMessage = "現在の再生位置を終了時刻に反映しました。";
    }

    private void RequestPreviewSeek(double seconds)
    {
        PreviewSeekTargetSeconds = Math.Max(0, seconds);
        PreviewSeekRequestId++;
    }

    private async Task EnsurePreviewHistogramAsync(string url, string sourcePath, int? startSeconds, int? endSeconds, CancellationToken parentCt)
    {
        try
        {
            IsPreviewHistogramGenerating = true;
            PreviewHistogramMessage = "音量ヒストグラムを生成しています...";
            PreviewHistogramLufsDiffLabel = "";
            PreviewHistogramTpDiffLabel = "";
            PreviewHistogramLraDiffLabel = "";
            PreviewHistogramLufsDiffColor = "#9AA7B2";
            PreviewHistogramTpDiffColor = "#9AA7B2";
            PreviewHistogramLraDiffColor = "#9AA7B2";

            var result = await _previewAnalysisService.AnalyzeAsync(
                new PreviewAnalysisRequest(
                    url,
                    sourcePath,
                    startSeconds,
                    endSeconds,
                    DefaultTargetLoudnessLufs,
                    DefaultTargetTruePeakDb,
                    DefaultTargetLoudnessRange),
                parentCt);
            var metrics = result.Metrics;

            _previewHistogramCacheKey = result.CacheKey;
            PreviewHistogramBeforeImagePath = result.BeforeImagePath;
            PreviewHistogramAfterImagePath = result.AfterImagePath;
            PreviewHistogramBeforeMetricsLabel = BuildHistogramMetricsLabel(metrics.InputIntegratedLufs, metrics.InputTruePeakDbtp, metrics.InputLraLu);
            PreviewHistogramAfterMetricsLabel = BuildHistogramMetricsLabel(metrics.OutputIntegratedLufs, metrics.OutputTruePeakDbtp, metrics.OutputLraLu);
            PreviewHistogramLufsDiffLabel = BuildMetricDiffLabel("LUFS", metrics.InputIntegratedLufs, metrics.OutputIntegratedLufs, "");
            PreviewHistogramTpDiffLabel = BuildMetricDiffLabel("TP", metrics.InputTruePeakDbtp, metrics.OutputTruePeakDbtp, " dBTP");
            PreviewHistogramLraDiffLabel = BuildMetricDiffLabel("LRA", metrics.InputLraLu, metrics.OutputLraLu, " LU");
            PreviewHistogramLufsDiffColor = BuildMetricDiffColor(metrics.InputIntegratedLufs, metrics.OutputIntegratedLufs, DefaultTargetLoudnessLufs);
            PreviewHistogramTpDiffColor = BuildMetricDiffColor(metrics.InputTruePeakDbtp, metrics.OutputTruePeakDbtp, DefaultTargetTruePeakDb);
            PreviewHistogramLraDiffColor = BuildMetricDiffColor(metrics.InputLraLu, metrics.OutputLraLu, DefaultTargetLoudnessRange);
            PreviewHistogramAppliedRangeText = $"表示中範囲: {FormatClock(startSeconds ?? 0)} - {FormatClock(endSeconds ?? (int)Math.Max(startSeconds ?? 0, PreviewDurationSeconds > 0 ? PreviewDurationSeconds : 0))}";
            IsPreviewNormalizationStale = false;
            PreviewNormalizationProgressText = "";
            PreviewHistogramMessage = "音量ヒストグラム（正規化前/後）を表示しています。";
        }
        catch (OperationCanceledException)
        {
            PreviewHistogramMessage = "音量ヒストグラム生成をキャンセルしました。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "音量ヒストグラム生成に失敗");
            PreviewHistogramMessage = $"音量ヒストグラムの生成に失敗しました: {ex.Message}";
            PreviewHistogramBeforeMetricsLabel = "";
            PreviewHistogramAfterMetricsLabel = "";
            PreviewHistogramLufsDiffLabel = "";
            PreviewHistogramTpDiffLabel = "";
            PreviewHistogramLraDiffLabel = "";
            PreviewHistogramLufsDiffColor = "#9AA7B2";
            PreviewHistogramTpDiffColor = "#9AA7B2";
            PreviewHistogramLraDiffColor = "#9AA7B2";
            PreviewHistogramAppliedRangeText = "";
            PreviewNormalizationProgressText = "";
        }
        finally
        {
            IsPreviewHistogramGenerating = false;
        }
    }

    private static string BuildHistogramMetricsLabel(double lufs, double tp, double lra) =>
        $"LUFS: {lufs:F1} / TP: {tp:F1} dBTP / LRA: {lra:F1} LU";

    private static string BuildMetricDiffLabel(string metricName, double before, double after, string unit)
    {
        var delta = after - before;
        return $"{metricName}: {before:F1} -> {after:F1}{unit} (Δ {delta:+0.0;-0.0;0.0})";
    }

    private static string BuildMetricDiffColor(double before, double after, double target)
    {
        var beforeDistance = Math.Abs(before - target);
        var afterDistance = Math.Abs(after - target);
        var epsilon = 0.05;

        if (afterDistance + epsilon < beforeDistance)
        {
            return "#1FA768";
        }

        if (afterDistance > beforeDistance + epsilon)
        {
            return "#D45B5B";
        }

        return "#9AA7B2";
    }

    private async Task<string> EnsurePreviewSourceVideoAsync(string url, CancellationToken ct, bool reportProgress)
    {
        var formatString = BuildPreviewFormatString();
        if (string.Equals(_previewSourceUrl, url, StringComparison.Ordinal) &&
            string.Equals(_previewSourceFormatString, formatString, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(_previewSourceVideoPath) &&
            File.Exists(_previewSourceVideoPath))
        {
            if (reportProgress)
            {
                SetPreviewSourceProgress(false, null, "プレビュー用動画キャッシュを再利用しています...", null, null);
            }

            return _previewSourceVideoPath;
        }

        if (reportProgress)
        {
            SetPreviewSourceProgress(true, null, "軽量プレビュー動画をダウンロードしています...", null, null);
        }

        var progress = reportProgress
            ? new Progress<DownloadProgress>(p =>
            {
                var message = p.State switch
                {
                    DownloadState.Preparing => "軽量プレビュー動画を準備しています...",
                    DownloadState.Downloading => "軽量プレビュー動画をダウンロードしています...",
                    DownloadState.PostProcessing => "軽量プレビュー動画を処理しています...",
                    _ => "軽量プレビュー動画を準備しています..."
                };

                SetPreviewSourceProgress(true, p.Percent, message, p.Eta, p.SpeedBytesPerSec);
            })
            : null;

        var result = await _previewSourceService.EnsureSourceAsync(
            url,
            formatString,
            progress,
            ct);

        _previewSourceUrl = url;
        _previewSourceVideoPath = result.Path;
        _previewSourceFormatString = formatString;

        if (reportProgress)
        {
            var message = result.FromCache
                ? "プレビュー用動画キャッシュを再利用しています..."
                : "軽量プレビュー動画の準備が完了しました。";
            SetPreviewSourceProgress(false, result.FromCache ? null : 100, message, null, null);
        }

        return result.Path;
    }

    private void SetPreviewSourceProgress(bool isDownloading, double? percent, string message, TimeSpan? eta, double? speedBytesPerSec)
    {
        void Apply()
        {
            IsPreviewSourceDownloading = isDownloading;
            PreviewSourceProgressPercent = percent;
            PreviewSourceProgressText = message;
            PreviewSourceEtaText = eta is { } e ? $"推定残り: {FormatEta(e)}" : "";
            PreviewSourceSpeedText = speedBytesPerSec is > 0
                ? $"現在速度: {FormatSpeedWithUnit(speedBytesPerSec.Value)}"
                : "";
        }

        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => Apply(), null);
            return;
        }

        Apply();
    }

    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalHours >= 1)
        {
            return $"{(int)eta.TotalHours:D2}:{eta.Minutes:D2}:{eta.Seconds:D2}";
        }

        return $"{eta.Minutes:D2}:{eta.Seconds:D2}";
    }

    private static string FormatSpeedWithUnit(double bytesPerSec)
    {
        var kbps = bytesPerSec / 1024.0;
        if (kbps < 1024.0)
        {
            return $"{kbps:F1} KB/s";
        }

        var mbps = kbps / 1024.0;
        if (mbps < 1024.0)
        {
            return mbps >= 100.0 ? $"{mbps:F0} MB/s" : $"{mbps:F2} MB/s";
        }

        var gbps = mbps / 1024.0;
        return gbps >= 100.0 ? $"{gbps:F0} GB/s" : $"{gbps:F2} GB/s";
    }

    private string BuildPreviewFormatString() =>
        (SelectedPreviewQualityOption?.Key ?? PreviewQualityBalanced) switch
        {
            PreviewQualityFast => BuildPreviewFormatForHeight(360),
            PreviewQualityVisual => BuildPreviewFormatForHeight(720),
            _ => BuildPreviewFormatForHeight(480),
        };

    private static string BuildPreviewFormatForHeight(int height) =>
        $"bestvideo[height<={height}][vcodec^=avc1]+bestaudio[ext=m4a]/" +
        $"bestvideo[height<={height}]+bestaudio/best[height<={height}]/" +
        "bestvideo+bestaudio/best";

    private static double ClampFrameOffset(double offsetSeconds, double? durationSeconds)
    {
        var safeOffset = Math.Max(0.0, offsetSeconds);
        if (durationSeconds is null || durationSeconds <= 0)
        {
            return safeOffset;
        }

        return Math.Min(safeOffset, Math.Max(0.0, durationSeconds.Value - 0.1));
    }

    private static string FormatClock(double seconds)
    {
        if (seconds < 0)
        {
            seconds = 0;
        }

        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"00:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void UpdatePreviewSegmentBounds(int? startSeconds = null, int? endSeconds = null)
    {
        if (startSeconds is null || endSeconds is null)
        {
            if (!TryParseTimeValue(StartTimeText, out startSeconds) ||
                !TryParseTimeValue(EndTimeText, out endSeconds, allowEmpty: true))
            {
                return;
            }
        }

        var rawStartSeconds = startSeconds ?? 0;
        var rawEndSeconds = endSeconds ?? rawStartSeconds;
        PreviewSegmentStartSeconds = ClampFrameOffset(rawStartSeconds, PreviewDurationSeconds > 0 ? PreviewDurationSeconds : null);
        PreviewSegmentEndSeconds = ClampFrameOffset(rawEndSeconds, PreviewDurationSeconds > 0 ? PreviewDurationSeconds : null);
    }

    private void MarkPreviewRangeChanged()
    {
        if (HasPreviewHistogram)
        {
            PreviewHistogramMessage = "開始/終了時刻が変更されました。正規化前後の表示を更新するには反映ボタンを押してください。";
            IsPreviewNormalizationStale = true;
        }

        if (!IsGeneratingSnapshot)
        {
            SelectionTimeMessage = "開始/終了時刻を変更しました。正規化前後表示は反映ボタンを押したときだけ更新します。";
        }
    }
}
