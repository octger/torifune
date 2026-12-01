using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Services.Normalization;
using Torifune.Core.Services.PostProcessing;
using Torifune.Core.Services.VideoManagement;

namespace Torifune.Core.Tests;

public sealed class VideoManagementServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void 指定フォルダ直下の動画だけを読み込む()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "video.mp4"), "video");
        File.WriteAllText(Path.Combine(_root, "movie.MKV"), "video");
        File.WriteAllText(Path.Combine(_root, "audio.mp3"), "audio");
        File.WriteAllText(Path.Combine(_root, "work.torifune-fhd.mp4"), "temp");
        File.WriteAllText(Path.Combine(_root, "work.torifune-primary-streams.mkv"), "temp");
        File.WriteAllText(Path.Combine(_root, "download.f137.mp4"), "video part");
        File.WriteAllText(Path.Combine(_root, "download.f251-drc.webm"), "audio part");
        File.WriteAllText(Path.Combine(_root, "download.temp.mp4"), "merging");
        var child = Path.Combine(_root, "child");
        Directory.CreateDirectory(child);
        File.WriteAllText(Path.Combine(child, "nested.mp4"), "video");
        var service = CreateService(new RecordingPostProcessingService());

        var files = service.ScanDirectory(_root);

        Assert.Equal(2, files.Count);
        Assert.Contains(files, file => file.FileName == "video.mp4");
        Assert.Contains(files, file => file.FileName == "movie.MKV");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task 指定した再変換オプションを全動画へ適用する(
        bool normalizeAudio,
        bool upscaleToFhd)
    {
        Directory.CreateDirectory(_root);
        var first = Path.Combine(_root, "first.mp4");
        var second = Path.Combine(_root, "second.mkv");
        File.WriteAllText(first, "video");
        File.WriteAllText(second, "video");
        var postProcessing = new RecordingPostProcessingService();
        var service = CreateService(postProcessing);

        var result = await service.ProcessAsync(
            [first, second],
            new VideoManagementProcessingOptions(
                normalizeAudio,
                upscaleToFhd,
                -14,
                9,
                -1));

        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);
        Assert.All(postProcessing.Calls, call =>
        {
            Assert.Equal(normalizeAudio, call.Options.NormalizeAudio);
            Assert.Equal(upscaleToFhd, call.Options.UpscaleToFhd);
            Assert.Equal(AudioNormalizationMode.LightReNormalize, call.Options.NormalizationMode);
        });
    }

    [Fact]
    public async Task 一件失敗しても残りの動画を処理する()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Combine(_root, "first.mp4");
        var second = Path.Combine(_root, "second.mp4");
        File.WriteAllText(first, "video");
        File.WriteAllText(second, "video");
        var postProcessing = new RecordingPostProcessingService(first);
        var service = CreateService(postProcessing);

        var result = await service.ProcessAsync(
            [first, second],
            new VideoManagementProcessingOptions(true, true, -14, 9, -1));

        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(2, postProcessing.Calls.Count);
    }

    [Fact]
    public async Task マルチストリームなしだけでも動画を処理する()
    {
        Directory.CreateDirectory(_root);
        var sourcePath = Path.Combine(_root, "video.mp4");
        File.WriteAllText(sourcePath, "video");
        var postProcessing = new RecordingPostProcessingService();
        var service = CreateService(postProcessing);

        var result = await service.ProcessAsync(
            [sourcePath],
            new VideoManagementProcessingOptions(
                false,
                false,
                -14,
                9,
                -1,
                ExcludeExtraMediaStreams: true));

        Assert.Equal(1, result.SucceededCount);
        var call = Assert.Single(postProcessing.Calls);
        Assert.False(call.Options.NormalizeAudio);
        Assert.False(call.Options.UpscaleToFhd);
        Assert.True(call.Options.ExcludeExtraMediaStreams);
    }

    [Fact]
    public async Task 別フォルダ出力では元ファイルを変更しない()
    {
        var sourceDirectory = Path.Combine(_root, "source");
        var outputDirectory = Path.Combine(_root, "output");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(outputDirectory);
        var sourcePath = Path.Combine(sourceDirectory, "video.mp4");
        await File.WriteAllTextAsync(sourcePath, "original");
        var postProcessing = new RecordingPostProcessingService(rewriteContent: "converted");
        var service = CreateService(postProcessing);

        var result = await service.ProcessAsync(
            [sourcePath],
            new VideoManagementProcessingOptions(
                true,
                true,
                -14,
                9,
                -1,
                VideoManagementOutputMode.SeparateDirectory,
                outputDirectory));

        Assert.Equal(1, result.SucceededCount);
        Assert.Equal("original", await File.ReadAllTextAsync(sourcePath));
        Assert.Equal("converted", await File.ReadAllTextAsync(Path.Combine(outputDirectory, "video.mp4")));
        Assert.NotEqual(sourcePath, Assert.Single(postProcessing.Calls).Path);
        Assert.Empty(Directory.EnumerateDirectories(outputDirectory));
    }

    [Fact]
    public async Task 別フォルダに同名ファイルがある場合は上書きしない()
    {
        var sourceDirectory = Path.Combine(_root, "source");
        var outputDirectory = Path.Combine(_root, "output");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(outputDirectory);
        var sourcePath = Path.Combine(sourceDirectory, "video.mp4");
        var outputPath = Path.Combine(outputDirectory, "video.mp4");
        await File.WriteAllTextAsync(sourcePath, "original");
        await File.WriteAllTextAsync(outputPath, "existing");
        var postProcessing = new RecordingPostProcessingService(rewriteContent: "converted");
        var service = CreateService(postProcessing);

        var result = await service.ProcessAsync(
            [sourcePath],
            new VideoManagementProcessingOptions(
                true,
                false,
                -14,
                9,
                -1,
                VideoManagementOutputMode.SeparateDirectory,
                outputDirectory));

        Assert.Equal(1, result.FailedCount);
        Assert.Equal("original", await File.ReadAllTextAsync(sourcePath));
        Assert.Equal("existing", await File.ReadAllTextAsync(outputPath));
        Assert.Empty(postProcessing.Calls);
    }

    [Fact]
    public async Task 別フォルダ変換の失敗時は原本を保持して作業コピーを削除する()
    {
        var sourceDirectory = Path.Combine(_root, "source");
        var outputDirectory = Path.Combine(_root, "output");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(outputDirectory);
        var sourcePath = Path.Combine(sourceDirectory, "video.mp4");
        await File.WriteAllTextAsync(sourcePath, "original");
        var service = CreateService(new RecordingPostProcessingService(sourcePath));

        var result = await service.ProcessAsync(
            [sourcePath],
            new VideoManagementProcessingOptions(
                true,
                true,
                -14,
                9,
                -1,
                VideoManagementOutputMode.SeparateDirectory,
                outputDirectory));

        Assert.Equal(1, result.FailedCount);
        Assert.Equal("original", await File.ReadAllTextAsync(sourcePath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outputDirectory));
    }

    private static VideoManagementService CreateService(IMediaPostProcessingService postProcessing) =>
        new(postProcessing, NullLogger<VideoManagementService>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class RecordingPostProcessingService(
        string? failingPath = null,
        string? rewriteContent = null) : IMediaPostProcessingService
    {
        public List<(string Path, MediaPostProcessingOptions Options)> Calls { get; } = [];

        public Task<MediaPostProcessingResult> ProcessAsync(
            string mediaPath,
            MediaPostProcessingOptions options,
            IProgress<MediaPostProcessingProgress>? progress = null,
            CancellationToken ct = default)
        {
            Calls.Add((mediaPath, options));
            if (failingPath is not null &&
                string.Equals(
                    Path.GetFileName(mediaPath),
                    Path.GetFileName(failingPath),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("conversion failed");
            }
            if (rewriteContent is not null)
            {
                File.WriteAllText(mediaPath, rewriteContent);
            }

            return Task.FromResult(new MediaPostProcessingResult(
                mediaPath,
                options.NormalizeAudio,
                options.UpscaleToFhd,
                1920,
                1080));
        }
    }
}
