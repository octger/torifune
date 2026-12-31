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

// 設定の読み書き
public partial class MainViewModel
{
    [RelayCommand]
    private void ToggleSettings()
    {
        IsSettingsOpen = !IsSettingsOpen;
        SettingsMessage = "";
    }

    [RelayCommand(CanExecute = nameof(CanSaveSettings), IncludeCancelCommand = true)]
    private async Task SaveSettingsAsync(CancellationToken ct)
    {
        try
        {
            var mode = DefaultFormatMode ?? FormatModes[0];
            var previewQuality = SelectedPreviewQualityOption?.Key ?? PreviewQualityBalanced;
            _settings = new AppSettings
            {
                DefaultFormatModeKey = mode.Key,
                DefaultNormalizeAudio = DefaultNormalizeAudio,
                DefaultNormalizationMode = DefaultNormalizationMode,
                DefaultUpscaleToFhd = DefaultUpscaleToFhd,
                DefaultExcludeExtraMediaStreams = DefaultExcludeExtraMediaStreams,
                DefaultTargetLoudnessLufs = DefaultTargetLoudnessLufs,
                DefaultTargetTruePeakDb = DefaultTargetTruePeakDb,
                DefaultTargetLoudnessRange = DefaultTargetLoudnessRange,
                DefaultOutputDirectory = DefaultOutputDirectory.Trim(),
                DefaultOutputTemplate = DefaultOutputTemplate.Trim(),
                MaxConcurrentDownloads = Math.Max(1, DefaultMaxConcurrentDownloads),
                DefaultPreviewVolumePercent = PreviewPlaybackVolumePercent,
                PreviewQualityModeKey = previewQuality,
                SkipDenoPrompt = _settings.SkipDenoPrompt,
            };

            await _settingsStore.SaveAsync(_settings, ct);

            SelectedFormatMode = mode;
            _queue.MaxConcurrentDownloads = _settings.MaxConcurrentDownloads;
            SettingsMessage = "設定を保存しました";
            UpdateQueueSummary();
            ShowToast("設定を保存しました。", false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "設定の保存に失敗");
            SettingsMessage = $"設定の保存に失敗しました: {ex.Message}";
            ShowToast("設定の保存に失敗しました。", true);
        }
    }

    [RelayCommand]
    private async Task SetOutputDirectoryAsync(string? directory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var path = directory.Trim();
        if (!Directory.Exists(path))
        {
            DefaultOutputDirectory = ResolvePersistedOutputDirectory();
            SettingsMessage = "指定した保存先が存在しません。既存のフォルダを指定してください。";
            ShowToast("指定した保存先が存在しません。", true);
            return;
        }

        var previousDirectory = ResolvePersistedOutputDirectory();
        try
        {
            DefaultOutputDirectory = path;
            var updatedSettings = _settings with { DefaultOutputDirectory = path };
            await _settingsStore.SaveAsync(updatedSettings, ct);
            _settings = updatedSettings;
            SettingsMessage = "保存先を保存しました。次回起動時にも使用します。";
        }
        catch (OperationCanceledException)
        {
            DefaultOutputDirectory = previousDirectory;
            SettingsMessage = "保存先の保存をキャンセルしました。";
        }
        catch (Exception ex)
        {
            DefaultOutputDirectory = previousDirectory;
            _logger.LogError(ex, "保存先設定の保存に失敗");
            SettingsMessage = $"保存先の保存に失敗しました: {ex.Message}";
            ShowToast("保存先の保存に失敗しました。", true);
        }
    }

