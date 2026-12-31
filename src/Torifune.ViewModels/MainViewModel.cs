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

/// <summary>
/// メインウィンドウの ViewModel。
/// ツールセットアップ、URL解析、プレイリスト選択、設定保存を担う。
/// </summary>
public partial class MainViewModel : ViewModelBase
{
    private const string FormatModeAvcAac = "avc-aac";
    private const string FormatModeBest = "best";
    private const string FormatModeAudioOnly = "audio-only";
    private const string FormatModeSelect = "select";
    private const string PreviewQualityFast = "fast";
    private const string PreviewQualityBalanced = "balanced";
    private const string PreviewQualityVisual = "visual";

    private readonly IToolManager _toolManager;
    private readonly IYtdlpService _ytdlp;
    private readonly IPreviewSourceService _previewSourceService;
    private readonly IPreviewAnalysisService _previewAnalysisService;
    private readonly IDownloadQueueService _queue;
    private readonly IVideoManagementService _videoManagement;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ILogger<MainViewModel> _logger;
    private readonly SynchronizationContext? _uiContext;

    private AppSettings _settings = new();
    private readonly Dictionary<string, MediaInfo> _playlistInfoCache = [];
    private string? _analyzedUrl;
    private MediaInfo? _analyzedMediaInfo;
    private int _toastVersion;
    private bool _isApplyingNormalizationPreset;
    private bool _isNormalizingTimeInput;
    private string? _previewSourceVideoPath;
    private string? _previewSourceUrl;
    private string? _previewSourceFormatString;
    private string? _previewHistogramCacheKey;

    [ObservableProperty]
    private string _ytdlpStatus = "確認中...";

    [ObservableProperty]
    private string _ffmpegStatus = "確認中...";

