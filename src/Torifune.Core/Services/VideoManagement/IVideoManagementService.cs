namespace Torifune.Core.Services.VideoManagement;

public sealed record ManagedVideoFile(string FilePath, string FileName, long FileSize);

public enum VideoManagementOutputMode
{
    OverwriteSource,
    SeparateDirectory,
}

public sealed record VideoManagementProcessingOptions(
    bool NormalizeAudio,
    bool UpscaleToFhd,
    double TargetLoudnessLufs,
    double TargetLoudnessRange,
    double TargetTruePeakDb,
    VideoManagementOutputMode OutputMode = VideoManagementOutputMode.OverwriteSource,
    string? OutputDirectory = null,
    bool ExcludeExtraMediaStreams = false);

public enum VideoManagementProcessingState
{
    Processing,
    Completed,
    Failed,
}

public sealed record VideoManagementProgress(
    string FilePath,
    VideoManagementProcessingState State,
    string Message,
    int CompletedCount,
    int TotalCount);

public sealed record VideoManagementFileResult(
    string FilePath,
    bool Success,
    string? OutputPath,
    string? ErrorMessage);

public sealed record VideoManagementProcessingResult(
    IReadOnlyList<VideoManagementFileResult> Files)
{
    public int SucceededCount => Files.Count(file => file.Success);
    public int FailedCount => Files.Count(file => !file.Success);
}

public interface IVideoManagementService
{
    IReadOnlyList<ManagedVideoFile> ScanDirectory(string directory);

    Task<VideoManagementProcessingResult> ProcessAsync(
        IReadOnlyList<string> filePaths,
        VideoManagementProcessingOptions options,
        IProgress<VideoManagementProgress>? progress = null,
        CancellationToken ct = default);
}