    private void ApplySettingsToViewModel(AppSettings settings)
    {
        DefaultNormalizeAudio = settings.DefaultNormalizeAudio;
        NormalizeAudioForCurrent = settings.DefaultNormalizeAudio;
        DefaultNormalizationMode = settings.DefaultNormalizationMode;
        SelectedNormalizationMode = NormalizationModes.FirstOrDefault(option => option.Key == settings.DefaultNormalizationMode)
            ?? NormalizationModes[0];
        DefaultUpscaleToFhd = settings.DefaultUpscaleToFhd;
        UpscaleToFhdForCurrent = settings.DefaultUpscaleToFhd;
        DefaultExcludeExtraMediaStreams = settings.DefaultExcludeExtraMediaStreams;
        ExcludeExtraMediaStreamsForCurrent = settings.DefaultExcludeExtraMediaStreams;
        DefaultTargetLoudnessLufs = settings.DefaultTargetLoudnessLufs;
        DefaultTargetTruePeakDb = settings.DefaultTargetTruePeakDb;
        DefaultTargetLoudnessRange = settings.DefaultTargetLoudnessRange;
        SyncNormalizationPresetFromValues();
        DefaultMaxConcurrentDownloads = Math.Max(1, settings.MaxConcurrentDownloads);

        var mode = FormatModes.FirstOrDefault(option => option.Key == settings.DefaultFormatModeKey)
                   ?? FormatModes[0];
        DefaultFormatMode = mode;
        SelectedFormatMode = mode;

        DefaultOutputDirectory = string.IsNullOrWhiteSpace(settings.DefaultOutputDirectory)
            ? EnsureFallbackOutputDirectory()
            : settings.DefaultOutputDirectory;
        DefaultOutputTemplate = string.IsNullOrWhiteSpace(settings.DefaultOutputTemplate)
            ? "%(title)s [%(id)s].%(ext)s"
            : settings.DefaultOutputTemplate;
        PreviewPlaybackVolumePercent = settings.DefaultPreviewVolumePercent;
        IsPreviewMuted = PreviewPlaybackVolumePercent == 0;
        SelectedPreviewQualityOption = PreviewQualityOptions.FirstOrDefault(option => option.Key == settings.PreviewQualityModeKey)
            ?? PreviewQualityOptions.First(option => option.Key == PreviewQualityBalanced);
    }

    private string ResolveOutputDirectory()
    {
        var dir = string.IsNullOrWhiteSpace(DefaultOutputDirectory)
            ? FallbackOutputDirectory
            : DefaultOutputDirectory.Trim();
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string ResolveOutputTemplate() =>
        string.IsNullOrWhiteSpace(DefaultOutputTemplate)
            ? "%(title)s [%(id)s].%(ext)s"
            : DefaultOutputTemplate.Trim();

    private static bool IsNormalizationRangeValid(double value, double min, double max) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value >= min && value <= max;

    private void SyncNormalizationPresetFromValues()
    {
        if (_isApplyingNormalizationPreset)
        {
            return;
        }

        var matched = NormalizationPresets.FirstOrDefault(option =>
            option.TargetLufs is not null &&
            option.TargetTruePeakDb is not null &&
            option.TargetLra is not null &&
            Math.Abs(option.TargetLufs.Value - DefaultTargetLoudnessLufs) < 0.001 &&
            Math.Abs(option.TargetTruePeakDb.Value - DefaultTargetTruePeakDb) < 0.001 &&
            Math.Abs(option.TargetLra.Value - DefaultTargetLoudnessRange) < 0.001);

        _isApplyingNormalizationPreset = true;
        try
        {
            SelectedNormalizationPreset = matched ??
                NormalizationPresets.First(option => option.Key == "custom");
        }
        finally
        {
            _isApplyingNormalizationPreset = false;
        }
    }

    private static string FallbackOutputDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    private static string EnsureFallbackOutputDirectory()
    {
        var directory = FallbackOutputDirectory;
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static bool PathsEqual(string first, string second) =>
        string.Equals(
            Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string ResolvePersistedOutputDirectory()
    {
        var persisted = _settings.DefaultOutputDirectory?.Trim();
        return !string.IsNullOrWhiteSpace(persisted) && Directory.Exists(persisted)
            ? persisted
            : EnsureFallbackOutputDirectory();
    }
}
