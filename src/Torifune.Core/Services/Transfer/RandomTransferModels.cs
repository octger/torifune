namespace Torifune.Core.Services.Transfer;

public sealed record RandomTransferOptions
{
    public string SourceDirectory { get; init; } = "";
    public string DestinationDirectory { get; init; } = "";
    public string Extensions { get; init; } = "mp4,m4v,mov";
    public bool Recursive { get; init; }
    public bool ResetWhenNewFilesExist { get; init; }
    public long? Seed { get; init; }
    public int ArtistCooldown { get; init; } = 1;
    public bool Transcode { get; init; }
    public string VideoProfile { get; init; } = "main";
    public string VideoLevel { get; init; } = "3.1";
}

public enum TransferOperation
{
    Copy,
    Transcode,
    Duplicate,
    ExistingSameContent,
    ExistingDifferentContent,
    ExistingTranscode,
}

public sealed record TransferSource(string Path, long Length, DateTime LastWriteTimeUtc);

public sealed record TransferEntry(
    TransferSource Source,
    string Destination,
    TransferOperation Operation,
    string? DuplicateOf = null)
{
    public long EstimatedBytes { get; init; }
    public bool WillTransfer => Operation is TransferOperation.Copy or TransferOperation.Transcode;
    public string SourceName => System.IO.Path.GetFileName(Source.Path);
    public string Description => Operation switch
    {
        TransferOperation.Copy => "コピー",
        TransferOperation.Transcode => "MP4変換",
        TransferOperation.Duplicate => "スキップ: 同一ID・サイズ",
        TransferOperation.ExistingSameContent => "スキップ: 同名・内容一致",
        TransferOperation.ExistingDifferentContent => "スキップ: 同名・内容相違",
        TransferOperation.ExistingTranscode => "スキップ: 変換先に同名",
        _ => throw new InvalidOperationException("不明な転送処理です。"),
    };
}

public sealed class TransferPreview
{
    internal TransferPreview(
        RandomTransferOptions options,
        IReadOnlyList<TransferEntry> entries,
        IReadOnlyList<TransferSource> sources,
        IReadOnlyList<TransferPathSnapshot> destinationSnapshot,
        bool destinationExists,
        bool willReset,
        long seed,
        int unknownArtists,
        int artistFallbacks,
        int artistAttempts,
        long requiredBytes,
        long availableBytes,
        string? encoder)
    {
        Options = options;
        Entries = entries;
        Sources = sources;
        DestinationSnapshot = destinationSnapshot;
        DestinationExists = destinationExists;
        WillReset = willReset;
        Seed = seed;
        UnknownArtistCount = unknownArtists;
        ArtistFallbackCount = artistFallbacks;
        ArtistAttempts = artistAttempts;
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
        Encoder = encoder;
    }

    public RandomTransferOptions Options { get; }
    public IReadOnlyList<TransferEntry> Entries { get; }
    public bool WillReset { get; }
    public long Seed { get; }
    public int UnknownArtistCount { get; }
    public int ArtistFallbackCount { get; }
    public int ArtistAttempts { get; }
    public long RequiredBytes { get; }
    public long AvailableBytes { get; }
    public int TransferCount => Entries.Count(entry => entry.WillTransfer);
    public int SkipCount => Entries.Count - TransferCount;
    public IReadOnlyList<string> DeletionPaths => WillReset
        ? Array.AsReadOnly(DestinationSnapshot.Select(entry => entry.Path).ToArray())
        : Array.Empty<string>();

    internal IReadOnlyList<TransferSource> Sources { get; }
    internal IReadOnlyList<TransferPathSnapshot> DestinationSnapshot { get; }
    internal bool DestinationExists { get; }
    internal string? Encoder { get; }
}

internal sealed record TransferPathSnapshot(
    string Path, bool IsDirectory, long Length, DateTime LastWriteTimeUtc);

public enum TransferPhase
{
    Checking,
    Deleting,
    Transferring,
}

public sealed record TransferProgress(int CompletedCount, int TotalCount, double FilePercent, string Message)
{
    private static readonly TimeSpan MaximumEstimate = TimeSpan.FromDays(365);

    public double Percent => TotalCount == 0 ? 0
        : Math.Clamp((CompletedCount + FilePercent / 100) / TotalCount * 100, 0, 100);

    public TransferPhase Phase { get; init; }

    public TransferEntry? CurrentEntry { get; init; }

    public long ProcessedBytes { get; init; }

    public long TotalBytes { get; init; }

    /// <summary>
    /// 転送量で重み付けした進捗率。変換時の転送量は再生時間に比例する見積もりのため、処理時間の比率として扱える。
    /// 転送量が不明な場合はファイル数ベースの <see cref="Percent"/> を返す。
    /// </summary>
    public double WeightedPercent => TotalBytes > 0
        ? Math.Clamp((double)ProcessedBytes / TotalBytes * 100, 0, 100) : Percent;

    /// <summary>経過時間と <see cref="WeightedPercent"/> から推定した残り時間。推定できない場合はnull。</summary>
    public TimeSpan? EstimateRemaining(TimeSpan elapsed)
    {
        var percent = WeightedPercent;
        if (elapsed <= TimeSpan.Zero || percent <= 0)
        {
            return null;
        }
        var seconds = elapsed.TotalSeconds * (100 - percent) / percent;
        return seconds <= MaximumEstimate.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }
}

public sealed record TransferResult(int CopiedCount, int TranscodedCount, int SkippedCount, string ReportPath);
