using System.IO.Compression;
using Torifune.Core.Services.Tools;

namespace Torifune.Core.Tests;

public sealed class ToolManagerTests : IDisposable
{
    private const string Hash = "0123456789ABCDEF0123456789abcdef0123456789ABCDEF0123456789abcdef";
    private const string DenoAsset = "deno-x86_64-pc-windows-msvc.zip";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));

    public ToolManagerTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void チェックサムは標準形式とPowerShell形式の両方から対象ファイルの分だけ読み取る()
    {
        var formatList = $"\r\nAlgorithm : SHA256\r\nHash      : {Hash}\r\nPath      : C:\\a\\deno\\{DenoAsset}\r\n\r\n";

        Assert.Equal(Hash, ToolManager.ParseChecksum(formatList, DenoAsset));
        Assert.Null(ToolManager.ParseChecksum(formatList, "other.zip"));
        Assert.Equal(Hash, ToolManager.ParseChecksum($"{Hash}  {DenoAsset}\n", DenoAsset), ignoreCase: true);
        Assert.Null(ToolManager.ParseChecksum($"{Hash}  other.zip\n", DenoAsset));
        Assert.Null(ToolManager.ParseChecksum("Not Found", DenoAsset));
    }

    [Fact]
    public void ytdlpの更新失敗を最新版と区別する()
    {
        Assert.True(ToolManager.InterpretUpdateResult(0, "Updated yt-dlp to stable@2026.12.12", ""));
        Assert.False(ToolManager.InterpretUpdateResult(0, "yt-dlp is up to date (stable@2026.12.12)", ""));

        var error = Assert.Throws<InvalidOperationException>(() =>
            ToolManager.InterpretUpdateResult(100, "Latest version: x", "WARNING: a\nERROR: Unable to write to yt-dlp.exe\n"));
        Assert.Contains("Unable to write", error.Message);
        Assert.Throws<InvalidOperationException>(() => ToolManager.InterpretUpdateResult(1, "", ""));
    }

    [Fact]
    public async Task アーカイブの展開が途中で失敗しても既存の実行ファイルを壊さない()
    {
        var destination = Path.Combine(_root, "ffmpeg");
        Directory.CreateDirectory(destination);
        await File.WriteAllTextAsync(Path.Combine(destination, "ffmpeg.exe"), "old");
        var archive = CreateArchive("build/bin/ffmpeg.exe");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolManager.InstallFromArchiveAsync(
            archive, destination, ["ffmpeg.exe", "ffprobe.exe"], CancellationToken.None));

        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(destination, "ffmpeg.exe")));
        Assert.Single(Directory.GetFileSystemEntries(destination));
    }

    [Fact]
    public async Task アーカイブから必要な実行ファイルだけを配置する()
    {
        var destination = Path.Combine(_root, "ffmpeg");
        var archive = CreateArchive("build/bin/ffmpeg.exe", "build/bin/ffprobe.exe", "build/bin/ffplay.exe");

        await ToolManager.InstallFromArchiveAsync(
            archive, destination, ["ffmpeg.exe", "ffprobe.exe"], CancellationToken.None);

        Assert.Equal(
            ["ffmpeg.exe", "ffprobe.exe"],
            Directory.GetFileSystemEntries(destination).Select(Path.GetFileName).Order());
        Assert.Equal("build/bin/ffprobe.exe", await File.ReadAllTextAsync(Path.Combine(destination, "ffprobe.exe")));
    }

    [Fact]
    public async Task 起動できない実行ファイルは未導入として扱う()
    {
        await using var env = new TransferTestEnvironment();
        var manager = new ToolManager(
            env, new HttpClient(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolManager>.Instance);
        Directory.CreateDirectory(manager.FfmpegDirectory);
        await File.WriteAllTextAsync(manager.YtdlpPath, "truncated");
        await File.WriteAllTextAsync(manager.FfmpegPath, "truncated");

        var statuses = await manager.GetStatusAsync();

        Assert.False(statuses.Single(status => status.Kind == ToolKind.Ytdlp).IsInstalled);
        Assert.False(statuses.Single(status => status.Kind == ToolKind.Ffmpeg).IsInstalled);
        Assert.Null(manager.DenoPath);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string CreateArchive(params string[] entries)
    {
        var path = Path.Combine(_root, "archive.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(name);
        }
        return path;
    }
}
