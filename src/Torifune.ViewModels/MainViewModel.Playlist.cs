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

// プレイリストの選択と項目別設定
public partial class MainViewModel
{
    /// <summary>プレイリストの選択項目を順次キューへ追加する。</summary>
    [RelayCommand(CanExecute = nameof(CanAddSelectedPlaylistToQueue), IncludeCancelCommand = true)]
    private async Task AddSelectedPlaylistToQueueAsync(CancellationToken ct)
    {
        IsAddingPlaylistToQueue = true;
        try
        {
            var selected = PlaylistEntries.Where(entry => entry.IsSelected).ToArray();
            var invalid = selected
                .Where(entry => entry.SelectedFormatMode.Key == FormatModeSelect &&
                                (string.IsNullOrWhiteSpace(entry.SelectedVideoFormatId) ||
                                 string.IsNullOrWhiteSpace(entry.SelectedAudioFormatId)))
                .Select(entry => entry.Title)
                .Take(3)
                .ToArray();
            if (invalid.Length > 0)
            {
                QueueMessage = $"一覧選択モードの設定が不足しています: {string.Join(" / ", invalid)}";
                ShowToast("一覧選択の設定が不足しています。", true);
                return;
            }

            foreach (var entry in selected)
            {
                ct.ThrowIfCancellationRequested();
                if (!TryResolveClipRange(out var startSeconds, out var endSeconds, out var timeError))
                {
                    QueueMessage = timeError;
                    ShowToast(timeError, true);
                    return;
                }

                var options = BuildDownloadOptions(
                    entry.Url,
                    entry.SelectedFormatMode,
                    entry.SelectedVideoFormatId,
                    entry.SelectedAudioFormatId,
                    entry.UseNormalizeOverride ? entry.NormalizeAudioOverride : NormalizeAudioForCurrent,
                    UpscaleToFhdForCurrent,
                    ExcludeExtraMediaStreamsForCurrent,
                    startSeconds,
                    endSeconds,
                    entry.Duration);
                await _queue.EnqueueAsync(entry.Title, options, ct);
            }

            QueueMessage = $"プレイリストから {selected.Length} 件をキューに追加しました";
            ShowToast($"{selected.Length}件をキューに追加しました。", false);
        }
        catch (OperationCanceledException)
        {
            QueueMessage = "プレイリスト追加をキャンセルしました";
            ShowToast("プレイリスト追加をキャンセルしました。", false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "プレイリスト項目の追加に失敗");
            QueueMessage = $"エラー: {ex.Message}";
            ShowToast("プレイリスト項目の追加に失敗しました。", true);
        }
        finally
        {
            IsAddingPlaylistToQueue = false;
        }
    }

    [RelayCommand]
    private void SelectAllPlaylistEntries()
    {
        foreach (var entry in PlaylistEntries)
        {
            entry.IsSelected = true;
        }
        UpdatePlaylistSelectionCount();
    }

