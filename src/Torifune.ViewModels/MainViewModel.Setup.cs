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

// 起動処理と外部ツールの導入
public partial class MainViewModel
{
    [RelayCommand]
    private async Task InitializeAsync(CancellationToken ct)
    {
        try
        {
            IsSettingUp = true;
            SetupMessage = "外部ツールを確認しています...";
            var statuses = await RefreshStatusAsync(ct);
            if (AreRequiredToolsInstalled(statuses))
            {
                await CompleteInitializationAsync(ct);
                if (IsDenoMissing && !_settings.SkipDenoPrompt)
                {
                    ShowDependencyConsent(statuses);
                }
                return;
            }

            ShowDependencyConsent(statuses);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ツールのセットアップに失敗");
            SetupMessage = $"セットアップに失敗しました: {ex.Message}";
        }
        finally
        {
            IsSettingUp = false;
        }
    }

    private static bool AreRequiredToolsInstalled(IReadOnlyList<ToolStatus> statuses) =>
        statuses.All(status => status.IsInstalled || status.Kind == ToolKind.Deno);

    private void ShowDependencyConsent(IReadOnlyList<ToolStatus> statuses)
    {
        MissingDependenciesText = string.Join("、", statuses
            .Where(status => !status.IsInstalled)
            .Select(status => status.Kind switch
            {
                ToolKind.Ytdlp => "yt-dlp",
                ToolKind.Ffmpeg => "FFmpeg / FFprobe",
                _ => "Deno",
            }));
        IsDenoOnlyConsent = AreRequiredToolsInstalled(statuses);
        DependencyConsentMessage = "";
        HasAcceptedDependencyTerms = false;
        IsDependencyConsentRequired = true;
        SetupMessage = "";
    }

    private bool CanShowDenoSetup() => IsDenoMissing && !IsDependencyConsentRequired;

    [RelayCommand(CanExecute = nameof(CanShowDenoSetup))]
    private void ShowDenoSetup()
    {
        // 動画の表示領域は常に最前面へ描画され、確認画面を隠してしまう。
        PreviewVideoPath = null;
        ShowDependencyConsent([new ToolStatus(ToolKind.Deno, false, null, null)]);
    }

    private bool CanAcceptDependencyDownload() =>
        IsDependencyConsentRequired && HasAcceptedDependencyTerms && !IsSettingUp;

