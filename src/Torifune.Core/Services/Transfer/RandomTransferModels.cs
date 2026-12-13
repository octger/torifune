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

public sealed record TransferProgress(int CompletedCount, int TotalCount, double FilePercent, string Message)
{
    public double Percent => TotalCount == 0 ? 0
        : Math.Clamp((CompletedCount + FilePercent / 100) / TotalCount * 100, 0, 100);
}

public sealed record TransferResult(int CopiedCount, int TranscodedCount, int SkippedCount, string ReportPath);
