namespace Torifune.Core.Services.PostProcessing;

public static class MediaOutputIntegrity
{
    private static readonly TimeSpan MinimumAllowedDifference = TimeSpan.FromSeconds(2);
    private const double MaximumAllowedDifferenceRatio = 0.01;
    private const int MaximumWarningLines = 20;

    public static void ValidateDuration(TimeSpan? inputDuration, TimeSpan? outputDuration)
    {
        if (inputDuration is null || inputDuration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "元ファイルの再生時間を取得できないため、変換結果を検証できません。元ファイルは保持されています。");
        }

        if (outputDuration is null || outputDuration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "変換後ファイルの再生時間を取得できないため、変換結果を採用できません。元ファイルは保持されています。");
        }

        var allowedDifference = TimeSpan.FromTicks(Math.Max(
            MinimumAllowedDifference.Ticks,
            (long)(inputDuration.Value.Ticks * MaximumAllowedDifferenceRatio)));
        if (inputDuration.Value - outputDuration.Value <= allowedDifference)
        {
            return;
        }

        throw new InvalidOperationException(
            $"変換後ファイルの再生時間が元ファイルより大幅に短いため、変換結果を採用できません" +
            $"（変換前 {inputDuration.Value.TotalSeconds:0.###} 秒、変換後 {outputDuration.Value.TotalSeconds:0.###} 秒）。" +
            "元ファイルは保持されています。");
    }

    public static string? SummarizeWarnings(string standardError)
    {
        var lines = standardError
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .TakeLast(MaximumWarningLines)
            .ToArray();
        return lines.Length == 0 ? null : string.Join(" | ", lines);
    }
}
