using Microsoft.Extensions.Logging;
using Torifune.Core.Services.Normalization;
using Torifune.Core.Services.PostProcessing;

namespace Torifune.Core.Services.VideoManagement;

public sealed class VideoManagementService : IVideoManagementService
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".flv",
        ".mpg", ".mpeg", ".ts", ".mts", ".m2ts", ".vob", ".3gp", ".ogv",
    };

    private readonly IMediaPostProcessingService _postProcessing;
    private readonly ILogger<VideoManagementService> _logger;

    public VideoManagementService(
        IMediaPostProcessingService postProcessing,
        ILogger<VideoManagementService> logger)
    {
        _postProcessing = postProcessing;
        _logger = logger;
    }

    public IReadOnlyList<ManagedVideoFile> ScanDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"動画フォルダが見つかりません: {directory}");
        }

        return Directory
            .EnumerateFiles(Path.GetFullPath(directory), "*", SearchOption.TopDirectoryOnly)
            .Where(IsVideoFile)
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .Select(path => new ManagedVideoFile(
                path,
                Path.GetFileName(path),
                new FileInfo(path).Length))
            .ToArray();
    }

    public async Task<VideoManagementProcessingResult> ProcessAsync(
        IReadOnlyList<string> filePaths,
        VideoManagementProcessingOptions options,
        IProgress<VideoManagementProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!options.NormalizeAudio && !options.UpscaleToFhd && !options.ExcludeExtraMediaStreams)
        {
            throw new ArgumentException(
            "音声ノーマライズ、FHDアップスケール、またはマルチストリームなしを選択してください。",
                nameof(options));
        }

        var separateOutputDirectory = ResolveSeparateOutputDirectory(options);

        var results = new List<VideoManagementFileResult>(filePaths.Count);
        for (var index = 0; index < filePaths.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var filePath = filePaths[index];
            progress?.Report(new VideoManagementProgress(
                filePath,
                VideoManagementProcessingState.Processing,
                "再変換中...",
                index,
                filePaths.Count));

            string? workDirectory = null;
            try
            {
                if (!File.Exists(filePath))
                {
                    throw new FileNotFoundException("動画ファイルが見つかりません。", filePath);
                }

                var processingPath = filePath;
                if (separateOutputDirectory is not null)
                {
                    var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath));
                    if (PathsEqual(sourceDirectory, separateOutputDirectory))
                    {
                        throw new InvalidOperationException(
                            "別フォルダ出力には元ファイルと異なるフォルダを指定してください。");
                    }

                    var expectedOutputPath = Path.Combine(
                        separateOutputDirectory,
                        Path.GetFileName(filePath));
                    if (File.Exists(expectedOutputPath))
                    {
                        throw new IOException($"出力先に同名ファイルが既に存在します: {expectedOutputPath}");
                    }

                    workDirectory = Path.Combine(
                        separateOutputDirectory,
                        $".torifune-video-management-{Guid.NewGuid():N}");
                    Directory.CreateDirectory(workDirectory);
                    processingPath = Path.Combine(workDirectory, Path.GetFileName(filePath));
                    await CopyFileAsync(filePath, processingPath, ct).ConfigureAwait(false);
                }

                var processingProgress = new InlineProgress<MediaPostProcessingProgress>(value =>
                    progress?.Report(new VideoManagementProgress(
                        filePath,
                        VideoManagementProcessingState.Processing,
                        value.Message,
                        index,
                        filePaths.Count)));
                var result = await _postProcessing.ProcessAsync(
                    processingPath,
                        new MediaPostProcessingOptions(
                            options.NormalizeAudio,
                            options.UpscaleToFhd,
                            options.TargetLoudnessLufs,
                            options.TargetLoudnessRange,
                            options.TargetTruePeakDb,
                            NormalizationMode: AudioNormalizationMode.LightReNormalize,
                            ExcludeExtraMediaStreams: options.ExcludeExtraMediaStreams),
                        processingProgress,
                        ct)
                    .ConfigureAwait(false);
                var outputPath = result.OutputPath;
                if (separateOutputDirectory is not null)
                {
                    var resultDirectory = Path.GetDirectoryName(Path.GetFullPath(result.OutputPath));
                    if (!PathsEqual(resultDirectory, workDirectory))
                    {
                        throw new InvalidOperationException("再変換結果が作業フォルダ外へ出力されました。");
                    }

                    outputPath = Path.Combine(
                        separateOutputDirectory,
                        Path.GetFileName(result.OutputPath));
                    if (File.Exists(outputPath))
                    {
                        throw new IOException($"出力先に同名ファイルが既に存在します: {outputPath}");
                    }
                    File.Move(result.OutputPath, outputPath);
                }
                results.Add(new VideoManagementFileResult(
                    filePath,
                    Success: true,
                    outputPath,
                    ErrorMessage: null));
                progress?.Report(new VideoManagementProgress(
                    filePath,
                    VideoManagementProcessingState.Completed,
                    BuildCompletedMessage(result),
                    index + 1,
                    filePaths.Count));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "動画管理の再変換に失敗: {Path}", filePath);
                results.Add(new VideoManagementFileResult(
                    filePath,
                    Success: false,
                    OutputPath: null,
                    ex.Message));
                progress?.Report(new VideoManagementProgress(
                    filePath,
                    VideoManagementProcessingState.Failed,
                    ex.Message,
                    index + 1,
                    filePaths.Count));
            }
            finally
            {
                if (workDirectory is not null && Directory.Exists(workDirectory))
                {
                    try
                    {
                        Directory.Delete(workDirectory, recursive: true);
                    }
                    catch (IOException ex)
                    {
                        _logger.LogWarning(ex, "動画管理の作業フォルダ削除に失敗: {Path}", workDirectory);
                    }
                }
            }
        }

        return new VideoManagementProcessingResult(results);
    }

    private static string? ResolveSeparateOutputDirectory(VideoManagementProcessingOptions options)
    {
        if (options.OutputMode == VideoManagementOutputMode.OverwriteSource)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            throw new ArgumentException("別フォルダ出力の保存先を指定してください。", nameof(options));
        }

        var outputDirectory = Path.GetFullPath(options.OutputDirectory);
        if (!Directory.Exists(outputDirectory))
        {
            throw new DirectoryNotFoundException($"出力先フォルダが見つかりません: {outputDirectory}");
        }
        return outputDirectory;
    }

    private static bool PathsEqual(string? first, string? second) =>
        string.Equals(
            first?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            second?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static async Task CopyFileAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await source.CopyToAsync(destination, bufferSize, ct).ConfigureAwait(false);
        await destination.FlushAsync(ct).ConfigureAwait(false);
    }

    private static bool IsVideoFile(string path) =>
        VideoExtensions.Contains(Path.GetExtension(path)) && !MediaWorkFiles.IsWorkFile(path);

    private static string BuildCompletedMessage(MediaPostProcessingResult result) =>
        (result.WasNormalized, result.WasUpscaled) switch
        {
            (true, true) => "音声ノーマライズとFHDアップスケールが完了しました。",
            (true, false) => "音声ノーマライズが完了しました。",
            (false, true) => "FHDアップスケールが完了しました。",
            _ => "再変換の対象外でした。",
        };

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