    [RelayCommand]
    private void ClearPlaylistSelection()
    {
        foreach (var entry in PlaylistEntries)
        {
            entry.IsSelected = false;
        }
        UpdatePlaylistSelectionCount();
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task OpenPlaylistEntryDetailAsync(PlaylistEntrySelectionViewModel? entry, CancellationToken ct)
    {
        if (entry is null)
        {
            return;
        }

        EditingPlaylistEntry = entry;
        IsLoadingPlaylistEntryDetail = true;
        PlaylistDetailMessage = "フォーマット候補を取得しています...";
        PlaylistDetailVideoFormats.Clear();
        PlaylistDetailAudioFormats.Clear();
        SelectedPlaylistDetailVideoFormatOption = null;
        SelectedPlaylistDetailAudioFormatOption = null;
        UsePlaylistDetailNormalizeOverride = entry.UseNormalizeOverride;
        PlaylistDetailNormalizeAudioOverride = entry.NormalizeAudioOverride;

        try
        {
            var info = await ResolvePlaylistEntryInfoAsync(entry.Url, ct);
            UpdatePlaylistDetailFormatOptions(info.Formats, entry.SelectedVideoFormatId, entry.SelectedAudioFormatId);
            UsePlaylistDetailNormalizeOverride = entry.UseNormalizeOverride;
            PlaylistDetailNormalizeAudioOverride = entry.NormalizeAudioOverride;

            if (SelectedPlaylistDetailVideoFormatOption is null || SelectedPlaylistDetailAudioFormatOption is null)
            {
                PlaylistDetailMessage = "候補を取得できませんでした。別の項目を選択してください。";
            }
            else
            {
                PlaylistDetailMessage = "映像IDと音声IDを選択して適用してください。";
            }
        }
        catch (OperationCanceledException)
        {
            PlaylistDetailMessage = "候補取得をキャンセルしました。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "プレイリスト項目のフォーマット取得に失敗");
            PlaylistDetailMessage = $"候補取得に失敗しました: {ex.Message}";
        }
        finally
        {
            IsLoadingPlaylistEntryDetail = false;
        }
    }

    [RelayCommand]
    private void ClosePlaylistEntryDetail()
    {
        EditingPlaylistEntry = null;
        PlaylistDetailMessage = "";
        PlaylistDetailVideoFormats.Clear();
        PlaylistDetailAudioFormats.Clear();
        SelectedPlaylistDetailVideoFormatOption = null;
        SelectedPlaylistDetailAudioFormatOption = null;
        UsePlaylistDetailNormalizeOverride = false;
        PlaylistDetailNormalizeAudioOverride = false;
    }

    [RelayCommand(CanExecute = nameof(CanApplyPlaylistEntryDetail))]
    private void ApplyPlaylistEntryDetail()
    {
        if (EditingPlaylistEntry is null ||
            SelectedPlaylistDetailVideoFormatOption is null ||
            SelectedPlaylistDetailAudioFormatOption is null)
        {
            return;
        }

        EditingPlaylistEntry.SelectedFormatMode = FormatModes.First(mode => mode.Key == FormatModeSelect);
        EditingPlaylistEntry.SelectedVideoFormatId = SelectedPlaylistDetailVideoFormatOption.FormatId;
        EditingPlaylistEntry.SelectedAudioFormatId = SelectedPlaylistDetailAudioFormatOption.FormatId;
        EditingPlaylistEntry.UseNormalizeOverride = UsePlaylistDetailNormalizeOverride;
        EditingPlaylistEntry.NormalizeAudioOverride = PlaylistDetailNormalizeAudioOverride;
        PlaylistDetailMessage = "この項目に一覧選択設定を適用しました。";
    }

    [RelayCommand(CanExecute = nameof(CanApplyPlaylistEntryDetailToSimilar))]
    private void ApplyPlaylistEntryDetailToSimilar()
    {
        if (EditingPlaylistEntry is null ||
            SelectedPlaylistDetailVideoFormatOption is null ||
            SelectedPlaylistDetailAudioFormatOption is null)
        {
            return;
        }

        var targetModeKey = EditingPlaylistEntry.SelectedFormatMode.Key;
        var targets = PlaylistEntries
            .Where(entry => entry.SelectedFormatMode.Key == targetModeKey)
            .ToArray();

        foreach (var entry in targets)
        {
            entry.SelectedFormatMode = FormatModes.First(mode => mode.Key == FormatModeSelect);
            entry.SelectedVideoFormatId = SelectedPlaylistDetailVideoFormatOption.FormatId;
            entry.SelectedAudioFormatId = SelectedPlaylistDetailAudioFormatOption.FormatId;
            entry.UseNormalizeOverride = UsePlaylistDetailNormalizeOverride;
            entry.NormalizeAudioOverride = PlaylistDetailNormalizeAudioOverride;
        }

        PlaylistDetailMessage = $"{targets.Length} 件へ一括適用しました。";
        ShowToast($"{targets.Length}件へ一括適用しました。", false);
    }

    private async Task<MediaInfo> ResolvePlaylistEntryInfoAsync(string url, CancellationToken ct)
    {
        if (_playlistInfoCache.TryGetValue(url, out var cached))
        {
            return cached;
        }

        var info = await _ytdlp.FetchMediaInfoAsync(url, ct);
        if (info.IsPlaylist)
        {
            throw new InvalidOperationException("プレイリスト項目の詳細が取得できませんでした。");
        }

        _playlistInfoCache[url] = info;
        return info;
    }

    private void UpdatePlaylistDetailFormatOptions(
        IReadOnlyList<FormatInfo> formats,
        string? selectedVideoFormatId,
        string? selectedAudioFormatId)
    {
        PlaylistDetailVideoFormats.Clear();
        PlaylistDetailAudioFormats.Clear();

        FillFormatCollections(formats, PlaylistDetailVideoFormats, PlaylistDetailAudioFormats);

        SelectedPlaylistDetailVideoFormatOption = selectedVideoFormatId is not null
            ? PlaylistDetailVideoFormats.FirstOrDefault(option => option.FormatId == selectedVideoFormatId)
            : PlaylistDetailVideoFormats.FirstOrDefault();
        SelectedPlaylistDetailAudioFormatOption = selectedAudioFormatId is not null
            ? PlaylistDetailAudioFormats.FirstOrDefault(option => option.FormatId == selectedAudioFormatId)
            : PlaylistDetailAudioFormats.FirstOrDefault();
    }

    private void UpdatePlaylistEntries(MediaInfo info)
    {
        ClearPlaylistEntries();

        IsPlaylistDetected = true;
        PlaylistTitle = info.Title ?? "プレイリスト";

        var defaultMode = SelectedFormatMode?.Key == FormatModeSelect
            ? FormatModes[0]
            : (SelectedFormatMode ?? FormatModes[0]);

        foreach (var entry in info.Entries)
        {
            var url = entry.Url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                continue;
            }

            var vm = new PlaylistEntrySelectionViewModel(
                url,
                entry.Title ?? url,
                entry.Duration,
                true,
                FormatModes,
                defaultMode);

            vm.PropertyChanged += OnPlaylistEntryPropertyChanged;
            PlaylistEntries.Add(vm);
        }

        OnPropertyChanged(nameof(HasPlaylistEntries));
        UpdatePlaylistSelectionCount();
    }

    private void ClearPlaylistEntries()
    {
        foreach (var entry in PlaylistEntries)
        {
            entry.PropertyChanged -= OnPlaylistEntryPropertyChanged;
        }

        PlaylistEntries.Clear();
        IsPlaylistDetected = false;
        PlaylistTitle = "";
        SelectedPlaylistCount = 0;
        ClosePlaylistEntryDetail();
        _playlistInfoCache.Clear();

        OnPropertyChanged(nameof(HasPlaylistEntries));
    }

    private void OnPlaylistEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaylistEntrySelectionViewModel.IsSelected))
        {
            UpdatePlaylistSelectionCount();
            return;
        }

        if (e.PropertyName is nameof(PlaylistEntrySelectionViewModel.SelectedFormatMode) or
            nameof(PlaylistEntrySelectionViewModel.SelectedVideoFormatId) or
            nameof(PlaylistEntrySelectionViewModel.SelectedAudioFormatId))
        {
            AddSelectedPlaylistToQueueCommand.NotifyCanExecuteChanged();
        }
    }

    private void UpdatePlaylistSelectionCount()
    {
        SelectedPlaylistCount = PlaylistEntries.Count(entry => entry.IsSelected);
    }
}
