using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Torifune.Core.Services.Normalization;
using Torifune.Core.Services.Tools;

namespace Torifune.Core.Services.PostProcessing;

public sealed class MediaPostProcessingService : IMediaPostProcessingService
{
    private const int TargetWidth = 1920;
    private const int TargetHeight = 1080;
    // 長い動画や低速なPCでも完走できるよう、総時間ではなく進捗が止まっている時間で打ち切る。
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(10);
    private readonly IToolManager _tools;
    private readonly IAudioNormalizationService _audioNormalization;
    private readonly ILogger<MediaPostProcessingService> _logger;

    public MediaPostProcessingService(
        IToolManager tools,
        IAudioNormalizationService audioNormalization,
        ILogger<MediaPostProcessingService> logger)
    {
        _tools = tools;
        _audioNormalization = audioNormalization;
        _logger = logger;
    }

    public async Task<MediaPostProcessingResult> ProcessAsync(
        string mediaPath,
        MediaPostProcessingOptions options,
        IProgress<MediaPostProcessingProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(mediaPath))
        {
            throw new FileNotFoundException("後処理対象ファイルが見つかりません。", mediaPath);
        }

        using var gate = await MediaFileGate
            .EnterAsync(
                mediaPath,
                () => progress?.Report(new MediaPostProcessingProgress(
                    "同じ動画の別の処理が終わるのを待っています...",
                    IsUpscaling: false)),
                ct)
            .ConfigureAwait(false);
        return await ProcessCoreAsync(mediaPath, options, progress, ct).ConfigureAwait(false);
    }

    private async Task<MediaPostProcessingResult> ProcessCoreAsync(
        string mediaPath,
        MediaPostProcessingOptions options,
        IProgress<MediaPostProcessingProgress>? progress,
        CancellationToken ct)
    {
        // 待っている間に先の処理が元ファイルを置き換えることがある。
        if (!File.Exists(mediaPath))
        {
            throw new FileNotFoundException("後処理対象ファイルが見つかりません。", mediaPath);
        }

        var media = await ProbeAsync(mediaPath, ct).ConfigureAwait(false);
        var needsUpscale = options.UpscaleToFhd &&
                           media.VideoWidth is { } width &&
                           media.VideoHeight is { } height &&
                           ShouldUpscaleToFhd(width, height);

        if (!needsUpscale)
        {
            var normalized = false;
            if (options.NormalizeAudio && media.HasAudio)
            {
                var normalizationOptions = new AudioNormalizationOptions(
                    options.TargetLoudnessLufs,
                    options.TargetLoudnessRange,
                    options.TargetTruePeakDb,
                    options.AudioBitrateKbps,
                    options.NormalizeStartTimeSeconds,
                    options.NormalizeEndTimeSeconds,
                    options.NormalizationMode);
                var normalizationProgress = new InlineProgress<AudioNormalizationProgress>(value =>
                    progress?.Report(new MediaPostProcessingProgress(value.Message, IsUpscaling: false)));
                normalized = await _audioNormalization
                    .NormalizeAsync(mediaPath, normalizationOptions, normalizationProgress, ct)
                    .ConfigureAwait(false);
            }

            if (options.ExcludeExtraMediaStreams)
            {
                progress?.Report(new MediaPostProcessingProgress(
                    "追加メディアストリームを除外しています...",
                    IsUpscaling: false));
                await RemuxPrimaryStreamsAsync(mediaPath, media.Duration, ct)
                    .ConfigureAwait(false);
            }

            var finalMedia = await ProbeAsync(mediaPath, ct).ConfigureAwait(false);
            return new MediaPostProcessingResult(
                mediaPath,
                normalized,
                WasUpscaled: false,
                finalMedia.VideoWidth,
                finalMedia.VideoHeight,
                finalMedia.VideoCodec,
                finalMedia.AudioCodec,
                finalMedia.AudioBitrate,
                finalMedia.AudioSampleRate);
        }

        var normalizeAudio = options.NormalizeAudio && media.HasAudio;
        progress?.Report(new MediaPostProcessingProgress(
            normalizeAudio
                ? "音量解析とFHD変換を準備しています..."
                : "FHD変換を準備しています...",
            IsUpscaling: true));

        LoudnormMeasurement? measurement = null;
        AudioNormalizationOptions? normalization = null;
        if (normalizeAudio)
        {
            normalization = new AudioNormalizationOptions(
                options.TargetLoudnessLufs,
                options.TargetLoudnessRange,
                options.TargetTruePeakDb,
                options.AudioBitrateKbps,
                options.NormalizeStartTimeSeconds,
                options.NormalizeEndTimeSeconds,
                options.NormalizationMode);
            var analysis = await RunFfmpegAsync(
                [
                    "-hide_banner", "-nostats", "-i", mediaPath,
                    "-map", "0:a:0",
                    "-af", AudioNormalizationService.BuildAnalysisFilter(normalization),
                    "-f", "null", "-",
                ],
                media.Duration,
                percent => progress?.Report(new MediaPostProcessingProgress(
                    $"FHD変換前に音量を解析中... {percent}%", IsUpscaling: true)),
                ct).ConfigureAwait(false);
            if (analysis.ExitCode != 0)
            {
                throw new AudioNormalizationException(
                    "FHD変換前の音量解析に失敗しました。" + SummarizeError(analysis.StandardError));
            }

            measurement = LoudnormMeasurement.Parse(analysis.StandardError);
            if (!measurement.IsMeasurable)
            {
                _logger.LogInformation("音量を測定できない（無音の）ため正規化を省略: {Path}", mediaPath);
                normalizeAudio = false;
                normalization = null;
                measurement = null;
            }
        }

        var outputPath = ResolveOutputPath(mediaPath);
        var isInPlace = string.Equals(outputPath, mediaPath, StringComparison.OrdinalIgnoreCase);
        var tempPath = BuildTempPath(outputPath);
        try
        {
            var conversionMessage = normalizeAudio ? "FHD変換と音声正規化を実行中..." : "FHD変換を実行中...";
            progress?.Report(new MediaPostProcessingProgress(conversionMessage, IsUpscaling: true));

            var arguments = BuildConversionArguments(
                mediaPath,
                tempPath,
                media.HasAudio,
                normalization,
                measurement,
                media.AudioSampleRate,
                ShouldReencodeAudioForContainer(mediaPath, outputPath));
            var conversion = await RunFfmpegAsync(
                arguments,
                media.Duration,
                percent => progress?.Report(new MediaPostProcessingProgress(
                    $"{conversionMessage} {percent}%", IsUpscaling: true)),
                ct).ConfigureAwait(false);
            if (conversion.ExitCode != 0 || !File.Exists(tempPath))
            {
                throw new InvalidOperationException(
                    "FHD変換済みファイルの生成に失敗しました。" + SummarizeError(conversion.StandardError));
            }
            LogFfmpegWarnings("FHD変換", conversion.StandardError);

            var converted = await ProbeAsync(tempPath, ct).ConfigureAwait(false);
            MediaOutputIntegrity.ValidateDuration(media.Duration, converted.Duration);
            if (converted.VideoWidth != TargetWidth || converted.VideoHeight != TargetHeight)
            {
                throw new InvalidOperationException(
                    $"FHD変換後の解像度が不正です: {converted.VideoWidth}x{converted.VideoHeight}");
            }

            File.Move(tempPath, outputPath, overwrite: isInPlace);
            if (!isInPlace && File.Exists(mediaPath))
            {
                File.Delete(mediaPath);
            }

            progress?.Report(new MediaPostProcessingProgress("FHD変換が完了しました。", IsUpscaling: true));
            return new MediaPostProcessingResult(
                outputPath,
                normalizeAudio,
                WasUpscaled: true,
                TargetWidth,
                TargetHeight,
                converted.VideoCodec,
                converted.AudioCodec,
                converted.AudioBitrate,
                converted.AudioSampleRate);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "FHD変換一時ファイルの削除に失敗: {Path}", tempPath);
                }
            }
        }
    }

    private async Task RemuxPrimaryStreamsAsync(
        string mediaPath,
        TimeSpan? inputDuration,
        CancellationToken ct)
    {
        var extension = Path.GetExtension(mediaPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            throw new InvalidOperationException("追加ストリーム除外の出力コンテナを判定できません。");
        }

        var tempPath = Path.Combine(
            Path.GetDirectoryName(mediaPath)!,
            Path.GetFileNameWithoutExtension(mediaPath) + ".torifune-primary-streams" + extension);

        try
        {
            var remux = await RunFfmpegAsync(
                BuildPrimaryStreamRemuxArguments(mediaPath, tempPath),
                inputDuration,
                onPercent: null,
                ct).ConfigureAwait(false);
            if (remux.ExitCode != 0 || !File.Exists(tempPath))
            {
                throw new InvalidOperationException(
                    "追加ストリーム除外済みファイルの生成に失敗しました。" + SummarizeError(remux.StandardError));
            }
            LogFfmpegWarnings("追加ストリーム除外", remux.StandardError);

            var remuxed = await ProbeAsync(tempPath, ct).ConfigureAwait(false);
            MediaOutputIntegrity.ValidateDuration(inputDuration, remuxed.Duration);
            File.Move(tempPath, mediaPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "追加ストリーム除外一時ファイルの削除に失敗: {Path}", tempPath);
                }
            }
        }
    }

    public static bool ShouldUpscaleToFhd(int width, int height) =>
        width > 0 && height > 0 &&
        (width < TargetWidth || height < TargetHeight) &&
        !(width >= TargetWidth && height >= TargetHeight);

    private static IReadOnlyList<string> BuildConversionArguments(
        string inputPath,
        string outputPath,
        bool hasAudio,
        AudioNormalizationOptions? normalization,
        LoudnormMeasurement? measurement,
        int? inputSampleRate,
        bool reencodeAudioForContainer)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-i", inputPath,
            "-map", "0:V:0",
        };
        if (hasAudio)
        {
            args.AddRange(["-map", "0:a:0?"]);
        }
        args.AddRange([
            "-map_metadata", "0",
            "-map_chapters", "0",
            "-c:v", "libx264",
            "-preset", "medium",
            "-crf", "19",
            "-pix_fmt", "yuv420p",
            "-vf", "scale=1920:1080:force_original_aspect_ratio=decrease:flags=lanczos,pad=1920:1080:(ow-iw)/2:(oh-ih)/2:black,setsar=1",
        ]);

        if (hasAudio && normalization is not null && measurement is not null)
        {
            args.AddRange([
                "-c:a", "aac",
                "-b:a", $"{normalization.AudioBitrateKbps}k",
                "-ar", ResolveOutputSampleRate(inputSampleRate).ToString(CultureInfo.InvariantCulture),
                "-af", AudioNormalizationService.BuildApplyFilter(normalization, measurement),
            ]);
        }
        else if (hasAudio && reencodeAudioForContainer)
        {
            args.AddRange([
                "-c:a", "aac",
                "-b:a", "192k",
                "-ar", ResolveOutputSampleRate(inputSampleRate).ToString(CultureInfo.InvariantCulture),
            ]);
        }
        else if (hasAudio)
        {
            args.AddRange(["-c:a", "copy"]);
        }

        var extension = Path.GetExtension(outputPath);
        if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m4v", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mov", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-movflags", "+faststart"]);
        }
        args.Add(outputPath);
        return args;
    }

    internal static IReadOnlyList<string> BuildPrimaryStreamRemuxArguments(
        string inputPath,
        string outputPath)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-i", inputPath,
            "-map", "0:V:0?",
            "-map", "0:a:0?",
            "-map_metadata", "0",
            "-map_chapters", "0",
            "-c", "copy",
            "-max_muxing_queue_size", "4096",
        };

        var extension = Path.GetExtension(outputPath);
        if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m4v", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mov", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(["-movflags", "+faststart"]);
        }

        args.Add(outputPath);
        return args;
    }

    private async Task<MediaProbe> ProbeAsync(string mediaPath, CancellationToken ct)
    {
        var ffprobePath = Path.Combine(
            _tools.FfmpegDirectory,
            OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(ffprobePath))
        {
            throw new FileNotFoundException("FFprobe が見つかりません。", ffprobePath);
        }

        var psi = new ProcessStartInfo(ffprobePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[]
                 {
                     "-v", "error",
                     "-print_format", "json",
                     "-show_streams",
                     "-show_format",
                     mediaPath,
                 })
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("FFprobe の起動に失敗しました。");
        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("メディア情報の取得に失敗しました。" + SummarizeError(stderr));
            }

            using var document = JsonDocument.Parse(stdout);
            var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            // カバー画像（attached_pic）は映像として扱わない。FFmpeg の 0:V と同じ選び方にする。
            var video = streams.FirstOrDefault(stream =>
                GetString(stream, "codec_type") == "video" && !IsAttachedPicture(stream));
            var audio = streams.FirstOrDefault(stream => GetString(stream, "codec_type") == "audio");
            return new MediaProbe(
                GetInt(video, "width"),
                GetInt(video, "height"),
                GetString(video, "codec_name"),
                audio.ValueKind == JsonValueKind.Object,
                GetString(audio, "codec_name"),
                GetLong(audio, "bit_rate"),
                GetInt(audio, "sample_rate"),
                document.RootElement.TryGetProperty("format", out var format)
                    ? GetTimeSpan(format, "duration")
                    : null);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
    }

    private async Task<ProcessResult> RunFfmpegAsync(
        IReadOnlyList<string> arguments,
        TimeSpan? duration,
        Action<int>? onPercent,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(_tools.FfmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in (string[])["-progress", "pipe:1", .. arguments])
        {
            psi.ArgumentList.Add(argument);
        }

        _logger.LogDebug("FFmpeg media post-processing: {Arguments}", string.Join(' ', arguments));
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("FFmpeg の起動に失敗しました。");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(StallTimeout);
        try
        {
            var progressTask = ReadProgressAsync(
                process.StandardOutput,
                duration,
                () => timeoutCts.CancelAfter(StallTimeout),
                onPercent,
                timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await progressTask.ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, await stderrTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException(
                $"FFmpegの処理が{StallTimeout.TotalMinutes:0}分間進まなかったため終了しました。");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }
    }

    private static async Task ReadProgressAsync(
        StreamReader reader,
        TimeSpan? duration,
        Action onAdvanced,
        Action<int>? onPercent,
        CancellationToken ct)
    {
        const string key = "out_time_us=";
        long lastPosition = 0;
        var lastPercent = -1;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith(key, StringComparison.Ordinal) ||
                !long.TryParse(line.AsSpan(key.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var position) ||
                position <= lastPosition)
            {
                continue;
            }

            lastPosition = position;
            onAdvanced();
            if (duration is not { TotalSeconds: > 0 } total)
            {
                continue;
            }

            var percent = (int)Math.Clamp(position / 1_000_000.0 / total.TotalSeconds * 100, 0, 100);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                onPercent?.Invoke(percent);
            }
        }
    }

    private static string ResolveOutputPath(string mediaPath)
    {
        var extension = Path.GetExtension(mediaPath);
        if (extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m4v", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            return mediaPath;
        }

        // 既存の同名ファイル（別の元動画から作った .fhd.mp4 など）は上書きしない。
        var directory = Path.GetDirectoryName(mediaPath)!;
        var stem = Path.GetFileNameWithoutExtension(mediaPath);
        for (var index = 1; ; index++)
        {
            var suffix = index == 1 ? ".fhd" : $".fhd-{index}";
            var candidate = Path.Combine(directory, stem + suffix + ".mp4");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static string BuildTempPath(string outputPath) => Path.Combine(
        Path.GetDirectoryName(outputPath)!,
        Path.GetFileNameWithoutExtension(outputPath) + ".torifune-fhd" + Path.GetExtension(outputPath));

    private static int ResolveOutputSampleRate(int? inputSampleRate) =>
        inputSampleRate is >= 48000 ? 48000 : 44100;

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var disposition) &&
        GetInt(disposition, "attached_pic") == 1;

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
            ? property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString()
            : null;

    private static int? GetInt(JsonElement element, string name) =>
        int.TryParse(GetString(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static long? GetLong(JsonElement element, string name) =>
        long.TryParse(GetString(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static TimeSpan? GetTimeSpan(JsonElement element, string name) =>
        double.TryParse(GetString(element, name), NumberStyles.Any, CultureInfo.InvariantCulture, out var seconds) &&
        seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static bool ShouldReencodeAudioForContainer(string inputPath, string outputPath) =>
        !string.Equals(Path.GetExtension(inputPath), Path.GetExtension(outputPath), StringComparison.OrdinalIgnoreCase) &&
        Path.GetExtension(outputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static string SummarizeError(string stderr)
    {
        var line = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .LastOrDefault();
        return line is null ? string.Empty : $" ({line})";
    }

    private void LogFfmpegWarnings(string operation, string standardError)
    {
        if (MediaOutputIntegrity.SummarizeWarnings(standardError) is { } warnings)
        {
            _logger.LogWarning("FFmpeg {Operation} warning: {Warnings}", operation, warnings);
        }
    }

    private sealed record MediaProbe(
        int? VideoWidth,
        int? VideoHeight,
        string? VideoCodec,
        bool HasAudio,
        string? AudioCodec,
        long? AudioBitrate,
        int? AudioSampleRate,
        TimeSpan? Duration);

    private sealed record ProcessResult(int ExitCode, string StandardError);

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
