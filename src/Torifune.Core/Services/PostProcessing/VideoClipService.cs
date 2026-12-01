using System.Globalization;
using Microsoft.Extensions.Logging;
using Torifune.Core.Services.Tools;

namespace Torifune.Core.Services.PostProcessing;

public sealed class VideoClipService(IToolManager tools, ILogger<VideoClipService> logger)
{
    private readonly MediaEncodingTools _media = new(tools, logger);

    public async Task<string> ExportAsync(string source, int? startSeconds, int? endSeconds,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(source))
        {
            throw new FileNotFoundException("元動画が見つかりません。", source);
        }
        source = Path.GetFullPath(source);
        var encoder = await _media.DetectEncoderAsync(ct).ConfigureAwait(false);
        var duration = await _media.ProbeDurationAsync(source, ct).ConfigureAwait(false);
        var length = GetClipDuration(startSeconds, endSeconds, duration);
        var directory = Path.GetDirectoryName(source)!;
        var temporary = Path.Combine(directory, $".torifune-clip-{Guid.NewGuid():N}.tmp");
        try
        {
            List<string> args =
            [
                "-hide_banner", "-loglevel", "warning", "-nostdin", "-n",
                "-ss", (startSeconds ?? 0).ToString(CultureInfo.InvariantCulture), "-i", source,
                "-t", length.TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture),
                "-map", "0:V:0", "-map", "0:a:0?", "-map_chapters", "-1",
                "-c:v", encoder, "-pix_fmt", "yuv420p", "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
            ];
            args.AddRange(encoder == "libx264" ? ["-crf", "19"] : ["-b:v", "6000k"]);
            args.AddRange(["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart",
                "-progress", "pipe:1", "-nostats", "-f", "mp4", temporary]);
            await _media.EncodeAsync(args, length, percent => progress?.Report(percent), ct).ConfigureAwait(false);
            var actual = await _media.ProbeDurationAsync(temporary, ct).ConfigureAwait(false);
            if ((length - actual).Duration() > TimeSpan.FromSeconds(0.5))
            {
                throw new InvalidOperationException("変換結果の再生時間が指定区間と一致しません。");
            }

            var stem = Path.GetFileNameWithoutExtension(source);
            for (var index = 1; ; index++)
            {
                ct.ThrowIfCancellationRequested();
                var suffix = index == 1 ? ".clip" : $".clip-{index}";
                var output = Path.Combine(directory, stem + suffix + ".mp4");
                try
                {
                    File.Move(temporary, output, overwrite: false);
                    return output;
                }
                catch (IOException) when (File.Exists(output) || Directory.Exists(output))
                {
                    // Another export may already own this name.
                }
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static TimeSpan GetClipDuration(int? startSeconds, int? endSeconds, TimeSpan duration)
    {
        if (startSeconds is null && endSeconds is null)
        {
            throw new ArgumentException("開始または終了を指定してください。");
        }
        var start = TimeSpan.FromSeconds(startSeconds ?? 0);
        var end = endSeconds.HasValue ? TimeSpan.FromSeconds(endSeconds.Value) : duration;
        if (start < TimeSpan.Zero || start >= end || end > duration)
        {
            throw new ArgumentException("動画の長さの範囲内で、開始を終了より前に指定してください。");
        }
        return end - start;
    }
}
