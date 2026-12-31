using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Torifune.Core.Services.Transfer;

namespace Torifune.ViewModels;

public partial class RandomTransferViewModel(
    RandomTransferService service, TransferSettingsStore settings, ILogger<RandomTransferViewModel> logger) : ViewModelBase
{
    private TransferPreview? _preview;

    [ObservableProperty]
    private string _sourceDirectory = "";

    [ObservableProperty]
    private string _destinationDirectory = "";

    [ObservableProperty]
    private string _extensions = "mp4,m4v,mov";

    [ObservableProperty]
    private bool _recursive;

    [ObservableProperty]
    private bool _resetWhenNewFilesExist;

    [ObservableProperty]
    private string _seedText = "";

    [ObservableProperty]
    private string _artistCooldownText = "1";

    [ObservableProperty]
    private bool _transcode;

    [ObservableProperty]
    private string _videoProfile = "main";

    [ObservableProperty]
    private string _videoLevel = "3.1";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreatePreviewCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartTransferCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreatePreviewCommand))]
    private bool _isInitialized;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartTransferCommand))]
    private bool _confirmReset;

    [ObservableProperty]
    private bool _requiresResetConfirmation;

    [ObservableProperty]
    private bool _isPreviewing;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _statusMessage = "転送先を指定し、プレビューを作成してください。";

    [ObservableProperty]
    private string _summary = "";

    [ObservableProperty]
    private string _resetDestination = "";

    [ObservableProperty]
    private IReadOnlyList<TransferEntry> _entries = Array.Empty<TransferEntry>();

    [ObservableProperty]
    private IReadOnlyList<string> _deletionPaths = Array.Empty<string>();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenReportCommand))]
    private string _reportPath = "";

    public IReadOnlyList<string> VideoProfiles { get; } = ["baseline", "main", "high"];
    public IReadOnlyList<string> VideoLevels { get; } = ["3.1", "4.0", "4.1"];

    public TransferStatusViewModel TransferStatus { get; } = new();

    public async Task InitializeAsync(string defaultSource)
    {
        IsBusy = true;
        try
        {
            var options = await settings.LoadAsync() ?? new RandomTransferOptions
            {
                SourceDirectory = defaultSource,
            };
            SourceDirectory = options.SourceDirectory;
            DestinationDirectory = options.DestinationDirectory;
            Extensions = options.Extensions;
            Recursive = options.Recursive;
            SeedText = options.Seed?.ToString(CultureInfo.InvariantCulture) ?? "";
            ArtistCooldownText = options.ArtistCooldown.ToString(CultureInfo.InvariantCulture);
            Transcode = options.Transcode;
            VideoProfile = options.VideoProfile;
            VideoLevel = options.VideoLevel;
            ResetWhenNewFilesExist = false;
        }
        catch (Exception ex)
        {
            SourceDirectory = defaultSource;
            ShowError("転送設定の読み込み", ex);
        }
        finally
        {
            IsInitialized = true;
            IsBusy = false;
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(SourceDirectory) or nameof(DestinationDirectory) or nameof(Extensions)
            or nameof(Recursive) or nameof(ResetWhenNewFilesExist) or nameof(SeedText) or nameof(ArtistCooldownText)
            or nameof(Transcode) or nameof(VideoProfile) or nameof(VideoLevel))
        {
            InvalidatePreview();
            CreatePreviewCommand.NotifyCanExecuteChanged();
        }
    }

    private void InvalidatePreview()
    {
        _preview = null;
        Entries = Array.Empty<TransferEntry>();
        DeletionPaths = Array.Empty<string>();
        Summary = "";
        RequiresResetConfirmation = false;
        ConfirmReset = false;
        TransferStatus.Reset();
        StartTransferCommand.NotifyCanExecuteChanged();
    }

    private bool CanPreview() => IsInitialized && !IsBusy &&
        !string.IsNullOrWhiteSpace(SourceDirectory) && !string.IsNullOrWhiteSpace(DestinationDirectory);

    private bool CanTransfer() => !IsBusy && _preview is { TransferCount: > 0 } &&
        (!_preview.WillReset || ConfirmReset);

    private RandomTransferOptions ReadOptions()
    {
        long? seed = null;
        if (!string.IsNullOrWhiteSpace(SeedText))
        {
            if (!long.TryParse(SeedText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                throw new ArgumentException("シードは64bit整数、または空欄で指定してください。");
            }
            seed = value;
        }
        if (!int.TryParse(ArtistCooldownText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cooldown) ||
            cooldown is < 0 or > TransferOrdering.MaximumFiles)
        {
            throw new ArgumentException("アーティスト間隔は0～9999曲で指定してください。");
        }
        return new RandomTransferOptions
        {
            SourceDirectory = SourceDirectory.Trim(),
            DestinationDirectory = DestinationDirectory.Trim(),
            Extensions = Extensions,
            Recursive = Recursive,
            ResetWhenNewFilesExist = ResetWhenNewFilesExist,
            Seed = seed,
            ArtistCooldown = cooldown,
            Transcode = Transcode,
            VideoProfile = VideoProfile,
            VideoLevel = VideoLevel,
        };
    }

    [RelayCommand(CanExecute = nameof(CanPreview), IncludeCancelCommand = true)]
    private async Task CreatePreviewAsync(CancellationToken ct)
    {
        InvalidatePreview();
        IsBusy = true;
        IsPreviewing = true;
        ProgressPercent = 0;
        StatusMessage = "プレビューを作成しています。転送先への書き込みは行いません。";
        try
        {
            var options = ReadOptions();
            var preview = await service.PreviewAsync(options, CreateProgress(), ct);
            await settings.SaveAsync(options, ct);
            _preview = preview;
            Entries = preview.Entries;
            DeletionPaths = preview.DeletionPaths;
            RequiresResetConfirmation = preview.WillReset;
            ResetDestination = preview.Options.DestinationDirectory;
            ReportPath = service.LastReportPath ?? "";
            Summary = $"対象 {preview.Entries.Count} / 転送 {preview.TransferCount} / スキップ {preview.SkipCount}" +
                $" / seed {preview.Seed}\n" +
                $"アーティスト不明 {preview.UnknownArtistCount} / 間隔を守れない選択 {preview.ArtistFallbackCount}" +
                $" / 試行 {preview.ArtistAttempts}\n" +
                $"必要容量（変換時は概算） {preview.RequiredBytes / 1024.0 / 1024:0.0} MiB" +
                $" / 利用可能（再配置時は削除分込み） {preview.AvailableBytes / 1024.0 / 1024:0.0} MiB";
            StatusMessage = preview.TransferCount == 0 ? "新たに転送するファイルはありません。" :
                preview.WillReset ? "全消去の対象と転送先を確認してください。" : "プレビューの順序でコピーします。元ファイルは変更しません。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StatusMessage = "プレビューを中止しました。";
        }
        catch (Exception ex)
        {
            ShowError("プレビューの作成", ex);
        }
        finally
        {
            IsPreviewing = false;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanTransfer), IncludeCancelCommand = true)]
    private async Task StartTransferAsync(CancellationToken ct)
    {
        var preview = _preview ?? throw new InvalidOperationException("プレビューを作成してください。");
        IsBusy = true;
        ProgressPercent = 0;
        TransferStatus.Start(preview.TransferCount, preview.RequiredBytes, preview.Options.Transcode);
        var ticker = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var ticking = TickTransferStatusAsync(ticker);
        try
        {
            var result = await service.ExecuteAsync(preview, ConfirmReset, CreateProgress(), ct);
            ProgressPercent = 100;
            TransferStatus.Complete(result.CopiedCount + result.TranscodedCount);
            StatusMessage = $"転送完了: コピー {result.CopiedCount} / MP4変換 {result.TranscodedCount} / スキップ {result.SkippedCount}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TransferStatus.Cancel();
            StatusMessage = "転送を中止しました。完了済みのファイルは保持されます。削除済みデータは復元されません。";
        }
        catch (Exception ex)
        {
            TransferStatus.Fail();
            ShowError("転送（完了済みファイルは保持されます）", ex);
        }
        finally
        {
            ticker.Dispose();
            await ticking;
            ReportPath = service.LastReportPath ?? ReportPath;
            _preview = null;
            ConfirmReset = false;
            RequiresResetConfirmation = false;
            IsBusy = false;
        }
    }

    private IProgress<TransferProgress> CreateProgress() => new Progress<TransferProgress>(value =>
    {
        if (IsBusy)
        {
            ProgressPercent = value.Percent;
            StatusMessage = value.Message;
            TransferStatus.Report(value);
        }
    });

    private async Task TickTransferStatusAsync(PeriodicTimer ticker)
    {
        while (await ticker.WaitForNextTickAsync())
        {
            TransferStatus.Tick();
        }
    }

    private bool CanOpenReport() => File.Exists(ReportPath);

    [RelayCommand(CanExecute = nameof(CanOpenReport))]
    private void OpenReport()
    {
        try
        {
            Process.Start(new ProcessStartInfo(ReportPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError("レポートを開く処理", ex);
        }
    }

    public void ShowError(string operation, Exception exception)
    {
        logger.LogError(exception, "{Operation}に失敗", operation);
        StatusMessage = $"{operation}に失敗しました: {exception.Message}";
    }

    public async Task StopAsync()
    {
        CreatePreviewCommand.Cancel();
        StartTransferCommand.Cancel();
        if (CreatePreviewCommand.ExecutionTask is { } previewTask)
        {
            await previewTask;
        }
        if (StartTransferCommand.ExecutionTask is { } transferTask)
        {
            await transferTask;
        }
    }
}
