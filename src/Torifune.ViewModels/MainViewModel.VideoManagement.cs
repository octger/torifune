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

// ダウンロード済み動画の管理
public partial class MainViewModel
{
    [RelayCommand]
    private async Task LoadVideoManagementDirectoryAsync(string? directory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var path = directory.Trim();
        VideoManagementMessage = "動画ファイルを読み込んでいます...";
        try
        {
            var files = await Task.Run(() => _videoManagement.ScanDirectory(path), ct);
            VideoManagementDirectory = path;
            ManagedVideos.Clear();
            foreach (var file in files)
            {
                ManagedVideos.Add(new ManagedVideoItemViewModel(file));
            }

            HasManagedVideos = ManagedVideos.Count > 0;
            VideoManagementMessage = HasManagedVideos
                ? $"{ManagedVideos.Count} 件の動画を読み込みました。"
                : "指定フォルダに対応する動画ファイルはありません。";
        }
        catch (OperationCanceledException)
        {
            VideoManagementMessage = "フォルダの読み込みをキャンセルしました。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "動画管理フォルダの読み込みに失敗");
            VideoManagementMessage = $"フォルダの読み込みに失敗しました: {ex.Message}";
            ShowToast("動画管理フォルダの読み込みに失敗しました。", true);
        }
    }

    /// <summary>区間編集で保存したクリップを、元動画が一覧にある場合だけ名前順で追加する。</summary>
    public bool AddClipToManagedVideos(string sourcePath, string clipPath)
    {
        if (!ManagedVideos.Any(video => PathsEqual(video.FilePath, sourcePath)) ||
            ManagedVideos.Any(video => PathsEqual(video.FilePath, clipPath)))
        {
            return false;
        }

        var clip = new ManagedVideoItemViewModel(
            new ManagedVideoFile(clipPath, Path.GetFileName(clipPath), new FileInfo(clipPath).Length));
        // Keep the same name order as the folder scan.
        var index = ManagedVideos.TakeWhile(video =>
            StringComparer.OrdinalIgnoreCase.Compare(video.FileName, clip.FileName) < 0).Count();
        ManagedVideos.Insert(index, clip);
        VideoManagementMessage = $"{clip.FileName} を追加しました（{ManagedVideos.Count} 件）。";
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanProcessManagedVideos), IncludeCancelCommand = true)]
    private async Task ProcessManagedVideosAsync(CancellationToken ct)
    {
        IsProcessingManagedVideos = true;
        foreach (var item in ManagedVideos)
        {
            item.Reset();
        }

        VideoManagementMessage = $"再変換を開始します: 0/{ManagedVideos.Count}";
        var byPath = ManagedVideos.ToDictionary(
            item => item.FilePath,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var progress = new Progress<VideoManagementProgress>(value =>
        {
            if (byPath.TryGetValue(value.FilePath, out var item))
            {
                item.Update(value.State, value.Message);
            }
            VideoManagementMessage =
                $"再変換中: {value.CompletedCount}/{value.TotalCount} - {Path.GetFileName(value.FilePath)}";
        });

        try
        {
            var result = await _videoManagement.ProcessAsync(
                ManagedVideos.Select(item => item.FilePath).ToArray(),
                new VideoManagementProcessingOptions(
                    NormalizeManagedVideos,
                    UpscaleManagedVideosToFhd,
                    DefaultTargetLoudnessLufs,
                    DefaultTargetLoudnessRange,
                    DefaultTargetTruePeakDb,
                    SelectedVideoManagementOutputMode!.Mode,
                    IsManagedVideoSeparateOutput ? VideoManagementOutputDirectory : null,
                    ExcludeExtraMediaStreamsForManagedVideos),
                progress,
                ct);
            VideoManagementMessage =
                $"再変換完了: 成功 {result.SucceededCount} 件 / 失敗 {result.FailedCount} 件";
            ShowToast(VideoManagementMessage, result.FailedCount > 0);
        }
        catch (OperationCanceledException)
        {
            VideoManagementMessage = "動画の再変換をキャンセルしました。元ファイルは保持されています。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "動画管理の一括再変換に失敗");
            VideoManagementMessage = $"再変換に失敗しました: {ex.Message}";
            ShowToast("動画管理の再変換に失敗しました。", true);
        }
        finally
        {
            IsProcessingManagedVideos = false;
        }
    }

    [RelayCommand]
    private void SetVideoManagementOutputDirectory(string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
        {
            VideoManagementOutputDirectory = Path.GetFullPath(directory);
            if (!string.IsNullOrWhiteSpace(VideoManagementDirectory) &&
                PathsEqual(VideoManagementDirectory, VideoManagementOutputDirectory))
            {
                VideoManagementMessage = "原本を保持するには、動画フォルダとは異なる出力先を指定してください。";
            }
        }
    }
}