    [ObservableProperty]
    private string _denoStatus = "確認中...";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowDenoSetupCommand))]
    private bool _isDenoMissing;

    /// <summary>必須ツールは揃っていて、Deno だけの導入を確認しているか。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DependencyConsentIntroduction), nameof(DependencyDeclineText))]
    private bool _isDenoOnlyConsent;

    [ObservableProperty]
    private string _setupMessage = "";

    [ObservableProperty]
    private double _setupProgress;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptDependencyDownloadCommand))]
    private bool _isSettingUp;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptDependencyDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShowDenoSetupCommand))]
    private bool _isDependencyConsentRequired;

    [ObservableProperty]
    private string _missingDependenciesText = "";

    [ObservableProperty]
    private string _dependencyConsentMessage = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptDependencyDownloadCommand))]
    private bool _hasAcceptedDependencyTerms;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeUrlCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedPlaylistToQueueCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenerateSnapshotCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshPreviewNormalizationCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportFilesFromOutputDirectoryCommand))]
    private bool _isReady;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeUrlCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedPlaylistToQueueCommand))]
    [NotifyCanExecuteChangedFor(nameof(RetryPreviewCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenerateSnapshotCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshPreviewNormalizationCommand))]
    private string _urlInput = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeUrlCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedPlaylistToQueueCommand))]
    private bool _isAddingToQueue;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    [NotifyCanExecuteChangedFor(nameof(AnalyzeUrlCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedPlaylistToQueueCommand))]
    private bool _isAnalyzingUrl;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedPlaylistToQueueCommand))]
    private bool _isAddingPlaylistToQueue;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedPlaylistToQueueCommand))]
    [NotifyPropertyChangedFor(nameof(IsFormatListMode))]
    private FormatModeOption? _selectedFormatMode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    private FormatChoiceOption? _selectedVideoFormatOption;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToQueueCommand))]
    private FormatChoiceOption? _selectedAudioFormatOption;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private FormatModeOption? _defaultFormatMode;

    [ObservableProperty]
    private bool _defaultNormalizeAudio = true;

    [ObservableProperty]
    private bool _normalizeAudioForCurrent = true;

    [ObservableProperty]
    private bool _defaultUpscaleToFhd;

    [ObservableProperty]
    private bool _upscaleToFhdForCurrent;

    [ObservableProperty]
    private bool _defaultExcludeExtraMediaStreams;

    [ObservableProperty]
    private bool _excludeExtraMediaStreamsForCurrent;

    [ObservableProperty]
    private string _startTimeText = "00:00:00";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetryPreviewCommand))]
    private string _endTimeText = "";

    [ObservableProperty]
    private string _selectionTimeMessage = "開始・終了は HH:MM:SS 形式で指定できます。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetryPreviewCommand))]
    [NotifyCanExecuteChangedFor(nameof(GenerateSnapshotCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshPreviewNormalizationCommand))]
    private bool _isGeneratingSnapshot;

    [ObservableProperty]
    private bool _isPreviewSourceDownloading;

    [ObservableProperty]
    private double? _previewSourceProgressPercent;

    [ObservableProperty]
    private string _previewSourceProgressText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewSourceEta))]
    private string _previewSourceEtaText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewSourceSpeed))]
    private string _previewSourceSpeedText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewPositionText))]
    [NotifyPropertyChangedFor(nameof(PreviewHistogramPlaybackMarkerLeft))]
    private double _previewCurrentPositionSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewPositionText))]
    [NotifyPropertyChangedFor(nameof(PreviewHistogramPlaybackMarkerLeft))]
    private double _previewDurationSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewHistogramPlaybackMarkerLeft))]
    private double _previewHistogramBeforeDisplayWidth = 480;

    [ObservableProperty]
    private bool _isPreviewPrepared;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewStatusOverlay))]
    private string _previewStatusOverlayText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewVolumeButtonText))]
    private bool _isPreviewMuted = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewPlayPauseButtonText))]
    private bool _isPreviewPlaying;

    [ObservableProperty]
    private double _previewSegmentStartSeconds;

    [ObservableProperty]
    private double _previewSegmentEndSeconds;

    [ObservableProperty]
    private double _previewSeekTargetSeconds;

    [ObservableProperty]
    private int _previewSeekRequestId;

    [ObservableProperty]
    private int _previewTogglePlaybackRequestId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewVolumeDisplayText))]
    [NotifyPropertyChangedFor(nameof(PreviewVolumeButtonText))]
    private int _previewPlaybackVolumePercent;

    [ObservableProperty]
    private string? _snapshotImagePath;

    [ObservableProperty]
    private string? _snapshotPreviewPath;

    [ObservableProperty]
    private string? _startPreviewImagePath;

    [ObservableProperty]
    private string? _endPreviewImagePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewVideo))]
    private string? _previewVideoPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewHistogram))]
    private string? _previewHistogramBeforeImagePath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewHistogram))]
    private string? _previewHistogramAfterImagePath;

    [ObservableProperty]
    private bool _isPreviewHistogramGenerating;

    [ObservableProperty]
    private string _previewHistogramMessage = "";

    [ObservableProperty]
    private string _previewHistogramAppliedRangeText = "";

    [ObservableProperty]
    private bool _isPreviewNormalizationStale;

    [ObservableProperty]
    private string _previewNormalizationProgressText = "";

    [ObservableProperty]
    private string _previewHistogramBeforeMetricsLabel = "";

    [ObservableProperty]
    private string _previewHistogramAfterMetricsLabel = "";

    [ObservableProperty]
    private string _previewHistogramLufsDiffLabel = "";

    [ObservableProperty]
    private string _previewHistogramTpDiffLabel = "";

    [ObservableProperty]
    private string _previewHistogramLraDiffLabel = "";

    [ObservableProperty]
    private string _previewHistogramLufsDiffColor = "#9AA7B2";

    [ObservableProperty]
    private string _previewHistogramTpDiffColor = "#9AA7B2";

    [ObservableProperty]
    private string _previewHistogramLraDiffColor = "#9AA7B2";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetryPreviewCommand))]
    private bool _hasPreviewGenerationError;

    [ObservableProperty]
    private bool _isPreviewCacheBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private double _defaultTargetLoudnessLufs = -14.0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private double _defaultTargetTruePeakDb = -1.0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private double _defaultTargetLoudnessRange = 9.0;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private AudioNormalizationMode _defaultNormalizationMode = AudioNormalizationMode.Standard;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private NormalizationPresetOption? _selectedNormalizationPreset;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private NormalizationModeOption? _selectedNormalizationMode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private int _defaultMaxConcurrentDownloads = 3;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private string _defaultOutputDirectory = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private string _defaultOutputTemplate = "%(title)s [%(id)s].%(ext)s";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveSettingsCommand))]
    private PreviewQualityOption? _selectedPreviewQualityOption;

    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private string _settingsMessage = "";

    [ObservableProperty]
    private bool _hasAvailableVideoFormats;

    [ObservableProperty]
    private bool _hasAvailableAudioFormats;

    [ObservableProperty]
    private bool _isPlaylistDetected;

    [ObservableProperty]
    private string _playlistTitle = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedPlaylistToQueueCommand))]
    private int _selectedPlaylistCount;

    [ObservableProperty]
    private string _queueMessage = "";

    [ObservableProperty]
    private string _queueSummary = "キューは空です";

    [ObservableProperty]
    private bool _hasQueueItems;

    [ObservableProperty]
    private bool _hasActiveQueueItems;

    /// <summary>ダウンロードや後処理が実行中の項目があるか。実行中は保存先に作業途中のファイルがある。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportFilesFromOutputDirectoryCommand))]
    private bool _hasRunningQueueItems;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReprocessCompletedVideosCommand))]
    private bool _hasCompletedQueueItems;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReprocessCompletedVideosCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportFilesFromOutputDirectoryCommand))]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    private bool _isReprocessingCompletedVideos;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportFilesFromOutputDirectoryCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReprocessCompletedVideosCommand))]
    private bool _isImportingCompletedFiles;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    private string _videoManagementDirectory = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    private string _videoManagementOutputDirectory = "";

    [ObservableProperty]
    private string _videoManagementMessage = "フォルダを選択してください。";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    private bool _hasManagedVideos;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    private bool _normalizeManagedVideos = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    private bool _upscaleManagedVideosToFhd = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    private bool _excludeExtraMediaStreamsForManagedVideos;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReprocessCompletedVideosCommand))]
    private bool _excludeExtraMediaStreamsForCompletedReprocess;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReprocessCompletedVideosCommand))]
    private bool _isProcessingManagedVideos;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ProcessManagedVideosCommand))]
    [NotifyPropertyChangedFor(nameof(IsManagedVideoSeparateOutput))]
    private VideoManagementOutputModeOption? _selectedVideoManagementOutputMode;

    [ObservableProperty]
    private DownloadQueueItemViewModel? _selectedQueueItem;

    [ObservableProperty]
    private bool _isToastVisible;

    [ObservableProperty]
    private string _toastMessage = "";

    [ObservableProperty]
    private bool _isTransientBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyPlaylistEntryDetailCommand))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistDetailOpen))]
    private PlaylistEntrySelectionViewModel? _editingPlaylistEntry;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyPlaylistEntryDetailCommand))]
    private FormatChoiceOption? _selectedPlaylistDetailVideoFormatOption;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyPlaylistEntryDetailCommand))]
    private FormatChoiceOption? _selectedPlaylistDetailAudioFormatOption;

    [ObservableProperty]
    private bool _usePlaylistDetailNormalizeOverride;

    [ObservableProperty]
    private bool _playlistDetailNormalizeAudioOverride;

    [ObservableProperty]
    private bool _isLoadingPlaylistEntryDetail;

    [ObservableProperty]
    private string _playlistDetailMessage = "";

    public ObservableCollection<FormatModeOption> FormatModes { get; } =
    [
        new(FormatModeAvcAac, "推奨 (AVC/H.264 + AAC, MP4)"),
        new(FormatModeBest, "最高品質 (形式自動)"),
        new(FormatModeAudioOnly, "音声のみ (AAC)"),
        new(FormatModeSelect, "一覧選択 (映像+音声の組み合わせ)")
    ];

    public ObservableCollection<FormatChoiceOption> AvailableVideoFormats { get; } = [];
    public ObservableCollection<FormatChoiceOption> AvailableAudioFormats { get; } = [];
    public ObservableCollection<PlaylistEntrySelectionViewModel> PlaylistEntries { get; } = [];
    public ObservableCollection<DownloadQueueItemViewModel> QueueItems { get; } = [];
    public ObservableCollection<DownloadQueueItemViewModel> ActiveQueueItems { get; } = [];
    public ObservableCollection<DownloadQueueItemViewModel> CompletedQueueItems { get; } = [];
    public ObservableCollection<ManagedVideoItemViewModel> ManagedVideos { get; } = [];
    public VideoListSearchViewModel ManagedVideoSearch { get; }
    public VideoListSearchViewModel ClipVideoSearch { get; }
    public ObservableCollection<VideoManagementOutputModeOption> VideoManagementOutputModes { get; } =
    [
        new(VideoManagementOutputMode.SeparateDirectory, "別フォルダに出力（原本保持）"),
        new(VideoManagementOutputMode.OverwriteSource, "元ファイルを上書き（元に戻せません）"),
    ];
    public ObservableCollection<FormatChoiceOption> PlaylistDetailVideoFormats { get; } = [];
    public ObservableCollection<FormatChoiceOption> PlaylistDetailAudioFormats { get; } = [];
    public ObservableCollection<NormalizationPresetOption> NormalizationPresets { get; } =
    [
        new("streaming", "配信向け (-16 LUFS / -1.5 dBTP / LRA 11)", -16.0, -1.5, 11.0),
        new("music", "音楽向け (-14 LUFS / -1.0 dBTP / LRA 9)", -14.0, -1.0, 9.0),
        new("custom", "カスタム", null, null, null),
    ];
    public ObservableCollection<NormalizationModeOption> NormalizationModes { get; } =
    [
        new(AudioNormalizationMode.Standard, "標準 (loudnorm + ピーク制限)"),
        new(AudioNormalizationMode.LightReNormalize, "再ノーマライズ軽量 (音質劣化抑制)"),
    ];
    public ObservableCollection<PreviewQualityOption> PreviewQualityOptions { get; } =
    [
        new(PreviewQualityFast, "高速", "360p 優先 / 軽量"),
        new(PreviewQualityBalanced, "標準", "480p 優先 / バランス"),
        new(PreviewQualityVisual, "高画質", "720p 優先 / 見た目重視"),
    ];

    public string DependencyConsentIntroduction => IsDenoOnlyConsent
        ? "YouTubeの動画形式をすべて取得するには、yt-dlpが使うJavaScriptランタイム（Deno）が必要です。導入しなくても他の機能は使えます。"
        : "Torifune本体にはダウンロードエンジンを同梱していません。以下の未導入ツールが必要です。";
    public string DependencyDeclineText => IsDenoOnlyConsent ? "今は導入しない" : "同意しない";
    public bool IsFormatListMode => SelectedFormatMode?.Key == FormatModeSelect;
    public bool HasPlaylistEntries => PlaylistEntries.Count > 0;
    public bool HasPreviewSourceEta => !string.IsNullOrWhiteSpace(PreviewSourceEtaText);
    public bool HasPreviewSourceSpeed => !string.IsNullOrWhiteSpace(PreviewSourceSpeedText);
    public bool HasPreviewVideo => !string.IsNullOrWhiteSpace(PreviewVideoPath) && File.Exists(PreviewVideoPath);
    public bool HasPreviewHistogram =>
        !string.IsNullOrWhiteSpace(PreviewHistogramBeforeImagePath) &&
        !string.IsNullOrWhiteSpace(PreviewHistogramAfterImagePath);
    public string PreviewPositionText =>
        $"{FormatClock(PreviewCurrentPositionSeconds)} / {FormatClock(PreviewDurationSeconds)}";
    public string PreviewPlayPauseButtonText => IsPreviewPlaying ? "停止" : "再生";
    public bool HasPreviewStatusOverlay => !string.IsNullOrWhiteSpace(PreviewStatusOverlayText);
    public string PreviewVolumeButtonText => IsPreviewMuted || PreviewPlaybackVolumePercent == 0 ? "ミュート解除" : "ミュート";
    public string PreviewVolumeDisplayText => $"{PreviewPlaybackVolumePercent}%";
    public double PreviewHistogramPlaybackMarkerLeft =>
        PreviewDurationSeconds <= 0
            ? 0
            : Math.Clamp(PreviewCurrentPositionSeconds / PreviewDurationSeconds, 0.0, 1.0) * Math.Max(0.0, PreviewHistogramBeforeDisplayWidth - 2.0);
    public bool HasAppliedNormalizationRange => !string.IsNullOrWhiteSpace(PreviewHistogramAppliedRangeText);
    public bool IsPlaylistDetailOpen => EditingPlaylistEntry is not null;
    public bool HasSelectedQueueItem => SelectedQueueItem is not null;
    public bool IsManagedVideoSeparateOutput =>
        SelectedVideoManagementOutputMode?.Mode == VideoManagementOutputMode.SeparateDirectory;
    public bool IsContextBusy => IsSettingUp || IsAnalyzingUrl || IsAddingToQueue || IsAddingPlaylistToQueue || IsTransientBusy;

    public MainViewModel(
        IToolManager toolManager,
        IYtdlpService ytdlp,
        IPreviewSourceService previewSourceService,
        IPreviewAnalysisService previewAnalysisService,
        IDownloadQueueService queue,
        IVideoManagementService videoManagement,
        IAppSettingsStore settingsStore,
        ILogger<MainViewModel> logger)
    {
        _toolManager = toolManager;
        _ytdlp = ytdlp;
        _previewSourceService = previewSourceService;
        _previewAnalysisService = previewAnalysisService;
        _queue = queue;
        _videoManagement = videoManagement;
        _settingsStore = settingsStore;
        _logger = logger;
        _uiContext = SynchronizationContext.Current;
        ManagedVideoSearch = new(ManagedVideos);
        ClipVideoSearch = new(ManagedVideos);

        _queue.ItemsChanged += OnQueueItemsChanged;

        SelectedFormatMode = FormatModes[0];
        DefaultFormatMode = FormatModes[0];
        SelectedNormalizationPreset = NormalizationPresets[0];
        SelectedVideoManagementOutputMode = VideoManagementOutputModes[0];
    }

    partial void OnUrlInputChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !string.Equals(_analyzedUrl, value.Trim(), StringComparison.Ordinal))
        {
            if (_analyzedUrl is not null)
            {
                // 前の動画の長さや区間を、別の動画へ適用しない。
                StartTimeText = "00:00:00";
                EndTimeText = "";
            }
            _analyzedUrl = null;
            _analyzedMediaInfo = null;
            SnapshotImagePath = null;
            SnapshotPreviewPath = null;
            StartPreviewImagePath = null;
            EndPreviewImagePath = null;
            PreviewVideoPath = null;
            PreviewCurrentPositionSeconds = 0;
            PreviewDurationSeconds = 0;
            PreviewSegmentStartSeconds = 0;
            PreviewSegmentEndSeconds = 0;
            PreviewSeekTargetSeconds = 0;
            PreviewSeekRequestId = 0;
            IsPreviewPlaying = false;
            PreviewHistogramBeforeImagePath = null;
            PreviewHistogramAfterImagePath = null;
            IsPreviewHistogramGenerating = false;
            PreviewHistogramMessage = "";
            PreviewHistogramBeforeMetricsLabel = "";
            PreviewHistogramAfterMetricsLabel = "";
            PreviewHistogramLufsDiffLabel = "";
            PreviewHistogramTpDiffLabel = "";
            PreviewHistogramLraDiffLabel = "";
            PreviewHistogramLufsDiffColor = "#9AA7B2";
            PreviewHistogramTpDiffColor = "#9AA7B2";
            PreviewHistogramLraDiffColor = "#9AA7B2";
            _previewSourceVideoPath = null;
            _previewSourceUrl = null;
            _previewSourceFormatString = null;
            _previewHistogramCacheKey = null;
            HasPreviewGenerationError = false;
        }
    }

    partial void OnSelectedFormatModeChanged(FormatModeOption? value)
    {
        if (value?.Key != FormatModeSelect)
        {
            SelectedVideoFormatOption = null;
            SelectedAudioFormatOption = null;
        }
    }

    partial void OnStartTimeTextChanged(string value)
    {
        if (_isNormalizingTimeInput)
        {
            return;
        }

        var normalized = NormalizeTimeInput(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            _isNormalizingTimeInput = true;
            try
            {
                StartTimeText = normalized;
            }
            finally
            {
                _isNormalizingTimeInput = false;
            }

            return;
        }

        UpdatePreviewSegmentBounds();
        MarkPreviewRangeChanged();
    }

    partial void OnEndTimeTextChanged(string value)
    {
        if (_isNormalizingTimeInput)
        {
            return;
        }

        var normalized = NormalizeTimeInput(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            _isNormalizingTimeInput = true;
            try
            {
                EndTimeText = normalized;
            }
            finally
            {
                _isNormalizingTimeInput = false;
            }

            return;
        }

        UpdatePreviewSegmentBounds();
        MarkPreviewRangeChanged();
    }

    partial void OnPreviewPlaybackVolumePercentChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, 100);
        if (clamped != value)
        {
            PreviewPlaybackVolumePercent = clamped;
            return;
        }

        if (clamped > 0 && IsPreviewMuted)
        {
            IsPreviewMuted = false;
            return;
        }

        if (clamped == 0 && !IsPreviewMuted)
        {
            IsPreviewMuted = true;
        }
    }

    partial void OnPreviewVideoPathChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            PreviewStatusOverlayText = "";
            IsPreviewPlaying = false;
            return;
        }

        PreviewStatusOverlayText = "停止中（クリック/再生ボタンで再生）";
    }

    partial void OnIsPreviewPlayingChanged(bool value)
    {
        if (!HasPreviewVideo)
        {
            return;
        }

        PreviewStatusOverlayText = value
            ? "再生中（クリックで停止）"
            : "停止中（クリック/再生ボタンで再生）";
    }

    partial void OnSelectedQueueItemChanged(DownloadQueueItemViewModel? value) =>
        OnPropertyChanged(nameof(HasSelectedQueueItem));

    partial void OnDefaultTargetLoudnessLufsChanged(double value) =>
        SyncNormalizationPresetFromValues();

    partial void OnDefaultTargetTruePeakDbChanged(double value) =>
        SyncNormalizationPresetFromValues();

    partial void OnDefaultTargetLoudnessRangeChanged(double value) =>
        SyncNormalizationPresetFromValues();

    partial void OnDefaultNormalizationModeChanged(AudioNormalizationMode value)
    {
        SelectedNormalizationMode = NormalizationModes.FirstOrDefault(option => option.Key == value)
            ?? NormalizationModes[0];
    }

    partial void OnSelectedNormalizationModeChanged(NormalizationModeOption? value)
    {
        if (value is not null)
        {
            DefaultNormalizationMode = value.Key;
        }
    }

    partial void OnSelectedNormalizationPresetChanged(NormalizationPresetOption? value)
    {
        if (_isApplyingNormalizationPreset || value is null ||
            value.TargetLufs is null || value.TargetTruePeakDb is null || value.TargetLra is null)
        {
            return;
        }

        _isApplyingNormalizationPreset = true;
        try
        {
            DefaultTargetLoudnessLufs = value.TargetLufs.Value;
            DefaultTargetTruePeakDb = value.TargetTruePeakDb.Value;
            DefaultTargetLoudnessRange = value.TargetLra.Value;
        }
        finally
        {
            _isApplyingNormalizationPreset = false;
        }
    }

    partial void OnIsSettingUpChanged(bool value) => OnPropertyChanged(nameof(IsContextBusy));
    partial void OnIsAnalyzingUrlChanged(bool value) => OnPropertyChanged(nameof(IsContextBusy));
    partial void OnIsAddingToQueueChanged(bool value) => OnPropertyChanged(nameof(IsContextBusy));
    partial void OnIsAddingPlaylistToQueueChanged(bool value) => OnPropertyChanged(nameof(IsContextBusy));

    partial void OnDefaultMaxConcurrentDownloadsChanged(int value)
    {
        if (value < 1)
        {
            DefaultMaxConcurrentDownloads = 1;
            return;
        }

        if (IsReady && _queue.MaxConcurrentDownloads != value)
        {
            _queue.MaxConcurrentDownloads = value;
            SettingsMessage = $"並列数を即時反映: {value}";
            UpdateQueueSummary();
        }
    }

    private bool CanAnalyzeUrl() =>
        IsReady && !IsAddingToQueue && !IsAnalyzingUrl && !string.IsNullOrWhiteSpace(UrlInput);

    private bool CanAddToQueue() =>
        IsReady &&
        !IsAddingToQueue &&
        !IsAnalyzingUrl &&
        !IsPlaylistDetected &&
        !string.IsNullOrWhiteSpace(UrlInput) &&
        (!IsFormatListMode || (SelectedVideoFormatOption is not null && SelectedAudioFormatOption is not null));

    private bool CanAddSelectedPlaylistToQueue() =>
        IsReady &&
        IsPlaylistDetected &&
        SelectedPlaylistCount > 0 &&
        !IsAddingPlaylistToQueue &&
        !IsAddingToQueue &&
        !IsAnalyzingUrl;

    private bool CanSaveSettings() =>
        IsReady &&
        !IsSettingUp &&
        DefaultFormatMode is not null &&
        DefaultMaxConcurrentDownloads >= 1 &&
        IsNormalizationRangeValid(DefaultTargetLoudnessLufs, -70.0, -5.0) &&
        IsNormalizationRangeValid(DefaultTargetTruePeakDb, -9.0, 0.0) &&
        IsNormalizationRangeValid(DefaultTargetLoudnessRange, 1.0, 50.0) &&
        !string.IsNullOrWhiteSpace(DefaultOutputDirectory) &&
        !string.IsNullOrWhiteSpace(DefaultOutputTemplate);

    private bool CanGenerateSnapshot() =>
        IsReady && !IsGeneratingSnapshot && !string.IsNullOrWhiteSpace(UrlInput);

    private bool CanRefreshPreviewNormalization() =>
        IsReady &&
        !IsGeneratingSnapshot &&
        !IsPreviewHistogramGenerating &&
        !string.IsNullOrWhiteSpace(UrlInput);

    private bool CanRetryPreview() =>
        IsReady && !IsGeneratingSnapshot && HasPreviewGenerationError && !string.IsNullOrWhiteSpace(UrlInput);

    private bool CanApplyPlaylistEntryDetail() =>
        EditingPlaylistEntry is not null &&
        SelectedPlaylistDetailVideoFormatOption is not null &&
        SelectedPlaylistDetailAudioFormatOption is not null;

    private bool CanApplyPlaylistEntryDetailToSimilar() =>
        EditingPlaylistEntry is not null &&
        SelectedPlaylistDetailVideoFormatOption is not null &&
        SelectedPlaylistDetailAudioFormatOption is not null;

    private bool CanReprocessCompletedVideos() =>
        HasCompletedQueueItems &&
        !IsReprocessingCompletedVideos &&
        !IsImportingCompletedFiles &&
        !IsProcessingManagedVideos;

    private bool CanImportFilesFromOutputDirectory() =>
        IsReady && !IsImportingCompletedFiles && !IsReprocessingCompletedVideos && !HasRunningQueueItems;

    private bool CanProcessManagedVideos() =>
        HasManagedVideos &&
        !IsProcessingManagedVideos &&
        !IsReprocessingCompletedVideos &&
        (NormalizeManagedVideos || UpscaleManagedVideosToFhd || ExcludeExtraMediaStreamsForManagedVideos) &&
        SelectedVideoManagementOutputMode is not null &&
        (!IsManagedVideoSeparateOutput ||
         (!string.IsNullOrWhiteSpace(VideoManagementOutputDirectory) &&
          Directory.Exists(VideoManagementOutputDirectory) &&
          !PathsEqual(VideoManagementDirectory, VideoManagementOutputDirectory)));

    /// <summary>URL を解析し、動画/音声候補またはプレイリスト項目を更新する。</summary>
    [RelayCommand(CanExecute = nameof(CanAnalyzeUrl), IncludeCancelCommand = true)]
    private async Task AnalyzeUrlAsync(CancellationToken ct)
    {
        var url = UrlInput.Trim();
        IsAnalyzingUrl = true;
        QueueMessage = "URL を解析しています...";

        try
        {
            var info = await _ytdlp.FetchMediaInfoAsync(url, ct);
            if (!string.Equals(UrlInput.Trim(), url, StringComparison.Ordinal))
            {
                QueueMessage = "解析中にURLが変更されました。もう一度解析してください。";
                return;
            }
            _analyzedUrl = url;
            _analyzedMediaInfo = info;

            if (info.IsPlaylist)
            {
                UpdatePlaylistEntries(info);
                QueueMessage =
                    $"プレイリスト({PlaylistEntries.Count} 件)を検出しました。必要な項目を選択してキュー追加してください。";
                ShowToast("プレイリストを検出しました。項目を選択してください。", false);
                return;
            }

            ClearPlaylistEntries();
            UpdateFormatOptions(info.Formats);
            ApplyAnalyzedDuration(info);
            QueueMessage =
                $"解析完了: 動画候補 {AvailableVideoFormats.Count} 件 / 音声候補 {AvailableAudioFormats.Count} 件";
            ShowToast("フォーマット候補を取得しました。", false);

            await PreparePreviewForCurrentRangeAsync(url, ct, reportProgress: true);
        }
        catch (OperationCanceledException)
        {
            QueueMessage = "URL解析をキャンセルしました";
            ShowToast("URL解析をキャンセルしました。", false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "URL解析に失敗");
            QueueMessage = $"エラー: {ex.Message}";
            ShowToast("URL解析に失敗しました。", true);
        }
        finally
        {
            IsAnalyzingUrl = false;
        }
    }

    private void ApplyAnalyzedDuration(MediaInfo info)
    {
        if (info.Duration is not { } duration || duration <= TimeSpan.Zero)
        {
            return;
        }

        EndTimeText = FormatDurationToHHMMSS(duration);
        UpdatePreviewSegmentBounds();
        SelectionTimeMessage = "解析が完了しました。プレビューを自動準備しています。正規化前後表示は必要に応じて反映ボタンを押してください。";
        PreviewStatusOverlayText = "読み込み後に停止表示します";
    }

    private static string FormatDurationToHHMMSS(TimeSpan duration)
    {
        var totalSeconds = Math.Min((int)Math.Ceiling(duration.TotalSeconds), 99 * 3600 + 59 * 60 + 59);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return $"{hours:D2}:{minutes:D2}:{seconds:D2}";
    }

    private async Task<MediaInfo> ResolveMediaInfoAsync(string url, CancellationToken ct)
    {
        if (string.Equals(_analyzedUrl, url, StringComparison.Ordinal) && _analyzedMediaInfo is not null)
        {
            return _analyzedMediaInfo;
        }

        var info = await _ytdlp.FetchMediaInfoAsync(url, ct);
        _analyzedUrl = url;
        _analyzedMediaInfo = info;
        return info;
    }

    partial void OnSnapshotImagePathChanged(string? value)
    {
        SnapshotPreviewPath = string.IsNullOrWhiteSpace(value) || !File.Exists(value) ? null : value;
    }

    private bool TryResolveClipRange(out int? startSeconds, out int? endSeconds, out string error)
    {
        startSeconds = null;
        endSeconds = null;
        error = "";

        if (!TryParseTimeValue(StartTimeText, out var parsedStart))
        {
            error = "開始時刻は HH:MM:SS 形式で入力してください。";
            return false;
        }

        if (!TryParseTimeValue(EndTimeText, out var parsedEnd, allowEmpty: true))
        {
            error = "終了時刻は HH:MM:SS 形式で入力してください。";
            return false;
        }

        if (parsedStart is not null && parsedEnd is not null && parsedStart.Value > parsedEnd.Value)
        {
            error = "開始時刻は終了時刻より前にしてください。";
            return false;
        }

        startSeconds = parsedStart;
        endSeconds = parsedEnd;
        SelectionTimeMessage = "開始・終了は HH:MM:SS 形式で指定できます。";
        return true;
    }

    private static string NormalizeTimeInput(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var digits = new string(raw.Where(char.IsDigit).Take(6).ToArray());
        return digits.Length switch
        {
            <= 2 => digits,
            <= 4 => $"{digits[..2]}:{digits[2..]}",
            _ => $"{digits[..2]}:{digits[2..4]}:{digits[4..]}"
        };
    }

    private static bool TryParseTimeValue(string? value, out int? seconds, bool allowEmpty = false)
    {
        seconds = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            if (allowEmpty)
            {
                return true;
            }

            return false;
        }

        var trimmed = value.Trim();
        if (!Regex.IsMatch(trimmed, "^\\d{2}:\\d{2}:\\d{2}$"))
        {
            return false;
        }

        if (!int.TryParse(trimmed[..2], out var hours) ||
            !int.TryParse(trimmed[3..5], out var minutes) ||
            !int.TryParse(trimmed[6..8], out var secondsPart))
        {
            return false;
        }

        if (hours > 99 || minutes > 59 || secondsPart > 59)
        {
            return false;
        }

        seconds = hours * 3600 + minutes * 60 + secondsPart;
        return true;
    }

    private static string BuildSelectedFormatString(string? selectedVideoFormatId, string? selectedAudioFormatId)
    {
        if (string.IsNullOrWhiteSpace(selectedVideoFormatId) || string.IsNullOrWhiteSpace(selectedAudioFormatId))
        {
            throw new InvalidOperationException("映像と音声のフォーマットIDを選択してください。");
        }

        return $"{selectedVideoFormatId}+{selectedAudioFormatId}";
    }

    private void UpdateFormatOptions(IReadOnlyList<FormatInfo> formats)
    {
        var currentVideo = SelectedVideoFormatOption?.FormatId;
        var currentAudio = SelectedAudioFormatOption?.FormatId;

        AvailableVideoFormats.Clear();
        AvailableAudioFormats.Clear();

        FillFormatCollections(formats, AvailableVideoFormats, AvailableAudioFormats);

        HasAvailableVideoFormats = AvailableVideoFormats.Count > 0;
        HasAvailableAudioFormats = AvailableAudioFormats.Count > 0;

        SelectedVideoFormatOption = currentVideo is not null
            ? AvailableVideoFormats.FirstOrDefault(option => option.FormatId == currentVideo)
            : AvailableVideoFormats.FirstOrDefault();
        SelectedAudioFormatOption = currentAudio is not null
            ? AvailableAudioFormats.FirstOrDefault(option => option.FormatId == currentAudio)
            : AvailableAudioFormats.FirstOrDefault();
    }

    private static void FillFormatCollections(
        IReadOnlyList<FormatInfo> formats,
        ICollection<FormatChoiceOption> videoTarget,
        ICollection<FormatChoiceOption> audioTarget)
    {
        foreach (var video in formats
                     .Where(format => format.HasVideo)
                     .OrderByDescending(format => format.Height ?? 0)
                     .ThenByDescending(format => format.Fps ?? 0)
                     .ThenByDescending(format => format.Tbr ?? 0)
                     .Take(80))
        {
            videoTarget.Add(new FormatChoiceOption(video.FormatId, BuildFormatLabel(video)));
        }

        foreach (var audio in formats
                     .Where(format => format.HasAudio)
                     .OrderByDescending(format => format.Abr ?? format.Tbr ?? 0)
                     .ThenBy(format => format.FormatId)
                     .Take(80))
        {
            audioTarget.Add(new FormatChoiceOption(audio.FormatId, BuildFormatLabel(audio)));
        }
    }

    private static string BuildFormatLabel(FormatInfo format)
    {
        var resolution = format.Height is not null
            ? (format.Width is not null ? $"{format.Width}x{format.Height}" : $"{format.Height}p")
            : "audio";
        var codecs = $"v:{format.VCodec ?? "?"} / a:{format.ACodec ?? "?"}";
        var bitrate = format.Tbr ?? format.Abr;
        var bitrateText = bitrate is not null ? $"{bitrate.Value:F0}k" : "?k";
        var ext = format.Ext ?? "?";
        return $"{format.FormatId} | {ext} | {resolution} | {bitrateText} | {codecs}";
    }

    /// <summary>どこにも捕捉されなかった例外を、アプリを落とさずに知らせる。</summary>
    public void ReportUnexpectedError(Exception exception)
    {
        _logger.LogError(exception, "予期しないエラー");
        ShowToast($"予期しないエラーが発生しました: {exception.Message}", true);
    }

    private void ShowToast(string message, bool isError)
    {
        ToastMessage = isError ? $"エラー: {message}" : message;
        IsToastVisible = true;
        IsTransientBusy = true;
        OnPropertyChanged(nameof(IsContextBusy));

        var current = Interlocked.Increment(ref _toastVersion);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2600).ConfigureAwait(false);
            }
            finally
            {
                if (current == _toastVersion)
                {
                    if (_uiContext is not null)
                    {
                        _uiContext.Post(_ =>
                        {
                            IsToastVisible = false;
                            IsTransientBusy = false;
                            OnPropertyChanged(nameof(IsContextBusy));
                        }, null);
                    }
                    else
                    {
                        IsToastVisible = false;
                        IsTransientBusy = false;
                        OnPropertyChanged(nameof(IsContextBusy));
                    }
                }
            }
        });
    }
}

public sealed record FormatModeOption(string Key, string Label);

public sealed record FormatChoiceOption(string FormatId, string DisplayText);

public sealed record NormalizationPresetOption(
    string Key,
    string Label,
    double? TargetLufs,
    double? TargetTruePeakDb,
    double? TargetLra);

public sealed record NormalizationModeOption(AudioNormalizationMode Key, string Label);

public sealed record PreviewQualityOption(string Key, string Label, string Description);

public sealed record VideoManagementOutputModeOption(
    VideoManagementOutputMode Mode,
    string Label);
