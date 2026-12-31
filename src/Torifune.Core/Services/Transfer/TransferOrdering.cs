using System.Text;
using System.Text.RegularExpressions;

namespace Torifune.Core.Services.Transfer;

public sealed record ArtistTransferOrder(
    IReadOnlyList<TransferSource> Sources, int UnknownCount, int FallbackCount, int Attempts);

public static partial class TransferOrdering
{
    public const int MaximumFiles = 9999;
    public const int MaximumFilesPerFolder = 255;
    public const long MaximumFileBytes = 2L * 1024 * 1024 * 1024;
    public const int MaximumFolders = 3000;
    public const int MaximumDepth = 8;

    [GeneratedRegex(@"\s*\[(?<hash>[A-Za-z0-9_-]{10,12})\](?=(?:\.[^.]+)+$)", RegexOptions.CultureInvariant)]
    private static partial Regex HashSuffix();

    [GeneratedRegex(@"\s+-\s+", RegexOptions.CultureInvariant)]
    private static partial Regex TitleSeparator();

    [GeneratedRegex(@"\s*(?:×|&|＆|_)\s*|\s+x\s+|\s+(?:feat\.?|ft\.?|with)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CollaboratorSeparator();

    [GeneratedRegex(@"(?:\s*[_|｜]\s*|\s+)(?:the first take|official music video|music video|audio only)\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetadataSuffix();

    // 区間ダウンロードで付く " (00.01.30-00.02.00)"。アーティスト名に含めない。
    [GeneratedRegex(@"\s*\(\d{2,}(?:\.\d{2}){2}(?:\.\d{3})?-(?:\d{2,}(?:\.\d{2}){2}(?:\.\d{3})?|end)\)",
        RegexOptions.CultureInvariant)]
    private static partial Regex SectionSuffix();

    [GeneratedRegex(@"\s*\[\d+\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberSuffix();

    public static string DestinationName(string sourcePath) =>
        HashSuffix().Replace(Path.GetFileName(sourcePath), "", 1);

    public static HashSet<string> ArtistKeys(string sourcePath)
    {
        var stem = Path.GetFileNameWithoutExtension(DestinationName(sourcePath)).Normalize(NormalizationForm.FormKC);
        stem = SectionSuffix().Replace(stem, "");
        var separators = TitleSeparator().Matches(stem);
        if (separators.Count == 0)
        {
            return [];
        }

        var separator = separators[^1];
        var artistText = stem[(separator.Index + separator.Length)..];
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artist in CollaboratorSeparator().Split(artistText))
        {
            var normalized = NumberSuffix().Replace(artist.ToLowerInvariant().Trim(), "");
            normalized = MetadataSuffix().Replace(normalized, "");
            var key = string.Concat(normalized.EnumerateRunes().Where(Rune.IsLetterOrDigit));
            if (key == "アイナジエンド")
            {
                key = "ainatheend";
            }
            if (key.Length > 0)
            {
                keys.Add(key);
            }
        }
        return keys;
    }

    public static ArtistTransferOrder Order(
        IReadOnlyList<TransferSource> sources, long seed, int cooldown, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cooldown);
        var random = new Random(unchecked((int)(seed ^ (seed >> 32))));
        var items = sources.Select(source => (Source: source, Keys: ArtistKeys(source.Path))).ToArray();
        var unknown = items.Count(item => item.Keys.Count == 0);
        var largestArtistGroup = items.SelectMany(item => item.Keys).GroupBy(key => key)
            .Select(group => group.Count()).DefaultIfEmpty(0).Max();
        var minimumFallbacks = cooldown == 0 ? 0
            : Math.Max(0, largestArtistGroup - (sources.Count - largestArtistGroup) / cooldown - 1);
        List<TransferSource> best = [];
        var bestFallbacks = int.MaxValue;
        var attempts = 0;
        for (; attempts < 32; attempts++)
        {
            var remaining = items.ToList();
            List<TransferSource> ordered = [];
            Queue<HashSet<string>> recent = [];
            Dictionary<string, int> counts = new(StringComparer.Ordinal);
            var fallbacks = 0;
            while (remaining.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var index = -1;
                for (var attempt = 0; attempt < Math.Min(32, remaining.Count); attempt++)
                {
                    var candidate = random.Next(remaining.Count);
                    if (!remaining[candidate].Keys.Any(counts.ContainsKey))
                    {
                        index = candidate;
                        break;
                    }
                }
                if (index < 0)
                {
                    index = remaining.FindIndex(item => !item.Keys.Any(counts.ContainsKey));
                }
                if (index < 0)
                {
                    var minimum = int.MaxValue;
                    var ties = 0;
                    for (var candidate = 0; candidate < remaining.Count; candidate++)
                    {
                        var conflicts = remaining[candidate].Keys.Count(counts.ContainsKey);
                        if (conflicts < minimum)
                        {
                            minimum = conflicts;
                            index = candidate;
                            ties = 1;
                        }
                        else if (conflicts == minimum && random.Next(++ties) == 0)
                        {
                            index = candidate;
                        }
                    }
                    fallbacks++;
                }
                var selected = remaining[index];
                remaining[index] = remaining[^1];
                remaining.RemoveAt(remaining.Count - 1);
                ordered.Add(selected.Source);
                if (cooldown == 0)
                {
                    continue;
                }
                if (recent.Count >= cooldown)
                {
                    foreach (var key in recent.Dequeue())
                    {
                        if (--counts[key] == 0)
                        {
                            counts.Remove(key);
                        }
                    }
                }
                recent.Enqueue(selected.Keys);
                foreach (var key in selected.Keys)
                {
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
            if (fallbacks < bestFallbacks)
            {
                best = ordered;
                bestFallbacks = fallbacks;
            }
            if (fallbacks == minimumFallbacks)
            {
                attempts++;
                break;
            }
        }
        return new ArtistTransferOrder(best.AsReadOnly(), unknown, bestFallbacks, attempts);
    }

    public static IReadOnlyList<TransferEntry> Layout(
        IReadOnlyList<TransferSource> sources, string destination, bool transcode = false)
    {
        if (sources.Count > MaximumFiles)
        {
            throw new InvalidOperationException($"コピー対象ファイル数は{MaximumFiles}件までです。");
        }
        if (sources.Any(source => source.Length > MaximumFileBytes || source.Length < 0))
        {
            throw new InvalidOperationException("2GiBを超えるファイルは転送できません。");
        }

        var names = sources.ToDictionary(source => source.Path, source =>
        {
            var name = DestinationName(source.Path);
            return transcode ? Path.ChangeExtension(name, ".mp4") : name;
        }, StringComparer.OrdinalIgnoreCase);
        var seen = new Dictionary<(string Name, string Hash, long Size), string>();
        var duplicates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        List<TransferSource> active = [];
        foreach (var source in sources)
        {
            var hash = HashSuffix().Match(Path.GetFileName(source.Path));
            if (hash.Success)
            {
                var identity = (names[source.Path].ToUpperInvariant(), hash.Groups["hash"].Value, source.Length);
                if (seen.TryGetValue(identity, out var previous))
                {
                    duplicates.Add(source.Path, previous);
                    continue;
                }
                seen.Add(identity, source.Path);
            }
            active.Add(source);
        }

        var counts = active.GroupBy(source => names[source.Path], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var reserved = counts.Where(pair => pair.Value == 1).Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> numbers = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> destinations = new(StringComparer.OrdinalIgnoreCase);
        var folderCount = active.Count < MaximumFilesPerFolder ? 1
            : Math.Max(2, (active.Count + MaximumFilesPerFolder - 1) / MaximumFilesPerFolder);
        for (var index = 0; index < active.Count; index++)
        {
            var source = active[index];
            var name = names[source.Path];
            if (counts[name] > 1)
            {
                var number = numbers.GetValueOrDefault(name);
                string candidate;
                do
                {
                    candidate = $"{Path.GetFileNameWithoutExtension(name)} [{number++}]{Path.GetExtension(name)}";
                } while (!reserved.Add(candidate));
                numbers[name] = number;
                name = candidate;
            }
            var folderIndex = index % folderCount;
            destinations.Add(source.Path, Path.Combine(
                folderIndex == 0 ? destination : Path.Combine(destination, folderIndex.ToString("D3")), name));
        }

        return Array.AsReadOnly(sources.Select(source =>
        {
            var duplicate = duplicates.GetValueOrDefault(source.Path);
            return new TransferEntry(source, destinations[duplicate ?? source.Path],
                duplicate is not null ? TransferOperation.Duplicate
                    : transcode ? TransferOperation.Transcode : TransferOperation.Copy,
                duplicate);
        }).ToArray());
    }
}
