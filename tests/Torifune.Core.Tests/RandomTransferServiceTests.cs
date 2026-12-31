using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Torifune.Core.Platform;
using Torifune.Core.Services.Settings;
using Torifune.Core.Services.Tools;
using Torifune.Core.Services.Transfer;

namespace Torifune.Core.Tests;

public sealed class RandomTransferServiceTests
{
    [Fact]
    public async Task ドライランは転送先を作成せず実行で元ファイルと日時を保持する()
    {
        await using var environment = new TransferTestEnvironment();
        var source = environment.SourceFile("song [1234567890].MP4", "video bytes");
        File.SetLastWriteTimeUtc(source, DateTime.UnixEpoch.AddDays(10));
        var plan = await environment.Service.PreviewAsync(environment.Options);
        Assert.False(Directory.Exists(environment.Destination));
        Assert.Single(plan.Entries);
        Assert.Equal(TransferOperation.Copy, plan.Entries[0].Operation);
        Assert.Contains("DRY-RUN", await File.ReadAllTextAsync(environment.Service.LastReportPath!));

        var result = await environment.Service.ExecuteAsync(plan);
        Assert.Equal(1, result.CopiedCount);
        Assert.Equal("video bytes", await File.ReadAllTextAsync(plan.Entries[0].Destination));
        Assert.Equal("video bytes", await File.ReadAllTextAsync(source));
        Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(plan.Entries[0].Destination));
        Assert.EndsWith("song.MP4", plan.Entries[0].Destination);
        Assert.DoesNotContain(Directory.EnumerateFiles(environment.Destination), path => path.EndsWith(".part"));
        Assert.Contains("COMPLETED copied=1", await File.ReadAllTextAsync(result.ReportPath));
    }

    [Theory]
    [InlineData("mp4,.MOV", false, 1)]
    [InlineData("mp4,.MOV", true, 2)]
    [InlineData("", false, 2)]
    public async Task 拡張子の大小文字と再帰指定を反映する(string extensions, bool recursive, int count)
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("movie.MP4");
        environment.SourceFile("note.txt");
        environment.SourceFile(@"sub\clip.mov");
        var plan = await environment.Service.PreviewAsync(environment.Options with
        {
            Extensions = extensions,
            Recursive = recursive,
        });
        Assert.Equal(count, plan.Entries.Count);
    }

    [Theory]
    [InlineData(".")]
    [InlineData(",")]
    [InlineData("*.mp4")]
    public async Task 不正な拡張子指定はエラーを返す(string extensions)
    {
        await using var environment = new TransferTestEnvironment();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            environment.Service.PreviewAsync(environment.Options with { Extensions = extensions }));
    }

    [Fact]
    public async Task 既存同名は場所と大小文字によらずスキップしSHA256で内容を区別する()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("same.mp4", "same");
        environment.SourceFile("different.mp4", "aaaa");
        environment.SourceFile("other-size.mp4", "a");
        var same = environment.DestinationFile(@"nested\SAME.MP4", "same");
        var different = environment.DestinationFile("different.mp4", "bbbb");
        environment.DestinationFile("other-size.mp4", "longer");
        var plan = await environment.Service.PreviewAsync(environment.Options);
        Assert.Equal(0, plan.TransferCount);
        Assert.Single(plan.Entries, entry => entry.Operation == TransferOperation.ExistingSameContent);
        Assert.Equal(2, plan.Entries.Count(entry => entry.Operation == TransferOperation.ExistingDifferentContent));
        var result = await environment.Service.ExecuteAsync(plan);
        Assert.Equal(3, result.SkippedCount);
        Assert.Equal("same", await File.ReadAllTextAsync(same));
        Assert.Equal("bbbb", await File.ReadAllTextAsync(different));
    }

    [Fact]
    public async Task 新規ファイルがあるときだけ再配置しシステムフォルダを保持する()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("old.mp4");
        var old = environment.DestinationFile("old.mp4");
        var options = environment.Options with { ResetWhenNewFilesExist = true };
        var unchanged = await environment.Service.PreviewAsync(options);
        Assert.False(unchanged.WillReset);
        Assert.Empty(unchanged.DeletionPaths);
        environment.SourceFile("new.mp4");
        var unrelated = environment.DestinationFile(@"nested\unrelated.txt");
        var preserved = environment.DestinationFile(@"System Volume Information\IndexerVolumeGuid", "system");
        var plan = await environment.Service.PreviewAsync(options);
        Assert.True(plan.WillReset);
        Assert.Equal(2, plan.TransferCount);
        Assert.Contains(old, plan.DeletionPaths);
        Assert.Contains(unrelated, plan.DeletionPaths);
        Assert.DoesNotContain(preserved, plan.DeletionPaths);
        await Assert.ThrowsAsync<InvalidOperationException>(() => environment.Service.ExecuteAsync(plan));
        Assert.True(File.Exists(unrelated));
        List<TransferProgress> reports = [];
        var result = await environment.Service.ExecuteAsync(plan, confirmReset: true, new InlineProgress(reports.Add));
        Assert.Equal(2, result.CopiedCount);
        Assert.False(File.Exists(unrelated));
        Assert.Equal("system", await File.ReadAllTextAsync(preserved));
        Assert.True(File.Exists(old));
        var deletions = reports.TakeWhile(value => value.Phase == TransferPhase.Deleting).ToList();
        Assert.Equal(plan.DeletionPaths.Count, deletions.Count);
        Assert.EndsWith($"({deletions.Count} / {deletions.Count})", deletions[^1].Message);
        Assert.All(reports.Skip(deletions.Count), value => Assert.Equal(TransferPhase.Transferring, value.Phase));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("destination")]
    [InlineData("new-source")]
    [InlineData("new-destination")]
    public async Task プレビュー後の変更があれば削除も転送も開始しない(string changed)
    {
        await using var environment = new TransferTestEnvironment();
        var source = environment.SourceFile("new.mp4");
        var old = environment.DestinationFile("old.mp4", "keep");
        var plan = await environment.Service.PreviewAsync(environment.Options with { ResetWhenNewFilesExist = true });
        switch (changed)
        {
            case "source":
                await File.AppendAllTextAsync(source, "changed");
                break;
            case "destination":
                await File.AppendAllTextAsync(old, "changed");
                break;
            case "new-source":
                environment.SourceFile("another.mp4");
                break;
            case "new-destination":
                environment.DestinationFile("another.mp4");
                break;
        }
        await Assert.ThrowsAsync<IOException>(() => environment.Service.ExecuteAsync(plan, confirmReset: true));
        Assert.True(File.Exists(old));
        Assert.False(File.Exists(Path.Combine(environment.Destination, "new.mp4")));
    }

    [Theory]
    [InlineData("same")]
    [InlineData("child")]
    [InlineData("parent")]
    [InlineData("root")]
    public async Task 同一または親子関係のある転送先を拒否する(string relation)
    {
        await using var environment = new TransferTestEnvironment();
        var destination = relation switch
        {
            "same" => environment.Source,
            "child" => Path.Combine(environment.Source, "child"),
            "parent" => environment.Root,
            _ => Path.GetPathRoot(environment.Source)!,
        };
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            environment.Service.PreviewAsync(environment.Options with { DestinationDirectory = destination }));
        Assert.Contains("親子関係", error.Message);
    }

    [Fact]
    public async Task 末尾ドットの別表記でもコピー元との重複を拒否する()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await using var environment = new TransferTestEnvironment();
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            environment.Service.PreviewAsync(environment.Options with { DestinationDirectory = environment.Source + "." }));
        Assert.Contains("親子関係", error.Message);
    }

    [Fact]
    public async Task ID除去後に予約デバイス名になる場合は削除前に拒否する()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("CON [1234567890].mp4");
        var old = environment.DestinationFile("old.mp4");
        await Assert.ThrowsAsync<IOException>(() => environment.Service.PreviewAsync(
            environment.Options with { ResetWhenNewFilesExist = true }));
        Assert.True(File.Exists(old));
    }

    [Fact]
    public async Task 既存255ファイルのフォルダへの追加を拒否する()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        for (var index = 0; index < 255; index++)
        {
            environment.DestinationFile($"{index}.bin");
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            environment.Service.PreviewAsync(environment.Options));
        Assert.Contains("255", error.Message);
    }

    [Fact]
    public async Task 既存の同名ファイルも全件数に含める()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        for (var index = 0; index < 10000; index++)
        {
            environment.DestinationFile($@"{index / 250:D3}\{index % 250:D3}.bin", "");
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            environment.Service.PreviewAsync(environment.Options));
        Assert.Contains("9999", error.Message);
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(8, false)]
    public async Task 転送先ルートを含めて8階層まで許可する(int children, bool allowed)
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        var nested = environment.Destination;
        for (var index = 0; index < children; index++)
        {
            nested = Path.Combine(nested, "sub");
        }
        Directory.CreateDirectory(nested);
        if (allowed)
        {
            await environment.Service.PreviewAsync(environment.Options);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                environment.Service.PreviewAsync(environment.Options));
            Assert.Contains("8", error.Message);
        }
    }

    [Fact]
    public async Task フォルダ数上限と出力先種別の衝突を検出する()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        for (var index = 0; index < 3000; index++)
        {
            Directory.CreateDirectory(Path.Combine(environment.Destination, index.ToString("D4")));
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => environment.Service.PreviewAsync(environment.Options));
        Assert.Contains("3000", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 作成先のファイルとフォルダの衝突を拒否する(bool folderAtFile)
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        if (folderAtFile)
        {
            Directory.CreateDirectory(Path.Combine(environment.Destination, "new.mp4"));
        }
        else
        {
            for (var index = 0; index < 254; index++)
            {
                environment.SourceFile($"{index}.mp4");
            }
            environment.DestinationFile("001");
        }
        await Assert.ThrowsAsync<IOException>(() => environment.Service.PreviewAsync(environment.Options));
    }

    [Fact]
    public async Task 転送進捗は予定件数と処理中の項目と転送量を計画順に通知する()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("a.mp4", new string('a', 300 * 1024));
        environment.SourceFile("b.mp4", "same");
        environment.SourceFile("c.mp4", "c");
        environment.DestinationFile("b.mp4", "same");
        var plan = await environment.Service.PreviewAsync(environment.Options);
        var transfers = plan.Entries.Where(entry => entry.WillTransfer).ToList();
        Assert.Equal((2, 1), (plan.TransferCount, plan.SkipCount));
        Assert.Equal(transfers.Sum(entry => entry.Source.Length), plan.RequiredBytes);

        List<TransferProgress> reports = [];
        await environment.Service.ExecuteAsync(plan, progress: new InlineProgress(reports.Add));
        Assert.All(reports, value =>
        {
            Assert.Equal(TransferPhase.Transferring, value.Phase);
            Assert.Equal((2, plan.RequiredBytes), (value.TotalCount, value.TotalBytes));
        });
        Assert.Equal(reports.Select(value => value.ProcessedBytes).Order(), reports.Select(value => value.ProcessedBytes));
        Assert.Equal(transfers, reports.Select(value => value.CurrentEntry).OfType<TransferEntry>().Distinct());
        var last = reports[^1];
        Assert.Equal((2, plan.RequiredBytes, 100d), (last.CompletedCount, last.ProcessedBytes, last.WeightedPercent));
        Assert.Null(last.CurrentEntry);
    }

    [Theory]
    [InlineData(0, 0, 0, 10, null)]
    [InlineData(1, 25, 100, 0, null)]
    [InlineData(1, 80, 100, 10, 2.5)]
    [InlineData(1, 0, 0, 10, 30d)]
    [InlineData(0, 1, 1_000_000_000_000, 10, null)]
    [InlineData(4, 100, 100, 10, 0d)]
    public void 残り時間は転送量で重み付けして推定する(
        int completed, long processedBytes, long totalBytes, int elapsedSeconds, double? expectedSeconds)
    {
        var progress = new TransferProgress(completed, 4, 0, "")
        {
            Phase = TransferPhase.Transferring,
            ProcessedBytes = processedBytes,
            TotalBytes = totalBytes,
        };
        Assert.Equal(expectedSeconds, progress.EstimateRemaining(TimeSpan.FromSeconds(elapsedSeconds))?.TotalSeconds);
    }

    [Fact]
    public async Task 中止時に不完全なコピーを残さない()
    {
        await using var environment = new TransferTestEnvironment();
        var source = environment.SourceFile("large.mp4", new string('a', 2 * 1024 * 1024));
        var plan = await environment.Service.PreviewAsync(environment.Options);
        using var cts = new CancellationTokenSource();
        var progress = new InlineProgress(value =>
        {
            if (value.FilePercent > 0)
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            environment.Service.ExecuteAsync(plan, progress: progress, ct: cts.Token));
        Assert.True(File.Exists(source));
        Assert.Empty(Directory.GetFiles(environment.Destination));
        Assert.Contains("CANCELLED", await File.ReadAllTextAsync(environment.Service.LastReportPath!));
    }

    [Fact]
    public async Task アプリ終了時は実行中の転送停止と一時ファイルの削除を待機する()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("large.mp4", new string('a', 2 * 1024 * 1024));
        var plan = await environment.Service.PreviewAsync(environment.Options);
        Task? shutdown = null;
        var progress = new InlineProgress(value =>
        {
            if (value.FilePercent > 0 && shutdown is null)
            {
                shutdown = environment.Service.DisposeAsync().AsTask();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            environment.Service.ExecuteAsync(plan, progress: progress));
        Assert.NotNull(shutdown);
        await shutdown;
        Assert.Empty(Directory.GetFiles(environment.Destination));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => environment.Service.PreviewAsync(environment.Options));
    }

    [Fact]
    public async Task コピー中に同名ファイルが追加されても上書きしない()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        var plan = await environment.Service.PreviewAsync(environment.Options);
        var created = false;
        var progress = new InlineProgress(value =>
        {
            if (!created && value.TotalCount > 0)
            {
                created = true;
                environment.DestinationFile("new.mp4", "keep");
            }
        });
        await Assert.ThrowsAsync<IOException>(() => environment.Service.ExecuteAsync(plan, progress: progress));
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(environment.Destination, "new.mp4")));
        Assert.Single(Directory.GetFiles(environment.Destination));
    }

    [Fact]
    public async Task ジャンクションをたどらず拒否する()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        Directory.CreateDirectory(environment.Destination);
        var link = Path.Combine(environment.Destination, "link");
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec")!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, environment.Source })
        {
            startInfo.ArgumentList.Add(argument);
        }
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => environment.Service.PreviewAsync(environment.Options));
        }
        finally
        {
            Directory.Delete(link);
        }
        Assert.True(File.Exists(Path.Combine(environment.Source, "new.mp4")));
    }

    [Fact]
    public async Task 通常コピーは外部ツール不要だが変換時は導入エラーを返す()
    {
        await using var environment = new TransferTestEnvironment();
        environment.SourceFile("new.mp4");
        Assert.Single((await environment.Service.PreviewAsync(environment.Options)).Entries);
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            environment.Service.PreviewAsync(environment.Options with { Transcode = true }));
    }

    [Fact]
    public async Task 専用設定が一般設定を上書きせず全消去の選択も保存しない()
    {
        await using var environment = new TransferTestEnvironment();
        var general = new JsonAppSettingsStore(environment, NullLogger<JsonAppSettingsStore>.Instance);
        await general.SaveAsync(new Core.Models.AppSettings { DefaultOutputDirectory = environment.Source });
        var settings = new TransferSettingsStore(environment);
        var options = environment.Options with { ResetWhenNewFilesExist = true, Seed = long.MinValue, ArtistCooldown = 3 };
        await settings.SaveAsync(options);
        Assert.Equal(options with { ResetWhenNewFilesExist = false }, await settings.LoadAsync());
        Assert.Equal(environment.Source, (await general.LoadAsync()).DefaultOutputDirectory);
        await File.WriteAllTextAsync(Path.Combine(environment.ConfigDirectory, "transfer-settings.json"), "{bad json");
        await Assert.ThrowsAsync<JsonException>(() => settings.LoadAsync());
    }

    private sealed class InlineProgress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }
}

