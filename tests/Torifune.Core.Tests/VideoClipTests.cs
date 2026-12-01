using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Services.PostProcessing;
using Torifune.ViewModels;
using static Torifune.Core.Tests.MediaToolTestProcess;

namespace Torifune.Core.Tests;

public sealed class VideoClipTests
{
    [Theory]
    [InlineData("", "", "開始または終了")]
    [InlineData("61", "", "形式")]
    [InlineData("00:01:00", "00:00:00", "開始を終了より前")]
    [InlineData("", "00:00:00", "開始を終了より前")]
    [InlineData("00:00:30", "00:00:30", "開始を終了より前")]
    public async Task 不正な入力では変換しない(string start, string end, string error)
    {
        await using var environment = new TransferTestEnvironment();
        var vm = new ClipEditorViewModel(Service(environment), "missing.mp4")
        {
            StartTimeText = start,
            EndTimeText = end,
        };
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Contains(error, vm.Message);
    }

    [Fact]
    public async Task プレビュー位置と数字入力は同じ時刻形式になる()
    {
        await using var environment = new TransferTestEnvironment();
        var vm = new ClipEditorViewModel(Service(environment), "local.mp4") { EndTimeText = "010203" };
        vm.MarkStart(61.9);
        Assert.Equal("00:01:01", vm.StartTimeText);
        Assert.Equal("01:02:03", vm.EndTimeText);
        vm.MarkEnd(3602.75);
        Assert.Equal("01:00:02", vm.EndTimeText);
    }

    [FfmpegFact]
    public async Task ローカル動画の指定場面だけを再変換し既存ファイルと元動画を保持する()
    {
        await using var env = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var source = await CreateVideoAsync(env, audio: true);
        var hash = SHA256.HashData(await File.ReadAllBytesAsync(source));
        var previous = env.SourceFile("区間 テスト.clip.mp4", "先に作ったファイル");
        var vm = new ClipEditorViewModel(Service(env), source) { StartTimeText = "000001" };
        vm.MarkEnd(2);
        await vm.ExportCommand.ExecuteAsync(null);
        var output = Path.Combine(env.Source, "区間 テスト.clip-2.mp4");
        Assert.Equal($"保存しました: {output}", vm.Message);
        await AssertMediaAsync(env, output, seconds: 1, hasAudio: true);
        // 入力は黒→白→黒。先頭から1秒取っただけの実装では白にならない。
        var luma = await RunAsync(env.FfmpegPath, ["-loglevel", "error", "-i", output,
            "-vf", "signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-", "-an", "-f", "null", "-"]);
        var values = luma.Split('\n').Where(x => x.StartsWith("lavfi.signalstats.YAVG=")).ToArray();
        Assert.Equal(25, values.Length);
        Assert.All(values, line => Assert.InRange(double.Parse(line.Split('=')[1], CultureInfo.InvariantCulture), 230, 240));
        Assert.Equal("先に作ったファイル", await File.ReadAllTextAsync(previous));
        Assert.Equal(hash, SHA256.HashData(await File.ReadAllBytesAsync(source)));
    }

    [FfmpegFact]
    public async Task 映像のみの動画で片端の省略と範囲外を扱える()
    {
        await using var env = new TransferTestEnvironment(Environment.GetEnvironmentVariable("TORIFUNE_TEST_FFMPEG_DIRECTORY"));
        var source = await CreateVideoAsync(env, audio: false);
        var clips = Service(env);
        await AssertMediaAsync(env, await clips.ExportAsync(source, null, 1), 1, false);
        await AssertMediaAsync(env, await clips.ExportAsync(source, 1, null), 2, false);
        await Assert.ThrowsAsync<ArgumentException>(() => clips.ExportAsync(source, 3, null));
        await Assert.ThrowsAsync<ArgumentException>(() => clips.ExportAsync(source, null, 4));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            clips.ExportAsync(source, 1, 2, new CancelOnProgress(cts), cts.Token));
        Assert.Equal(3, Directory.GetFiles(env.Source).Length);
        Assert.Empty(Directory.GetFiles(env.Source, "*.tmp"));
    }

    internal static VideoClipService Service(TransferTestEnvironment env) => new(env, NullLogger<VideoClipService>.Instance);

    internal static async Task<string> CreateVideoAsync(TransferTestEnvironment env, bool audio)
    {
        var source = Path.Combine(env.Source, "区間 テスト.mkv");
        List<string> args = ["-loglevel", "error", "-nostdin", "-n", "-f", "lavfi", "-i",
            "color=black:s=96x64:r=25:d=3,drawbox=color=white:t=fill:enable='between(n,25,49)'"];
        if (audio)
        {
            args.AddRange(["-f", "lavfi", "-i", "sine=duration=3", "-c:a", "pcm_s16le"]);
        }
        args.AddRange(["-c:v", "mpeg4", "-g", "100", source]);
        await RunAsync(env.FfmpegPath, [.. args]);
        return source;
    }

    private static async Task AssertMediaAsync(TransferTestEnvironment env, string path, double seconds, bool hasAudio)
    {
        var json = await RunAsync(Path.Combine(env.FfmpegDirectory, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe"),
            ["-v", "error", "-show_format", "-show_streams", "-of", "json", path]);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var duration = double.Parse(root.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        Assert.InRange(duration, seconds - 0.05, seconds + 0.05);
        Assert.Equal(hasAudio ? new[] { "h264", "aac" } : ["h264"],
            root.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_name").GetString()));
    }

    private sealed class CancelOnProgress(CancellationTokenSource cts) : IProgress<double>
    {
        public void Report(double value) => cts.Cancel();
    }
}
