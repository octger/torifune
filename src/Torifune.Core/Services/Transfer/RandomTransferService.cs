using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Torifune.Core.Platform;

namespace Torifune.Core.Services.Transfer;

public sealed class RandomTransferService(
    IAppPaths paths, TransferTranscoder transcoder, ILogger<RandomTransferService> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    public string? LastReportPath { get; private set; }

    public Task<TransferPreview> PreviewAsync(
        RandomTransferOptions options, IProgress<TransferProgress>? progress = null, CancellationToken ct = default) =>
        RunExclusiveAsync(token => BuildPreviewAsync(options, progress, token), ct);

    public Task<TransferResult> ExecuteAsync(
        TransferPreview preview, bool confirmReset = false,
        IProgress<TransferProgress>? progress = null, CancellationToken ct = default) =>
        RunExclusiveAsync(token => ExecuteCoreAsync(preview, confirmReset, progress, token), ct);

    private async Task<T> RunExclusiveAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => action(linked.Token), linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private RandomTransferOptions ValidateOptions(RandomTransferOptions options)
    {
        var source = TransferFileSystem.NormalizeDirectory(options.SourceDirectory);
        var destination = TransferFileSystem.NormalizeDirectory(options.DestinationDirectory);
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException("コピー元フォルダが存在しません。");
        }
        if (TransferFileSystem.Overlap(source, destination))
        {
            throw new ArgumentException("コピー元と転送先に同一・親子関係のあるフォルダは指定できません。");
        }
        if (options.ArtistCooldown < 0 || options.ArtistCooldown > TransferOrdering.MaximumFiles)
        {
            throw new ArgumentException("アーティスト間隔は0～9999曲で指定してください。");
        }
        if (options.VideoProfile is not ("baseline" or "main" or "high") ||
            options.VideoLevel is not ("3.1" or "4.0" or "4.1"))
        {
            throw new ArgumentException("H.264のprofileまたはlevelの指定が不正です。");
        }
        foreach (var protectedPath in new[]
                 {
                     paths.ConfigDirectory, paths.LogsDirectory, paths.ToolsDirectory, AppContext.BaseDirectory,
                     Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 }.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            if (TransferFileSystem.Overlap(destination, Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedPath))))
            {
                throw new ArgumentException("アプリ・設定・ログ・システムのフォルダは転送先に指定できません。");
            }
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && TransferFileSystem.IsWithin(home, destination))
        {
            throw new ArgumentException("ユーザーフォルダ自体やその親は転送先に指定できません。");
        }
        var drive = new DriveInfo(Path.GetPathRoot(destination)!);
        if (!drive.IsReady)
        {
            throw new IOException("転送先のドライブが準備できていません。");
        }
        if (destination.Equals(Path.TrimEndingDirectorySeparator(drive.RootDirectory.FullName),
                StringComparison.OrdinalIgnoreCase) && drive.DriveType != DriveType.Removable)
        {
            throw new ArgumentException("リムーバブル以外のドライブでは、ルートではなく専用フォルダを指定してください。");
        }
        return options with { SourceDirectory = source, DestinationDirectory = destination };
    }

    private async Task<TransferPreview> BuildPreviewAsync(
        RandomTransferOptions options, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        options = ValidateOptions(options);
        progress?.Report(new TransferProgress(0, 0, 0, "対象ファイルを確認しています..."));
        var sources = TransferFileSystem.CollectSources(options, ct);
        var destinationExists = Directory.Exists(options.DestinationDirectory);
        var destination = TransferFileSystem.CaptureDestination(options.DestinationDirectory, ct);
        var existingByName = destination.Where(entry => !entry.IsDirectory)
            .GroupBy(entry => Path.GetFileName(entry.Path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var seed = options.Seed ?? BitConverter.ToInt64(RandomNumberGenerator.GetBytes(sizeof(long)));
        var order = TransferOrdering.Order(sources, seed, options.ArtistCooldown, ct);
        var layout = TransferOrdering.Layout(order.Sources, options.DestinationDirectory, options.Transcode);
        var willReset = options.ResetWhenNewFilesExist &&
            layout.Any(entry => entry.WillTransfer && !existingByName.ContainsKey(Path.GetFileName(entry.Destination)));
        string? encoder = null;
        if (options.Transcode && sources.Count > 0)
        {
            encoder = await transcoder.DetectEncoderAsync(ct).ConfigureAwait(false);
        }
        List<TransferEntry> entries = [];
        long requiredBytes = 0;
        foreach (var entry in layout)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new TransferProgress(entries.Count, layout.Count, 0, $"確認中: {entry.SourceName}"));
            var operation = entry.Operation;
            if (entry.WillTransfer && !willReset &&
                existingByName.TryGetValue(Path.GetFileName(entry.Destination), out var existing))
            {
                operation = options.Transcode ? TransferOperation.ExistingTranscode
                    : await SameContentAsync(entry.Source, existing, ct).ConfigureAwait(false)
                        ? TransferOperation.ExistingSameContent : TransferOperation.ExistingDifferentContent;
            }
            var planned = entry with { Operation = operation };
            if (planned.WillTransfer)
            {
                if (options.Transcode)
                {
                    var duration = await transcoder.ProbeDurationAsync(entry.Source.Path, ct).ConfigureAwait(false);
                    // 最大ビットレートとコンテナ余裕分で安全側に見積もる。出力自体にも2GiB制限を適用する。
                    var estimate = duration.TotalSeconds * (5_000_000 + 192_000) / 8 * 1.05 + 1024 * 1024;
                    planned = planned with { EstimatedBytes = (long)Math.Min(estimate, TransferOrdering.MaximumFileBytes) };
                }
                else
                {
                    planned = planned with { EstimatedBytes = entry.Source.Length };
                }
                requiredBytes = checked(requiredBytes + planned.EstimatedBytes);
            }
            entries.Add(planned);
        }
        TransferFileSystem.ValidateLayout(entries, destination, options.DestinationDirectory, willReset);
        var available = TransferFileSystem.AvailableBytes(options.DestinationDirectory);
        if (willReset)
        {
            available = checked(available + destination.Where(entry => !entry.IsDirectory).Sum(entry => entry.Length));
        }
        TransferFileSystem.ValidateCapacity(requiredBytes, available);
        var preview = new TransferPreview(options, entries.AsReadOnly(), sources, destination, destinationExists,
            willReset, seed, order.UnknownCount, order.FallbackCount, order.Attempts,
            requiredBytes, available, encoder);
        await using var report = CreateReport("dry-run");
        await WritePlanAsync(report, preview).ConfigureAwait(false);
        await report.WriteLineAsync($"DRY-RUN transfer={preview.TransferCount} skip={preview.SkipCount}").ConfigureAwait(false);
        return preview;
    }

    private static async Task<bool> SameContentAsync(
        TransferSource source, TransferPathSnapshot destination, CancellationToken ct)
    {
        if (source.Length != destination.Length)
        {
            return false;
        }
        TransferFileSystem.ValidateSource(source);
        TransferFileSystem.EnsureNoLinks(destination.Path);
        await using var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var existing = new FileStream(destination.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var sourceHash = await SHA256.HashDataAsync(input, ct).ConfigureAwait(false);
        var destinationHash = await SHA256.HashDataAsync(existing, ct).ConfigureAwait(false);
        return sourceHash.AsSpan().SequenceEqual(destinationHash);
    }

    private async Task<TransferResult> ExecuteCoreAsync(
        TransferPreview preview, bool confirmReset, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        var options = ValidateOptions(preview.Options);
        if (preview.WillReset && !confirmReset)
        {
            throw new InvalidOperationException("転送先の全消去・再配置を実行するには追加確認が必要です。");
        }
        ct.ThrowIfCancellationRequested();
        if (!TransferFileSystem.CollectSources(options, ct).SequenceEqual(preview.Sources) ||
            Directory.Exists(options.DestinationDirectory) != preview.DestinationExists ||
            !TransferFileSystem.CaptureDestination(options.DestinationDirectory, ct)
                .SequenceEqual(preview.DestinationSnapshot))
        {
            throw new IOException("コピー元または転送先が変更されました。プレビューを作成し直してください。");
        }
        var encoder = options.Transcode && preview.TransferCount > 0
            ? await transcoder.DetectEncoderAsync(ct).ConfigureAwait(false) : null;
        var available = TransferFileSystem.AvailableBytes(options.DestinationDirectory) +
            (preview.WillReset ? preview.DestinationSnapshot.Where(entry => !entry.IsDirectory).Sum(entry => entry.Length) : 0);
        TransferFileSystem.ValidateCapacity(preview.RequiredBytes, available);

        await using var report = CreateReport("transfer");
        var reportPath = LastReportPath!;
        await WritePlanAsync(report, preview).ConfigureAwait(false);
        var copied = 0;
        var converted = 0;
        var completed = 0;
        long completedBytes = 0;
        try
        {
            if (preview.WillReset)
            {
                var deletionCount = preview.DestinationSnapshot.Count;
                var deleting = 0;
                foreach (var entry in preview.DestinationSnapshot.OrderBy(entry => entry.IsDirectory)
                             .ThenByDescending(entry => entry.Path.Length))
                {
                    ct.ThrowIfCancellationRequested();
                    TransferFileSystem.EnsureNoLinks(entry.Path);
                    deleting++;
                    progress?.Report(new TransferProgress(0, preview.TransferCount, 0,
                        $"既存データを削除しています... ({deleting} / {deletionCount})")
                    {
                        Phase = TransferPhase.Deleting,
                        TotalBytes = preview.RequiredBytes,
                    });
                    if (entry.IsDirectory)
                    {
                        Directory.Delete(entry.Path, recursive: false);
                    }
                    else
                    {
                        File.Delete(entry.Path);
                    }
                    await report.WriteLineAsync($"DELETED {RelativeName(options.DestinationDirectory, entry.Path)}")
                        .ConfigureAwait(false);
                }
            }
            foreach (var entry in preview.Entries.Where(entry => entry.WillTransfer))
            {
                ct.ThrowIfCancellationRequested();
                TransferFileSystem.ValidateSource(entry.Source);
                TransferFileSystem.EnsureNoLinks(entry.Destination);
                if (File.Exists(entry.Destination) || Directory.Exists(entry.Destination))
                {
                    throw new IOException("転送先に同名の項目が作成されました。上書きせず停止します。");
                }
                TransferFileSystem.ValidateCapacity(entry.EstimatedBytes,
                    TransferFileSystem.AvailableBytes(options.DestinationDirectory));
                var directory = Path.GetDirectoryName(entry.Destination)!;
                Directory.CreateDirectory(directory);
                var temporary = Path.Combine(directory, $".torifune-transfer-{Guid.NewGuid():N}.part");
                void Report(double percent) => progress?.Report(new TransferProgress(
                    completed, preview.TransferCount, percent, $"{entry.Description}: {entry.SourceName}")
                {
                    Phase = TransferPhase.Transferring,
                    CurrentEntry = entry,
                    ProcessedBytes = completedBytes + (long)(entry.EstimatedBytes * Math.Clamp(percent, 0, 100) / 100),
                    TotalBytes = preview.RequiredBytes,
                });
                try
                {
                    Report(0);
                    if (options.Transcode)
                    {
                        await transcoder.ConvertAsync(entry.Source.Path, temporary, options, encoder!, Report, ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await CopyAsync(entry.Source, temporary, Report, ct).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    TransferFileSystem.ValidateSource(entry.Source);
                    TransferFileSystem.EnsureNoLinks(entry.Destination);
                    var length = new FileInfo(temporary).Length;
                    if (length > TransferOrdering.MaximumFileBytes || (options.Transcode && length == 0))
                    {
                        throw new IOException("変換結果が空、または2GiBを超えています。");
                    }
                    if (!options.Transcode && length != entry.Source.Length)
                    {
                        throw new IOException("コピー結果のサイズが元ファイルと一致しません。");
                    }
                    File.SetLastWriteTimeUtc(temporary, entry.Source.LastWriteTimeUtc);
                    File.Move(temporary, entry.Destination, overwrite: false);
                    if (options.Transcode)
                    {
                        converted++;
                    }
                    else
                    {
                        copied++;
                    }
                    completed++;
                    completedBytes += entry.EstimatedBytes;
                    progress?.Report(new TransferProgress(completed, preview.TransferCount, 0, $"完了: {entry.SourceName}")
                    {
                        Phase = TransferPhase.Transferring,
                        ProcessedBytes = completedBytes,
                        TotalBytes = preview.RequiredBytes,
                    });
                    await report.WriteLineAsync($"DONE {RelativeName(options.DestinationDirectory, entry.Destination)}")
                        .ConfigureAwait(false);
                }
                finally
                {
                    TransferFileSystem.EnsureNoLinks(temporary);
                    File.Delete(temporary);
                }
            }
            await report.WriteLineAsync($"COMPLETED copied={copied} transcoded={converted} skipped={preview.SkipCount}")
                .ConfigureAwait(false);
            return new TransferResult(copied, converted, preview.SkipCount, reportPath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await report.WriteLineAsync($"CANCELLED completed={completed}").ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ランダム転送に失敗。完了済み: {Completed}", completed);
            await report.WriteLineAsync($"FAILED completed={completed} error={ex.GetType().Name}").ConfigureAwait(false);
            throw;
        }
    }

    private static async Task CopyAsync(TransferSource source, string destination, Action<double> progress, CancellationToken ct)
    {
        await using var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[128 * 1024];
        long copied = 0;
        var lastPercent = -1;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            copied += read;
            var percent = source.Length == 0 ? 100 : (int)(copied * 100 / source.Length);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                progress(percent);
            }
        }
        await output.FlushAsync(ct).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private StreamWriter CreateReport(string mode)
    {
        var directory = Path.Combine(paths.LogsDirectory, "transfer");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}_{mode}.txt");
        var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false))
        { AutoFlush = true };
        LastReportPath = path;
        return writer;
    }

    private static async Task WritePlanAsync(StreamWriter writer, TransferPreview preview)
    {
        var options = preview.Options;
        await writer.WriteLineAsync(
            $"seed={preview.Seed} recursive={options.Recursive} extensions={JsonSerializer.Serialize(options.Extensions)} " +
            $"reset={preview.WillReset} transcode={options.Transcode} profile={options.VideoProfile} level={options.VideoLevel} " +
            $"encoder={preview.Encoder ?? "(copy)"} cooldown={options.ArtistCooldown} unknown={preview.UnknownArtistCount} " +
            $"fallbacks={preview.ArtistFallbackCount} attempts={preview.ArtistAttempts} " +
            $"required_bytes={preview.RequiredBytes} available_bytes={preview.AvailableBytes}").ConfigureAwait(false);
        foreach (var path in preview.DeletionPaths)
        {
            await writer.WriteLineAsync($"DELETE {RelativeName(options.DestinationDirectory, path)}").ConfigureAwait(false);
        }
        foreach (var entry in preview.Entries)
        {
            await writer.WriteLineAsync($"{entry.Operation} {RelativeName(options.SourceDirectory, entry.Source.Path)} -> " +
                RelativeName(options.DestinationDirectory, entry.Destination)).ConfigureAwait(false);
        }
    }

    private static string RelativeName(string root, string path) => JsonSerializer.Serialize(Path.GetRelativePath(root, path));

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
        _shutdown.Dispose();
    }
}