    [RelayCommand(CanExecute = nameof(CanAcceptDependencyDownload), IncludeCancelCommand = true)]
    private async Task AcceptDependencyDownloadAsync(CancellationToken ct)
    {
        try
        {
            IsDependencyConsentRequired = false;
            IsSettingUp = true;
            SetupMessage = "依存ツールをダウンロードしています...";
            SetupProgress = 0;

            var progress = new Progress<ToolProgress>(p =>
            {
                var toolName = p.Kind switch
                {
                    ToolKind.Ytdlp => "yt-dlp",
                    ToolKind.Ffmpeg => "FFmpeg",
                    _ => "Deno",
                };
                SetupMessage = $"{toolName}: {p.Phase}" + (p.Percent is { } pc ? $" ({pc:F0}%)" : "");
                SetupProgress = p.Percent ?? 0;
            });

            await _toolManager.DownloadMissingToolsAsync(
                ToolDownloadConsent.GrantedNow(), progress, ct);
            var statuses = await RefreshStatusAsync(ct);
            if (statuses.Any(status => !status.IsInstalled))
            {
                throw new InvalidOperationException("必要な依存ツールをすべて導入できませんでした。");
            }

            if (!IsReady)
            {
                await CompleteInitializationAsync(ct);
            }
            SetupMessage = "";
        }
        catch (OperationCanceledException)
        {
            await ReturnToDependencyConsentAsync("ダウンロードを中止しました。");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "依存ツールのダウンロードに失敗");
            await ReturnToDependencyConsentAsync($"ダウンロードに失敗しました: {ex.Message}");
        }
        finally
        {
            IsSettingUp = false;
        }
    }

    /// <summary>取得に失敗しても必須ツールが揃っていれば起動を終え、Deno だけを確認し直す。</summary>
    private async Task ReturnToDependencyConsentAsync(string message)
    {
        try
        {
            var statuses = await RefreshStatusAsync(CancellationToken.None);
            if (AreRequiredToolsInstalled(statuses) && !IsReady)
            {
                await CompleteInitializationAsync(CancellationToken.None);
            }
            ShowDependencyConsent(statuses);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "依存ツールの状態確認に失敗");
            IsDependencyConsentRequired = true;
        }
        DependencyConsentMessage = message;
    }

    [RelayCommand]
    private async Task DeclineDependencyDownloadAsync()
    {
        HasAcceptedDependencyTerms = false;
        if (IsDenoOnlyConsent)
        {
            IsDependencyConsentRequired = false;
            _settings = _settings with { SkipDenoPrompt = true };
            try
            {
                await _settingsStore.SaveAsync(_settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Deno の確認設定を保存できません");
            }
            ShowToast("Denoは「コンテキスト」の「Deno導入」からいつでも導入できます。", false);
            return;
        }

        DependencyConsentMessage =
            "同意されなかったためダウンロード機能は利用できません。後から同意して続行できます。";
    }

    [RelayCommand]
    private async Task UpdateYtdlpAsync(CancellationToken ct)
    {
        try
        {
            IsSettingUp = true;
            var progress = new Progress<ToolProgress>(p =>
                SetupMessage = $"yt-dlp: {p.Phase}" + (p.Percent is { } pc ? $" ({pc:F0}%)" : ""));

            var updated = await _toolManager.UpdateYtdlpAsync(progress, ct);
            SetupMessage = updated ? "yt-dlp を更新しました" : "yt-dlp は最新です";
            await RefreshStatusAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "yt-dlp の更新に失敗");
            SetupMessage = $"更新に失敗しました: {ex.Message}";
        }
        finally
        {
            IsSettingUp = false;
        }
    }

    private async Task CompleteInitializationAsync(CancellationToken ct)
    {
        IsDependencyConsentRequired = false;
        SetupMessage = "";

        _settings = await _settingsStore.LoadAsync(ct);
        var configuredOutputDirectory = _settings.DefaultOutputDirectory?.Trim();
        if (!string.IsNullOrWhiteSpace(configuredOutputDirectory) &&
            !Directory.Exists(configuredOutputDirectory))
        {
            var fallbackDirectory = EnsureFallbackOutputDirectory();
            _logger.LogWarning(
                "保存済みの保存先が存在しないため既定値へ戻します: {ConfiguredPath} -> {FallbackPath}",
                configuredOutputDirectory,
                fallbackDirectory);
            _settings = _settings with { DefaultOutputDirectory = fallbackDirectory };
            await _settingsStore.SaveAsync(_settings, ct);
            SettingsMessage = "保存済みの保存先が見つからないため、既定のDownloadsフォルダへ戻しました。";
        }
        ApplySettingsToViewModel(_settings);
        _queue.MaxConcurrentDownloads = _settings.MaxConcurrentDownloads;

        // 保存済みのキューを読み込む前に項目を追加できると、読み込みで失われる。
        await _queue.LoadAsync(ct);
        IsReady = true;
        UpdateQueueSummary();
    }

    private async Task<IReadOnlyList<ToolStatus>> RefreshStatusAsync(CancellationToken ct)
    {
        var statuses = await _toolManager.GetStatusAsync(ct);
        foreach (var s in statuses)
        {
            var text = s.IsInstalled ? (s.Version ?? "導入済み") : "未導入";
            switch (s.Kind)
            {
                case ToolKind.Ytdlp:
                    YtdlpStatus = text;
                    break;
                case ToolKind.Ffmpeg:
                    FfmpegStatus = text;
                    break;
                case ToolKind.Deno:
                    DenoStatus = text;
                    IsDenoMissing = !s.IsInstalled;
                    break;
            }
        }
        return statuses;
    }
}