internal sealed class TransferTestEnvironment : IAppPaths, IToolManager, IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "Torifune.Tests", Guid.NewGuid().ToString("N"));
    public string Source => Path.Combine(Root, "source");
    public string Destination => Path.Combine(Root, "destination");
    public string ConfigDirectory => Path.Combine(Root, "config");
    public string LocalDataDirectory => Path.Combine(Root, "local");
    public string ToolsDirectory => Path.Combine(Root, "tools");
    public string LogsDirectory => Path.Combine(Root, "logs");
    public string YtdlpPath => Path.Combine(ToolsDirectory, "yt-dlp.exe");
    public string FfmpegPath => Path.Combine(FfmpegDirectory, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
    public string FfmpegDirectory { get; }
    public RandomTransferService Service { get; }
    public RandomTransferOptions Options => new() { SourceDirectory = Source, DestinationDirectory = Destination, Seed = 42 };

    public TransferTestEnvironment(string? ffmpegDirectory = null)
    {
        Directory.CreateDirectory(Source);
        FfmpegDirectory = ffmpegDirectory ?? ToolsDirectory;
        Service = new RandomTransferService(this,
            new TransferTranscoder(this, NullLogger<TransferTranscoder>.Instance),
            NullLogger<RandomTransferService>.Instance);
    }

    public string SourceFile(string name, string content = "data") => WriteFile(Source, name, content);
    public string DestinationFile(string name, string content = "data") => WriteFile(Destination, name, content);

    private static string WriteFile(string root, string name, string content)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public Task<IReadOnlyList<ToolStatus>> GetStatusAsync(CancellationToken ct = default) => throw new NotSupportedException();
    public Task DownloadMissingToolsAsync(ToolDownloadConsent consent, IProgress<ToolProgress>? progress = null,
        CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> UpdateYtdlpAsync(IProgress<ToolProgress>? progress = null, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public async ValueTask DisposeAsync()
    {
        await Service.DisposeAsync();
        Directory.Delete(Root, recursive: true);
    }
}
