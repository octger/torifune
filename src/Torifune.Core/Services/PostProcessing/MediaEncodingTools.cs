using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Torifune.Core.Services.Tools;

namespace Torifune.Core.Services.PostProcessing;

internal sealed class MediaEncodingTools(IToolManager tools, ILogger logger)
{
    private string ProbePath => Path.Combine(tools.FfmpegDirectory,
        OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");

    public async Task<string> DetectEncoderAsync(CancellationToken ct)
    {
        if (!File.Exists(tools.FfmpegPath) || !File.Exists(ProbePath))
        {
            throw new FileNotFoundException("MP4変換にはTorifuneのFFmpeg / FFprobeの導入が必要です。");
        }
        var output = await RunAsync(tools.FfmpegPath, ["-hide_banner", "-encoders"],
            TimeSpan.FromSeconds(30), null, ct).ConfigureAwait(false);
        foreach (var encoder in new[] { "libx264", "libopenh264" })
        {
            if (Regex.IsMatch(output, @"^\s*V\S*\s+" + encoder + @"\s", RegexOptions.Multiline))
            {
                return encoder;
            }
        }
        throw new InvalidOperationException("FFmpegにlibx264またはlibopenh264が必要です。");
    }

    public async Task<TimeSpan> ProbeDurationAsync(string path, CancellationToken ct)
    {
        var output = await RunAsync(ProbePath,
            ["-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path],
            TimeSpan.FromSeconds(30), null, ct).ConfigureAwait(false);
        if (!double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
        {
            throw new InvalidOperationException("動画の再生時間を取得できません。");
        }
        return TimeSpan.FromSeconds(seconds);
    }

    public async Task EncodeAsync(
        IReadOnlyList<string> arguments, TimeSpan duration,
        Action<double> progress, CancellationToken ct)
    {
        var lastPercent = -1;
        await RunAsync(tools.FfmpegPath, arguments,
            TimeSpan.FromHours(2), line =>
            {
                if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) ||
                    !long.TryParse(line.AsSpan("out_time_us=".Length), CultureInfo.InvariantCulture, out var microseconds))
                {
                    return;
                }
                var percent = (int)Math.Clamp(microseconds / 1_000_000.0 / duration.TotalSeconds * 100, 0, 100);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress(percent);
                }
            }, ct).ConfigureAwait(false);
    }

    private async Task<string> RunAsync(
        string executable, IReadOnlyList<string> arguments, TimeSpan timeout,
        Action<string>? outputLine, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("メディアツールの起動に失敗しました。");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;
        var output = new StringBuilder();
        Queue<string> errors = [];
        var outputOverflow = false;
        async Task ReadOutputAsync()
        {
            while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (outputLine is not null)
                {
                    outputLine(line);
                }
                else if (output.Length < 1024 * 1024)
                {
                    output.AppendLine(line);
                }
                else
                {
                    outputOverflow = true;
                }
            }
        }
        async Task ReadErrorsAsync()
        {
            while (await process.StandardError.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                errors.Enqueue(line);
                if (errors.Count > 20)
                {
                    errors.Dequeue();
                }
            }
        }
        try
        {
            await Task.WhenAll(ReadOutputAsync(), ReadErrorsAsync(), process.WaitForExitAsync(token))
                .ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"メディア処理に失敗しました: {string.Join(" | ", errors)}");
            }
            if (outputOverflow)
            {
                throw new IOException("メディアツールの応答が上限を超えました。");
            }
            if (errors.Count > 0)
            {
                logger.LogWarning("メディア処理の警告: {Warnings}", string.Join(" | ", errors));
            }
            return output.ToString();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"メディア処理が制限時間（{timeout.TotalMinutes:0}分）を超えました。");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
