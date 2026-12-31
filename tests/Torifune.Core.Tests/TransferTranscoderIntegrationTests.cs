using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Torifune.Core.Services.Transfer;
using static Torifune.Core.Tests.MediaToolTestProcess;

namespace Torifune.Core.Tests;

public sealed class TransferTranscoderIntegrationTests
{
    [FfmpegFact]
    public async Task 実動画をPythonなしでカーナビ互換MP4へ変換する()
    {
        await using var environment = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var source = await CreateVideoAsync(environment, 1);
        var originalSize = new FileInfo(source).Length;
        var plan = await environment.Service.PreviewAsync(environment.Options with { Transcode = true });
        Assert.EndsWith(".mp4", plan.Entries[0].Destination);
        var result = await environment.Service.ExecuteAsync(plan);
        Assert.Equal(1, result.TranscodedCount);
        Assert.Equal(originalSize, new FileInfo(source).Length);

        var probe = Path.Combine(environment.FfmpegDirectory, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        var output = await RunAsync(probe, [
            "-v", "error", "-show_streams", "-show_format", "-of", "json", plan.Entries[0].Destination,
        ]);
        using var document = JsonDocument.Parse(output);
        var streams = document.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var video = Assert.Single(streams, stream => stream.GetProperty("codec_type").GetString() == "video");
        var audio = Assert.Single(streams, stream => stream.GetProperty("codec_type").GetString() == "audio");
        Assert.Equal("h264", video.GetProperty("codec_name").GetString());
        Assert.Equal("Main", video.GetProperty("profile").GetString());
        Assert.Equal(31, video.GetProperty("level").GetInt32());
        Assert.Equal(1280, video.GetProperty("width").GetInt32());
        Assert.Equal(720, video.GetProperty("height").GetInt32());
        Assert.Equal("yuv420p", video.GetProperty("pix_fmt").GetString());
        var rate = video.GetProperty("avg_frame_rate").GetString()!.Split('/');
        Assert.InRange(double.Parse(rate[0], CultureInfo.InvariantCulture) / double.Parse(rate[1], CultureInfo.InvariantCulture), 1, 30);
        Assert.Equal("aac", audio.GetProperty("codec_name").GetString());
        Assert.Equal("LC", audio.GetProperty("profile").GetString());
        Assert.Equal("44100", audio.GetProperty("sample_rate").GetString());
        Assert.Equal(2, audio.GetProperty("channels").GetInt32());
        Assert.InRange(double.Parse(document.RootElement.GetProperty("format").GetProperty("duration").GetString()!,
            CultureInfo.InvariantCulture), 0.9, 1.2);
    }

    [FfmpegFact]
    public async Task 変換プロセスを中止して一時ファイルを除去する()
    {
        await using var environment = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var source = await CreateVideoAsync(environment, 4);
        var plan = await environment.Service.PreviewAsync(environment.Options with { Transcode = true });
        using var cts = new CancellationTokenSource();
        var progress = new CancelProgress(cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            environment.Service.ExecuteAsync(plan, progress: progress, ct: cts.Token));
        Assert.True(File.Exists(source));
        Assert.Empty(Directory.GetFiles(environment.Destination));
        Assert.Contains("CANCELLED", await File.ReadAllTextAsync(environment.Service.LastReportPath!));
    }

    [FfmpegFact]
    public async Task 壊れた入力は全消去より前に検出する()
    {
        await using var environment = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        environment.SourceFile("broken.mp4");
        var old = environment.DestinationFile("old.mp4");
        await Assert.ThrowsAsync<InvalidOperationException>(() => environment.Service.PreviewAsync(
            environment.Options with { Transcode = true, ResetWhenNewFilesExist = true }));
        Assert.True(File.Exists(old));
    }

    private static async Task<string> CreateVideoAsync(TransferTestEnvironment environment, int seconds)
    {
        var source = Path.Combine(environment.Source, "sample - Artist [1234567890].mov");
        await RunAsync(environment.FfmpegPath, [
            "-hide_banner", "-loglevel", "error", "-nostdin", "-n",
            "-f", "lavfi", "-i", $"testsrc2=size=1600x900:rate=60:duration={seconds}",
            "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={seconds}",
            "-c:v", "mpeg4", "-q:v", "5", "-c:a", "pcm_s16le", source,
        ]);
        return source;
    }

    private sealed class CancelProgress(CancellationTokenSource cts) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value)
        {
            if (value.FilePercent > 0)
            {
                cts.Cancel();
            }
        }
    }
}

internal static class MediaToolTestProcess
{
    public static async Task<string> RunAsync(string executable, string[] arguments)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        using var process = Process.Start(startInfo)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cts.Token);
            var error = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            Assert.True(process.ExitCode == 0, await error);
            return await output;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

}

public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY")))
        {
            Skip = "実FFmpeg検証にはTORIFUNE_TEST_FFMPEG_DIRECTORYを指定してください。";
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY")))
        {
            Skip = "実FFmpeg検証にはTORIFUNE_TEST_FFMPEG_DIRECTORYを指定してください。";
        }
    }
}
