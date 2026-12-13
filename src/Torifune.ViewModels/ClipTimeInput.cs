using System.Text.RegularExpressions;

namespace Torifune.ViewModels;

public static class ClipTimeInput
{
    public static string FormatClock(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    internal static string NormalizeTimeInput(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }
        var digits = new string(raw.Where(char.IsDigit).Take(6).ToArray());
        return digits.Length switch
        {
            <= 2 => digits,
            <= 4 => $"{digits[..2]}:{digits[2..]}",
            _ => $"{digits[..2]}:{digits[2..4]}:{digits[4..]}"
        };
    }

    internal static bool TryParseTimeValue(string? value, out int? seconds, bool allowEmpty = false)
    {
        seconds = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return allowEmpty;
        }
        var trimmed = value.Trim();
        if (!Regex.IsMatch(trimmed, "^\\d{2}:\\d{2}:\\d{2}$") ||
            !int.TryParse(trimmed[..2], out var hours) ||
            !int.TryParse(trimmed[3..5], out var minutes) ||
            !int.TryParse(trimmed[6..8], out var secondsPart) ||
            minutes > 59 || secondsPart > 59)
        {
            return false;
        }
        seconds = hours * 3600 + minutes * 60 + secondsPart;
        return true;
    }
}
