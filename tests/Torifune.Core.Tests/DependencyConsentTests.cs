using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Torifune.Core.Models;
using Torifune.Core.Platform;
using Torifune.Core.Services.Queue;
using Torifune.Core.Services.Preview;
using Torifune.Core.Services.Settings;
using Torifune.Core.Services.Tools;
using Torifune.Core.Services.VideoManagement;
using Torifune.Core.Services.Ytdlp;
using Torifune.ViewModels;

namespace Torifune.Core.Tests;

public class DependencyConsentTests
{
    [Fact]
    public async Task ToolManagerは未同意のダウンロード要求を拒否する()
    {
        var root = Path.Combine(Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var manager = new ToolManager(
                new TemporaryAppPaths(root),
                new HttpClient(),
                NullLogger<ToolManager>.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.DownloadMissingToolsAsync(
                    new ToolDownloadConsent(false, DateTimeOffset.UtcNow)));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ToolManagerは公式チェックサムを取得できなければ導入を拒否する()
    {
        var root = Path.Combine(Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "tools"));
            var handler = new StubHttpMessageHandler(request =>
                request.RequestUri!.AbsolutePath.EndsWith("SHA2-256SUMS", StringComparison.Ordinal)
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : CreateBytesResponse("binary"u8.ToArray()));
            var manager = new ToolManager(
                new TemporaryAppPaths(root),
                new HttpClient(handler),
                NullLogger<ToolManager>.Instance);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.DownloadMissingToolsAsync(ToolDownloadConsent.GrantedNow()));

            Assert.Contains("公式チェックサム", error.Message);
            Assert.False(File.Exists(manager.YtdlpPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ToolManagerはFFmpegの公式チェックサムに対象がなければ導入を拒否する()
    {
        var root = Path.Combine(Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));
        var ytdlpBytes = "verified-ytdlp"u8.ToArray();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "tools"));
            var handler = new StubHttpMessageHandler(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("SHA2-256SUMS", StringComparison.Ordinal))
                {
                    var assetName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "yt-dlp.exe"
                        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "yt-dlp_macos"
                        : "yt-dlp";
                    var checksum = Convert.ToHexString(SHA256.HashData(ytdlpBytes));
                    return CreateTextResponse($"{checksum}  {assetName}\n");
                }

                if (path.EndsWith("checksums.sha256", StringComparison.Ordinal))
                {
                    return CreateTextResponse("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  other.zip\n");
                }

                return path.EndsWith("yt-dlp.exe", StringComparison.Ordinal) ||
                       path.EndsWith("yt-dlp_macos", StringComparison.Ordinal) ||
                       path.EndsWith("/yt-dlp", StringComparison.Ordinal)
                    ? CreateBytesResponse(ytdlpBytes)
                    : CreateBytesResponse("ffmpeg-archive"u8.ToArray());
            });
            var manager = new ToolManager(
                new TemporaryAppPaths(root),
                new HttpClient(handler),
                NullLogger<ToolManager>.Instance);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.DownloadMissingToolsAsync(ToolDownloadConsent.GrantedNow()));

            Assert.Contains("公式チェックサム一覧", error.Message);
            Assert.True(File.Exists(manager.YtdlpPath));
            Assert.False(File.Exists(manager.FfmpegPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task 起動時は未導入ツールをダウンロードせず同意を要求する()
    {
        var tools = new ConsentToolManager();
        var viewModel = CreateViewModel(tools);

        await viewModel.InitializeCommand.ExecuteAsync(null);

        Assert.Equal(0, tools.DownloadCallCount);
        Assert.True(viewModel.IsDependencyConsentRequired);
        Assert.False(viewModel.IsReady);
        Assert.Contains("yt-dlp", viewModel.MissingDependenciesText);
        Assert.Contains("FFmpeg", viewModel.MissingDependenciesText);
    }

    [Fact]
    public async Task チェック後の同意コマンドからのみ依存ツールを取得する()
    {
        var tools = new ConsentToolManager();
        var queue = new NoOpQueueService();
        var viewModel = CreateViewModel(tools, queue);
        await viewModel.InitializeCommand.ExecuteAsync(null);

        Assert.False(viewModel.AcceptDependencyDownloadCommand.CanExecute(null));
        viewModel.HasAcceptedDependencyTerms = true;
        Assert.True(viewModel.AcceptDependencyDownloadCommand.CanExecute(null));

        await viewModel.AcceptDependencyDownloadCommand.ExecuteAsync(null);

        Assert.Equal(1, tools.DownloadCallCount);
        Assert.True(tools.LastConsent?.Accepted);
        Assert.False(viewModel.IsDependencyConsentRequired);
        Assert.True(viewModel.IsReady);
        Assert.Equal(1, queue.LoadCallCount);
    }

    [Fact]
    public async Task 設定の並列数変更は即時にキューへ反映される()
    {
        var tools = new ConsentToolManager();
        tools.ForceInstalled();
        var queue = new NoOpQueueService();
        var viewModel = CreateViewModel(
            tools,
            queue,
            new InMemorySettingsStore(new AppSettings { MaxConcurrentDownloads = 2 }));

        await viewModel.InitializeCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsReady);
        Assert.Equal(2, queue.MaxConcurrentDownloads);

        viewModel.DefaultMaxConcurrentDownloads = 4;
        Assert.Equal(4, queue.MaxConcurrentDownloads);
        Assert.Contains("即時反映", viewModel.SettingsMessage);
    }

    [Fact]
    public async Task 変更した保存先は即時保存され次回設定として保持される()
    {
        var root = Path.Combine(Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));
        var outputDirectory = Path.Combine(root, "downloads");
        Directory.CreateDirectory(outputDirectory);
        try
        {
            var tools = new ConsentToolManager();
            tools.ForceInstalled();
            var settingsStore = new InMemorySettingsStore();
            var viewModel = CreateViewModel(tools, settingsStore: settingsStore);
            await viewModel.InitializeCommand.ExecuteAsync(null);

            await viewModel.SetOutputDirectoryCommand.ExecuteAsync(outputDirectory);

            Assert.Equal(outputDirectory, viewModel.DefaultOutputDirectory);
            Assert.Equal(outputDirectory, settingsStore.Current.DefaultOutputDirectory);
            Assert.Contains("次回起動時", viewModel.SettingsMessage);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task 起動時に保存先が存在しなければ既定パスへ戻して保存する()
    {
        var missingDirectory = Path.Combine(
            Path.GetTempPath(),
            "Torifune.Tests",
            Guid.NewGuid().ToString("N"),
            "missing");
        var tools = new ConsentToolManager();
        tools.ForceInstalled();
        var settingsStore = new InMemorySettingsStore(new AppSettings
        {
            DefaultOutputDirectory = missingDirectory,
        });
        var viewModel = CreateViewModel(tools, settingsStore: settingsStore);

        await viewModel.InitializeCommand.ExecuteAsync(null);

        Assert.NotEqual(missingDirectory, viewModel.DefaultOutputDirectory);
        Assert.True(Directory.Exists(viewModel.DefaultOutputDirectory));
        Assert.Equal(viewModel.DefaultOutputDirectory, settingsStore.Current.DefaultOutputDirectory);
        Assert.Contains("既定のDownloads", viewModel.SettingsMessage);
    }

    [Fact]
    public async Task 区間編集で保存したクリップは元動画のある一覧へ名前順に追加され件数表示も更新される()
    {
        await using var env = new TransferTestEnvironment();
        var first = Path.Combine(env.Source, "a.mp4");
        var last = Path.Combine(env.Source, "c.mp4");
        var clip = env.SourceFile("b.clip.mp4", "clip");
        var videos = new NoOpVideoManagementService { Files = [first, last] };
        var viewModel = CreateViewModel(new ConsentToolManager(), videoManagement: videos);
        await viewModel.LoadVideoManagementDirectoryCommand.ExecuteAsync(env.Source);
        Assert.Contains("2 件", viewModel.VideoManagementMessage);

        Assert.True(viewModel.AddClipToManagedVideos(first, clip));
        Assert.Equal(new[] { first, clip, last }, viewModel.ManagedVideos.Select(video => video.FilePath));
        Assert.Equal(4, viewModel.ManagedVideos[1].FileSize);
        Assert.Contains("3 件", viewModel.VideoManagementMessage);
        Assert.False(viewModel.AddClipToManagedVideos(first, clip));

        // An export that finishes after another folder was loaded must not leak into the new list.
        videos.Files = [last];
        await viewModel.LoadVideoManagementDirectoryCommand.ExecuteAsync(env.Source);
        Assert.False(viewModel.AddClipToManagedVideos(first, clip));
        Assert.Equal(new[] { last }, viewModel.ManagedVideos.Select(video => video.FilePath));
    }

    [Fact]
    public async Task 動画検索中も追加と再読込を反映し再変換には非表示の動画も渡す()
    {
        await using var env = new TransferTestEnvironment();
        var first = env.SourceFile("a.mp4");
        var last = env.SourceFile("z.mkv");
        var clip = env.SourceFile("a.clip.mp4");
        var videos = new NoOpVideoManagementService { Files = [first, last] };
        var vm = CreateViewModel(new ConsentToolManager(), videoManagement: videos);
        vm.ManagedVideoSearch.SearchText = ".clip";
        vm.ClipVideoSearch.SearchText = "MKV";
        await vm.LoadVideoManagementDirectoryCommand.ExecuteAsync(env.Source);
        Assert.True(vm.ManagedVideoSearch.HasNoMatches);
        Assert.Equal(last, Assert.Single(vm.ClipVideoSearch.Results).FilePath);
        vm.VideoManagementOutputDirectory = Path.GetTempPath();
        Assert.True(vm.ProcessManagedVideosCommand.CanExecute(null));
        await vm.ProcessManagedVideosCommand.ExecuteAsync(null);
        Assert.Equal(new[] { first, last }, videos.ProcessedPaths);

        Assert.True(vm.AddClipToManagedVideos(first, clip));
        Assert.Equal(clip, Assert.Single(vm.ManagedVideoSearch.Results).FilePath);
        Assert.False(vm.ManagedVideoSearch.HasNoMatches);
        Assert.Equal(last, Assert.Single(vm.ClipVideoSearch.Results).FilePath);
        videos.Files = [];
        await vm.LoadVideoManagementDirectoryCommand.ExecuteAsync(env.Source);
        Assert.Empty(vm.ManagedVideoSearch.Results);
        Assert.False(vm.ManagedVideoSearch.HasNoMatches);
        Assert.Empty(vm.ClipVideoSearch.Results);
    }

    [Fact]
    public async Task 同じ動画を書き換える一括処理は同時に始められずダウンロード中は保存先取り込みもできない()
    {
        // xUnit の同期コンテキストを捕まえるとキュー通知が後回しになるため、コンテキストなしで ViewModel を作る。
        await Task.Run(async () =>
        {
            var tools = new ConsentToolManager();
            tools.ForceInstalled();
            var queue = new NoOpQueueService();
            var videos = new NoOpVideoManagementService { Files = ["a.mp4"] };
            var viewModel = CreateViewModel(tools, queue, videoManagement: videos);
            await viewModel.InitializeCommand.ExecuteAsync(null);
            await viewModel.LoadVideoManagementDirectoryCommand.ExecuteAsync("videos");
            viewModel.VideoManagementOutputDirectory = Path.GetTempPath();
            queue.Publish(QueueItem(DownloadQueueStatus.Completed));
            Assert.True(viewModel.ReprocessCompletedVideosCommand.CanExecute(null));
            Assert.True(viewModel.ProcessManagedVideosCommand.CanExecute(null));
            Assert.True(viewModel.ImportFilesFromOutputDirectoryCommand.CanExecute(null));

            var reprocessing = new TaskCompletionSource<int>();
            queue.ReprocessTask = reprocessing.Task;
            var reprocess = viewModel.ReprocessCompletedVideosCommand.ExecuteAsync(null);
            Assert.False(viewModel.ProcessManagedVideosCommand.CanExecute(null));
            reprocessing.SetResult(1);
            await reprocess;
            Assert.True(viewModel.ProcessManagedVideosCommand.CanExecute(null));

            var processing = new TaskCompletionSource<VideoManagementProcessingResult>();
            videos.ProcessTask = processing.Task;
            var process = viewModel.ProcessManagedVideosCommand.ExecuteAsync(null);
            Assert.False(viewModel.ReprocessCompletedVideosCommand.CanExecute(null));
            processing.SetResult(new VideoManagementProcessingResult([]));
            await process;
            Assert.True(viewModel.ReprocessCompletedVideosCommand.CanExecute(null));

            queue.Publish(QueueItem(DownloadQueueStatus.Completed), QueueItem(DownloadQueueStatus.Running));
            Assert.False(viewModel.ImportFilesFromOutputDirectoryCommand.CanExecute(null));
            queue.Publish(QueueItem(DownloadQueueStatus.Completed), QueueItem(DownloadQueueStatus.Paused));
            Assert.True(viewModel.ImportFilesFromOutputDirectoryCommand.CanExecute(null));
        });
    }

    private static DownloadQueueItem QueueItem(DownloadQueueStatus status) => new()
    {
        Id = Guid.NewGuid(),
        Title = status.ToString(),
        Options = new DownloadOptions { Url = "https://example.com/watch", OutputDirectory = "downloads" },
        Status = status,
    };

    internal static MainViewModel CreateVideoListTestViewModel(params string[] files) =>
        CreateViewModel(new ConsentToolManager(), videoManagement: new NoOpVideoManagementService { Files = files });

    private static MainViewModel CreateViewModel(
        ConsentToolManager tools,
        NoOpQueueService? queue = null,
        InMemorySettingsStore? settingsStore = null,
        NoOpVideoManagementService? videoManagement = null) => new(
            tools,
            new NoOpYtdlpService(),
            new NoOpPreviewSourceService(),
            new NoOpPreviewAnalysisService(),
            queue ?? new NoOpQueueService(),
            videoManagement ?? new NoOpVideoManagementService(),
            settingsStore ?? new InMemorySettingsStore(),
            NullLogger<MainViewModel>.Instance);

    private sealed class ConsentToolManager : IToolManager
    {
        private bool _installed;
        public int DownloadCallCount { get; private set; }
        public ToolDownloadConsent? LastConsent { get; private set; }
        public string YtdlpPath => "yt-dlp.exe";
        public string FfmpegPath => "ffmpeg.exe";
        public string FfmpegDirectory => "ffmpeg";

        public Task<IReadOnlyList<ToolStatus>> GetStatusAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ToolStatus>>
            ([
                new(ToolKind.Ytdlp, _installed, _installed ? "test" : null, null),
                new(ToolKind.Ffmpeg, _installed, _installed ? "test" : null, null),
            ]);

        public Task DownloadMissingToolsAsync(
            ToolDownloadConsent consent,
            IProgress<ToolProgress>? progress = null,
            CancellationToken ct = default)
        {
            DownloadCallCount++;
            LastConsent = consent;
            _installed = true;
            return Task.CompletedTask;
        }

        public Task<bool> UpdateYtdlpAsync(
            IProgress<ToolProgress>? progress = null,
            CancellationToken ct = default) => Task.FromResult(false);

        public void ForceInstalled() => _installed = true;
    }

    private sealed class TemporaryAppPaths(string root) : IAppPaths
    {
        public string ConfigDirectory { get; } = Path.Combine(root, "config");
        public string LocalDataDirectory { get; } = Path.Combine(root, "local");
        public string ToolsDirectory { get; } = Path.Combine(root, "tools");
        public string LogsDirectory { get; } = Path.Combine(root, "logs");
    }

    private sealed class NoOpYtdlpService : IYtdlpService
    {
        public Task<MediaInfo> FetchMediaInfoAsync(string url, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<DownloadResult> DownloadAsync(
            DownloadOptions options,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoOpPreviewSourceService : IPreviewSourceService
    {
        public Task<PreviewSourceResult> EnsureSourceAsync(
            string url,
            string formatString,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<double?> ProbeDurationSecondsAsync(
            string videoPath,
            CancellationToken ct = default) => Task.FromResult<double?>(null);
    }

    private sealed class NoOpPreviewAnalysisService : IPreviewAnalysisService
    {
        public Task<PreviewAnalysisResult> AnalyzeAsync(
            PreviewAnalysisRequest request,
            CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoOpVideoManagementService : IVideoManagementService
    {
        public IReadOnlyList<string> Files { get; set; } = [];
        public IReadOnlyList<string> ProcessedPaths { get; private set; } = [];
        public Task<VideoManagementProcessingResult>? ProcessTask { get; set; }

        public IReadOnlyList<ManagedVideoFile> ScanDirectory(string directory) =>
            Files.Select(path => new ManagedVideoFile(path, Path.GetFileName(path), 0)).ToArray();

        public Task<VideoManagementProcessingResult> ProcessAsync(
            IReadOnlyList<string> filePaths,
            VideoManagementProcessingOptions options,
            IProgress<VideoManagementProgress>? progress = null,
            CancellationToken ct = default)
        {
            ProcessedPaths = filePaths;
            return ProcessTask ?? Task.FromResult(new VideoManagementProcessingResult([]));
        }
    }

    private sealed class NoOpQueueService : IDownloadQueueService
    {
        public int LoadCallCount { get; private set; }
        public Task<int>? ReprocessTask { get; set; }
        public event EventHandler<IReadOnlyList<DownloadQueueItem>>? ItemsChanged;
        public IReadOnlyList<DownloadQueueItem> Items => [];
        public int MaxConcurrentDownloads { get; set; } = 3;

        public void Publish(params DownloadQueueItem[] items) => ItemsChanged?.Invoke(this, items);

        public Task LoadAsync(CancellationToken ct = default)
        {
            LoadCallCount++;
            ItemsChanged?.Invoke(this, []);
            return Task.CompletedTask;
        }

        public Task<Guid> EnqueueAsync(string title, DownloadOptions options, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<int> ImportCompletedFilesAsync(
            string directory,
            DownloadOptions options,
            CancellationToken ct = default) => Task.FromResult(0);
        public Task PauseAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task RetryAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpscaleCompletedToFhdAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> ReprocessCompletedVideosAsync(
            bool excludeExtraMediaStreams = false,
            CancellationToken ct = default) => ReprocessTask ?? Task.FromResult(0);
        public Task RemoveAsync(Guid id, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InMemorySettingsStore : IAppSettingsStore
    {
        private AppSettings _settings;

        public AppSettings Current => _settings;

        public InMemorySettingsStore(AppSettings? initial = null)
        {
            _settings = initial ?? new AppSettings();
        }

        public Task<AppSettings> LoadAsync(CancellationToken ct = default) => Task.FromResult(_settings);

        public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
        {
            _settings = settings;
            return Task.CompletedTask;
        }
    }

    private static HttpResponseMessage CreateBytesResponse(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes),
    };

    private static HttpResponseMessage CreateTextResponse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8),
    };

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responder(request));
    }
}
