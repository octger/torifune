using System.Text.RegularExpressions;

namespace Torifune.Core.Services.PostProcessing;

/// <summary>Torifune と yt-dlp が処理途中に作るファイルを一覧や取り込みから除くための判定。</summary>
internal static partial class MediaWorkFiles
{
    public static bool IsWorkFile(string path)
    {
        var fileName = Path.GetFileName(path);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return fileName.Contains(".torifune-", StringComparison.OrdinalIgnoreCase) ||
               stem.EndsWith(".temp", StringComparison.OrdinalIgnoreCase) ||
               YtdlpFormatPart().IsMatch(stem);
    }

    // yt-dlp は映像と音声を "title.f137.mp4" や "title.f251-drc.webm" の名前で保存してから結合する。
    [GeneratedRegex(@"\.f\d+(?:-[0-9A-Za-z]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex YtdlpFormatPart();
}
