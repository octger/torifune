using Microsoft.Extensions.Logging;
using Torifune.Core.Services.PostProcessing;
using Torifune.Core.Services.Tools;

namespace Torifune.Core.Services.Transfer;

public sealed class TransferTranscoder(IToolManager tools, ILogger<TransferTranscoder> logger)
{
    private readonly MediaEncodingTools _media = new(tools, logger);

    public Task<string> DetectEncoderAsync(CancellationToken ct) => _media.DetectEncoderAsync(ct);

    public Task<TimeSpan> ProbeDurationAsync(string path, CancellationToken ct) => _media.ProbeDurationAsync(path, ct);

    public static IReadOnlyList<string> BuildArguments(
        string source, string destination, string profile, string level, string encoder)
    {
        if (profile is not ("baseline" or "main" or "high") || level is not ("3.1" or "4.0" or "4.1") ||
            encoder is not ("libx264" or "libopenh264"))
        {
            throw new ArgumentException("H.264のprofile、level、encoderの指定が不正です。");
        }
        List<string> arguments =
        [
            "-hide_banner", "-loglevel", "warning", "-nostdin", "-n", "-i", source,
            "-map", "0:v:0", "-map", "0:a:0?", "-map_metadata", "0",
            "-c:v", encoder,
            "-profile:v", encoder == "libopenh264" && profile == "baseline" ? "constrained_baseline" : profile,
            "-level:v", level,
            "-vf", "scale=w='min(1280,iw)':h='min(720,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2",
            "-fpsmax", "30", "-pix_fmt", "yuv420p", "-maxrate", "5000k", "-bufsize", "10000k",
        ];
        arguments.AddRange(encoder == "libx264"
            ? ["-preset", "medium", "-crf", "23", "-x264-params", "ref=3"]
            : ["-b:v", "3000k"]);
        arguments.AddRange([
            "-c:a", "aac", "-b:a", "192k", "-ar", "44100", "-ac", "2",
            "-movflags", "+faststart", "-progress", "pipe:1", "-nostats", "-f", "mp4", destination,
        ]);
        return arguments.AsReadOnly();
    }

    public async Task ConvertAsync(
        string source, string temporaryDestination, RandomTransferOptions options, string encoder,
        Action<double> progress, CancellationToken ct)
    {
        var duration = await ProbeDurationAsync(source, ct).ConfigureAwait(false);
        await _media.EncodeAsync(BuildArguments(source, temporaryDestination, options.VideoProfile, options.VideoLevel, encoder),
            duration, progress, ct).ConfigureAwait(false);
        MediaOutputIntegrity.ValidateDuration(duration,
            await ProbeDurationAsync(temporaryDestination, ct).ConfigureAwait(false));
    }
}
