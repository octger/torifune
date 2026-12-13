using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Services.Normalization;
using Torifune.Core.Services.PostProcessing;
using static Torifune.Core.Tests.MediaToolTestProcess;

namespace Torifune.Core.Tests;

public sealed class MediaPostProcessingServiceTests
{
    [FfmpegFact]
    public async Task 同じ動画への後処理は同時に呼ばれても前の処理が終わるまで待つ()
    {
        await using var env = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var source = await VideoClipTests.CreateVideoAsync(env, audio: true);
        var service = CreateService(env);
        var options = new MediaPostProcessingOptions(false, false, -14, 9, -1, ExcludeExtraMediaStreams: true);
        var secondMessages = new List<string>();
        Task<MediaPostProcessingResult>? second = null;

        // 1件目が処理中（進捗を通知した時点）に、同じ動画への2件目を始める。
        var first = await service.ProcessAsync(source, options, new InlineProgress<MediaPostProcessingProgress>(_ =>
            second ??= service.ProcessAsync(source, options,
                new InlineProgress<MediaPostProcessingProgress>(value => secondMessages.Add(value.Message)))));
        Assert.NotNull(second);
        var secondResult = await second;

        Assert.Equal("同じ動画の別の処理が終わるのを待っています...", secondMessages[0]);
        Assert.Equal(source, first.OutputPath);
        Assert.Equal(source, secondResult.OutputPath);
        Assert.Equal(["video", "audio"], await ProbeStreamTypesAsync(env, source));
        Assert.Equal([source], Directory.GetFiles(env.Source));
    }

    [FfmpegFact]
    public async Task カバー画像しかない動画はFHD変換せずマルチストリームなしで画像を外す()
    {
        await using var env = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var cover = Path.Combine(env.Source, "cover.png");
        var source = Path.Combine(env.Source, "music.mp4");
        await RunAsync(env.FfmpegPath, ["-loglevel", "error", "-nostdin", "-n", "-f", "lavfi",
            "-i", "color=red:s=320x240:d=1", "-frames:v", "1", cover]);
        await RunAsync(env.FfmpegPath, ["-loglevel", "error", "-nostdin", "-n", "-f", "lavfi",
            "-i", "sine=duration=2", "-i", cover, "-map", "0:a", "-map", "1:v",
            "-c:a", "aac", "-c:v", "png", "-disposition:v:0", "attached_pic", source]);

        var result = await CreateService(env).ProcessAsync(
            source,
            new MediaPostProcessingOptions(false, true, -14, 9, -1, ExcludeExtraMediaStreams: true));

        Assert.False(result.WasUpscaled);
        Assert.Null(result.VideoWidth);
        Assert.Equal(source, result.OutputPath);
        Assert.Equal(["audio"], await ProbeStreamTypesAsync(env, source));
    }

    [FfmpegFact]
    public async Task FHD変換の出力名が既存ファイルと重なるときは上書きせず別名で保存する()
    {
        await using var env = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var source = Path.Combine(env.Source, "movie.avi");
        await RunAsync(env.FfmpegPath, ["-loglevel", "error", "-nostdin", "-n",
            "-f", "lavfi", "-i", "color=black:s=96x64:r=25:d=2", "-f", "lavfi", "-i", "sine=duration=2",
            "-c:v", "mpeg4", "-c:a", "pcm_s16le", source]);
        var existing = env.SourceFile("movie.fhd.mp4", "別の元動画から作ったファイル");

        var result = await CreateService(env).ProcessAsync(
            source,
            new MediaPostProcessingOptions(false, true, -14, 9, -1));

        Assert.True(result.WasUpscaled);
        Assert.Equal(Path.Combine(env.Source, "movie.fhd-2.mp4"), result.OutputPath);
        Assert.Equal("別の元動画から作ったファイル", await File.ReadAllTextAsync(existing));
        Assert.False(File.Exists(source));
        Assert.Equal(["video", "audio"], await ProbeStreamTypesAsync(env, result.OutputPath));
    }

    [Theory]
    [InlineData(1280, 720, true)]
    [InlineData(854, 480, true)]
    [InlineData(720, 1280, true)]
    [InlineData(1920, 1080, false)]
    [InlineData(2560, 1440, false)]
    public void FHD未満だけ変換対象になる(int width, int height, bool expected)
    {
        Assert.Equal(expected, MediaPostProcessingService.ShouldUpscaleToFhd(width, height));
    }

    [Theory]
    [InlineData(300, 300)]
    [InlineData(300, 298)]
    [InlineData(30, 29)]
    public void 変換後の許容範囲内の時間長を受け入れる(double inputSeconds, double outputSeconds)
    {
        MediaOutputIntegrity.ValidateDuration(
            TimeSpan.FromSeconds(inputSeconds),
            TimeSpan.FromSeconds(outputSeconds));
    }

    [Theory]
    [InlineData(300, 296)]
    [InlineData(30, 20)]
    public void 大幅に短い変換結果を拒否する(double inputSeconds, double outputSeconds)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            MediaOutputIntegrity.ValidateDuration(
                TimeSpan.FromSeconds(inputSeconds),
                TimeSpan.FromSeconds(outputSeconds)));

        Assert.Contains("元ファイルは保持", error.Message);
    }

    [Fact]
    public void 時間長を検証できない変換結果を拒否する()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MediaOutputIntegrity.ValidateDuration(TimeSpan.FromMinutes(5), null));
    }

    [Fact]
    public void FFmpeg警告を空行除外と重複排除して要約する()
    {
        var warnings = MediaOutputIntegrity.SummarizeWarnings(
            "\nPacket corrupt\nPacket corrupt\nNon-monotonous DTS\n");

        Assert.Equal("Packet corrupt | Non-monotonous DTS", warnings);
    }

    private static MediaPostProcessingService CreateService(TransferTestEnvironment env) => new(
        env,
        new AudioNormalizationService(env, NullLogger<AudioNormalizationService>.Instance),
        NullLogger<MediaPostProcessingService>.Instance);

    private static async Task<string[]> ProbeStreamTypesAsync(TransferTestEnvironment env, string path)
    {
        var json = await RunAsync(Path.Combine(env.FfmpegDirectory, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe"),
            ["-v", "error", "-show_entries", "stream=codec_type", "-of", "json", path]);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("streams").EnumerateArray()
            .Select(stream => stream.GetProperty("codec_type").GetString()!)
            .ToArray();
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
