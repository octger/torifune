using System.Collections.Specialized;
using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Models;
using Torifune.Core.Services.Preview;
using Torifune.Core.Services.Queue;
using Torifune.Core.Services.Settings;
using Torifune.Core.Services.Tools;
using Torifune.Core.Services.VideoManagement;
using Torifune.Core.Services.Ytdlp;
using Torifune.ViewModels;

namespace Torifune.Core.Tests;

public sealed class MainViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));
    private readonly FakeYtdlpService _ytdlp = new();
    private readonly FakeQueueService _queue = new();
    private readonly FakeToolManager _tools = new();
    private readonly FakeSettingsStore _settings;

    public MainViewModelTests()
    {
        Directory.CreateDirectory(_root);
        _settings = new FakeSettingsStore(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task 解析しただけで区間を変えなければ全編としてダウンロードする()
    {
        var viewModel = await CreateReadyAsync();
        viewModel.UrlInput = "https://example.com/180";
        await viewModel.AnalyzeUrlCommand.ExecuteAsync(null);
        Assert.Equal("00:03:00", viewModel.EndTimeText);

        await viewModel.AddToQueueCommand.ExecuteAsync(null);

        AssertRange(null, null);
    }

    [Theory]
    [InlineData("00:00:30", "00:03:00", 30, null)]
    [InlineData("00:00:00", "00:01:00", 0, 60)]
    [InlineData("00:00:30", "00:01:00", 30, 60)]
    public async Task 指定した区間だけをダウンロードする(string start, string end, int? expectedStart, int? expectedEnd)
    {
        var viewModel = await CreateReadyAsync();
        viewModel.UrlInput = "https://example.com/180";
        await viewModel.AnalyzeUrlCommand.ExecuteAsync(null);
        viewModel.StartTimeText = start;
        viewModel.EndTimeText = end;

        await viewModel.AddToQueueCommand.ExecuteAsync(null);

        AssertRange(expectedStart, expectedEnd);
    }

    [Fact]
    public async Task 前の動画の終了時刻を次の動画やプレイリストへ引き継がない()
    {
        var viewModel = await CreateReadyAsync();
        viewModel.UrlInput = "https://example.com/180";
        await viewModel.AnalyzeUrlCommand.ExecuteAsync(null);
        viewModel.UrlInput = "https://example.com/600";
        await viewModel.AddToQueueCommand.ExecuteAsync(null);
        AssertRange(null, null);

        viewModel.UrlInput = "https://example.com/180";
        await viewModel.AnalyzeUrlCommand.ExecuteAsync(null);
        viewModel.UrlInput = "https://example.com/playlist";
        await viewModel.AnalyzeUrlCommand.ExecuteAsync(null);
        await viewModel.AddSelectedPlaylistToQueueCommand.ExecuteAsync(null);
        Assert.Equal("https://example.com/600", _queue.LastOptions?.Url);
        AssertRange(null, null);
    }

    [Fact]
    public async Task 解析中にURLを変えたら古い解析結果を適用しない()
    {
        var viewModel = await CreateReadyAsync();
        _ytdlp.Gate = new TaskCompletionSource();
        viewModel.UrlInput = "https://example.com/180";
        var analyzing = viewModel.AnalyzeUrlCommand.ExecuteAsync(null);
        viewModel.UrlInput = "https://example.com/600";
        _ytdlp.Gate.SetResult();
        await analyzing;

        Assert.Equal("", viewModel.EndTimeText);
        Assert.Contains("もう一度解析", viewModel.QueueMessage);
    }

    [Fact]
    public async Task キューの読み込みが終わるまで操作可能にしない()
    {
        var viewModel = Create();
        _queue.LoadGate = new TaskCompletionSource();
        var initializing = viewModel.InitializeCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsReady);

        _queue.LoadGate.SetResult();
        await initializing;
        Assert.True(viewModel.IsReady);
    }

    [Fact]
    public async Task 正規化表示の更新に失敗しても例外を外へ出さず通知する()
    {
        var viewModel = await CreateReadyAsync();
        viewModel.UrlInput = "https://example.com/180";

        await viewModel.RefreshPreviewNormalizationCommand.ExecuteAsync(null);

        Assert.Contains("network down", viewModel.SelectionTimeMessage);
    }

    [Fact]
    public async Task 進捗の更新では一覧を作り直さず差分だけを反映する()
    {
        // xUnit の同期コンテキストを捕まえるとキュー通知が後回しになるため、コンテキストなしで ViewModel を作る。
        await Task.Run(async () =>
        {
            var viewModel = await CreateReadyAsync();
            var items = Enumerable.Range(0, 3).Select(index => new DownloadQueueItem
            {
                Id = Guid.NewGuid(),
                Title = $"item-{index}",
                Options = new DownloadOptions { Url = "https://example.com/1", OutputDirectory = _root },
                Status = DownloadQueueStatus.Running,
            }).ToArray();
            _queue.Publish(items);
            Assert.Equal(3, viewModel.ActiveQueueItems.Count);
            var changes = new List<NotifyCollectionChangedAction>();
            viewModel.QueueItems.CollectionChanged += (_, e) => changes.Add(e.Action);
            viewModel.ActiveQueueItems.CollectionChanged += (_, e) => changes.Add(e.Action);

            _queue.Publish([.. items.Select(item => item with { ProgressPercent = 50 })]);
            Assert.Empty(changes);

            items[1] = items[1] with { Status = DownloadQueueStatus.Completed };
            _queue.Publish(items);
            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, changes);
            Assert.Equal(2, viewModel.ActiveQueueItems.Count);
            Assert.Equal(items[1].Id, Assert.Single(viewModel.CompletedQueueItems).Id);
        });
    }

    [Fact]
    public async Task Denoだけがない場合は起動を止めず導入を見送れる()
    {
        _tools.DenoInstalled = false;
        var viewModel = await CreateReadyAsync();
        Assert.True(viewModel.IsDependencyConsentRequired);
        Assert.Equal("Deno", viewModel.MissingDependenciesText);

        await viewModel.DeclineDependencyDownloadCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsDependencyConsentRequired);
        Assert.True(_settings.Current.SkipDenoPrompt);

        var next = await CreateReadyAsync();
        Assert.False(next.IsDependencyConsentRequired);
        await next.SaveSettingsCommand.ExecuteAsync(null);
        Assert.True(_settings.Current.SkipDenoPrompt);

        _queue.LoadCount = 0;
        next.ShowDenoSetupCommand.Execute(null);
        next.HasAcceptedDependencyTerms = true;
        await next.AcceptDependencyDownloadCommand.ExecuteAsync(null);
        Assert.False(next.IsDependencyConsentRequired);
        Assert.False(next.ShowDenoSetupCommand.CanExecute(null));
        Assert.Equal(0, _queue.LoadCount);
    }

    [Fact]
    public async Task Denoの取得に失敗しても必須ツールがあれば使い始められる()
    {
        _tools.DenoInstalled = false;
        _tools.RequiredInstalled = false;
        _tools.DenoDownloadFails = true;
        var viewModel = Create();
        await viewModel.InitializeCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsReady);
        viewModel.HasAcceptedDependencyTerms = true;

        await viewModel.AcceptDependencyDownloadCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsReady);
        Assert.True(viewModel.IsDenoOnlyConsent);
        Assert.Contains("deno failed", viewModel.DependencyConsentMessage);
    }

    private void AssertRange(int? start, int? end)
    {
        Assert.NotNull(_queue.LastOptions);
        Assert.Equal(start, _queue.LastOptions.StartTimeSeconds ?? (end is null ? null : 0));
        Assert.Equal(end, _queue.LastOptions.EndTimeSeconds);
    }

    private MainViewModel Create() => new(
        _tools,
        _ytdlp,
        new FailingPreviewSourceService(),
        new UnusedPreviewAnalysisService(),
        _queue,
        new UnusedVideoManagementService(),
        _settings,
        NullLogger<MainViewModel>.Instance);

    private async Task<MainViewModel> CreateReadyAsync()
    {
        var viewModel = Create();
        await viewModel.InitializeCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsReady);
        return viewModel;
    }

    /// <summary>URL の末尾を動画の秒数として返す。</summary>
    private sealed class FakeYtdlpService : IYtdlpService
    {
        public TaskCompletionSource? Gate { get; set; }

        public async Task<MediaInfo> FetchMediaInfoAsync(string url, CancellationToken ct = default)
        {
            if (Gate is not null)
            {
                await Gate.Task;
            }
            return url.EndsWith("playlist", StringComparison.Ordinal)
                ? new MediaInfo
                {
                    Url = url,
                    Title = "playlist",
                    IsPlaylist = true,
                    Entries = [new PlaylistEntry("1", "https://example.com/600", "entry", TimeSpan.FromSeconds(600))],
                }
                : new MediaInfo
                {
                    Url = url,
                    Title = url,
                    Duration = TimeSpan.FromSeconds(int.Parse(url.Split('/')[^1])),
                };
        }

        public Task<DownloadResult> DownloadAsync(
            DownloadOptions options,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeQueueService : IDownloadQueueService
    {
        public DownloadOptions? LastOptions { get; private set; }
        public TaskCompletionSource? LoadGate { get; set; }
        public int LoadCount { get; set; }
        public event EventHandler<IReadOnlyList<DownloadQueueItem>>? ItemsChanged;
        public IReadOnlyList<DownloadQueueItem> Items => [];
        public int MaxConcurrentDownloads { get; set; } = 3;

        public void Publish(DownloadQueueItem[] items) => ItemsChanged?.Invoke(this, items);

        public Task LoadAsync(CancellationToken ct = default)
        {
            LoadCount++;
            return LoadGate?.Task ?? Task.CompletedTask;
        }

        public Task<Guid> EnqueueAsync(string title, DownloadOptions options, CancellationToken ct = default)
        {
            LastOptions = options;
            return Task.FromResult(Guid.NewGuid());
        }

        public Task<int> ImportCompletedFilesAsync(
            string directory, DownloadOptions options, CancellationToken ct = default) => Task.FromResult(0);
        public Task PauseAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task RetryAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpscaleCompletedToFhdAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> ReprocessCompletedVideosAsync(
            bool excludeExtraMediaStreams = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task RemoveAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeToolManager : IToolManager
    {
        public bool RequiredInstalled { get; set; } = true;
        public bool DenoInstalled { get; set; } = true;
        public bool DenoDownloadFails { get; set; }
        public string YtdlpPath => "yt-dlp.exe";
        public string FfmpegPath => "ffmpeg.exe";
        public string FfmpegDirectory => "ffmpeg";

        public Task<IReadOnlyList<ToolStatus>> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ToolStatus>>(
            [
                new(ToolKind.Ytdlp, RequiredInstalled, null, null),
                new(ToolKind.Ffmpeg, RequiredInstalled, null, null),
                new(ToolKind.Deno, DenoInstalled, null, null),
            ]);

        public Task DownloadMissingToolsAsync(
            ToolDownloadConsent consent, IProgress<ToolProgress>? progress = null, CancellationToken ct = default)
        {
            RequiredInstalled = true;
            if (DenoDownloadFails)
            {
                throw new HttpRequestException("deno failed");
            }
            DenoInstalled = true;
            return Task.CompletedTask;
        }

        public Task<bool> UpdateYtdlpAsync(
            IProgress<ToolProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class FakeSettingsStore(string outputDirectory) : IAppSettingsStore
    {
        public AppSettings Current { get; private set; } = new() { DefaultOutputDirectory = outputDirectory };
        public Task<AppSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(Current);

        public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
        {
            Current = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class FailingPreviewSourceService : IPreviewSourceService
    {
        public Task<PreviewSourceResult> EnsureSourceAsync(
            string url,
            string formatString,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken ct = default) => throw new InvalidOperationException("network down");

        public Task<double?> ProbeDurationSecondsAsync(string videoPath, CancellationToken ct = default) =>
            Task.FromResult<double?>(null);
    }

    private sealed class UnusedPreviewAnalysisService : IPreviewAnalysisService
    {
        public Task<PreviewAnalysisResult> AnalyzeAsync(
            PreviewAnalysisRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class UnusedVideoManagementService : IVideoManagementService
    {
        public IReadOnlyList<ManagedVideoFile> ScanDirectory(string directory) => [];

        public Task<VideoManagementProcessingResult> ProcessAsync(
            IReadOnlyList<string> filePaths,
            VideoManagementProcessingOptions options,
            IProgress<VideoManagementProgress>? progress = null,
            CancellationToken ct = default) => throw new NotSupportedException();
    }
}
