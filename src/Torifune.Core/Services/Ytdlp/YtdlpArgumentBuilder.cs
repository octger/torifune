using System.Globalization;
using Torifune.Core.Models;

namespace Torifune.Core.Services.Ytdlp;

/// <summary>
/// DownloadOptions から yt-dlp の引数リストを構築する。
/// 引数は常に配列で渡し、シェル文字列連結は行わない(インジェクション対策)。
/// </summary>
public static class YtdlpArgumentBuilder
{
    /// <summary>進捗行のプレフィックス。</summary>
    public const string ProgressPrefix = "[TORIFUNE];";

    /// <summary>完了ファイルパス行のプレフィックス。</summary>
    public const string FilePathPrefix = "[TORIFUNE:FILE]";

    private const string ProgressTemplate =
        ProgressPrefix +
        "%(progress.status)s;%(progress.downloaded_bytes)s;%(progress.total_bytes)s;" +
        "%(progress.total_bytes_estimate)s;%(progress.speed)s;%(progress.eta)s";

    /// <summary>全実行に共通する出力安定化フラグ。</summary>
    public static IReadOnlyList<string> BaseArgs { get; } =
    [
        "--ignore-config",
        "--no-warnings",
        "--color", "never",
        "--encoding", "utf-8",
    ];

    /// <summary>メタデータ取得用の引数を構築する。</summary>
    public static List<string> BuildFetchInfoArgs(string url, string? denoPath = null)
    {
        var args = new List<string>(BaseArgs)
        {
            "--skip-download",
            "--flat-playlist",   // プレイリストは軽量取得(単一動画には影響しない)
            "--dump-single-json",
        };
        AddJsRuntime(args, denoPath);
        args.Add("--");
        args.Add(url);
        return args;
    }

    /// <summary>ダウンロード実行用の引数を構築する。</summary>
    public static List<string> BuildDownloadArgs(
        DownloadOptions options,
        string ffmpegDirectory,
        string? denoPath = null)
    {
        var hasSection = options.StartTimeSeconds is not null || options.EndTimeSeconds is not null;
        var args = new List<string>(BaseArgs)
        {
            "--no-playlist",     // P2: 単一動画のみ(プレイリストは P4)
            "--newline",
            "--progress",        // --print が implies する quiet 下でも進捗を出す
            "--progress-delta", "0.5",
            "--progress-template", ProgressTemplate,
            "--print", "after_move:" + FilePathPrefix + "%(filepath)s",
            "--no-simulate",
            "--ffmpeg-location", ffmpegDirectory,
            "-P", options.OutputDirectory,
            "-o", hasSection
                ? AddSectionToTemplate(options.OutputTemplate, options.StartTimeSeconds, options.EndTimeSeconds)
                : options.OutputTemplate,
        };
        AddJsRuntime(args, denoPath);

        if (options.AudioOnly)
        {
            args.Add("-x");
            if (!string.IsNullOrWhiteSpace(options.AudioFormat))
            {
                args.Add("--audio-format");
                args.Add(options.AudioFormat);
            }
        }

        if (!string.IsNullOrWhiteSpace(options.FormatString))
        {
            args.Add("-f");
            args.Add(options.FormatString);
        }

        if (!string.IsNullOrWhiteSpace(options.FormatSort))
        {
            args.Add("-S");
            args.Add(options.FormatSort);
        }

        if (hasSection)
        {
            var start = (options.StartTimeSeconds ?? 0).ToString(CultureInfo.InvariantCulture);
            var end = options.EndTimeSeconds?.ToString(CultureInfo.InvariantCulture) ?? "inf";

            args.Add("--download-sections");
            args.Add($"*{start}-{end}");
            // 区間取得は yt-dlp が FFmpeg に任せるため進捗行が出ない。FFmpeg 自身の進捗を stdout に出させる。
            args.Add("--downloader-args");
            args.Add("ffmpeg:-nostats -progress pipe:1");
        }

        if (!string.IsNullOrWhiteSpace(options.RemuxTo))
        {
            args.Add("--remux-video");
            args.Add(options.RemuxTo);
        }

        if (!string.IsNullOrWhiteSpace(options.MergeOutputFormat))
        {
            args.Add("--merge-output-format");
            args.Add(options.MergeOutputFormat);
        }

        args.Add("--");
        args.Add(options.Url);
        return args;
    }

    /// <summary>
    /// 同じ動画の別区間が同名になると、yt-dlp は既存ファイルを取得済みとみなして何もしない。
    /// 区間をファイル名に含めて区別する。末尾の [ID] を使う処理があるため、既定の ID 表記より前に入れる。
    /// </summary>
    internal static string AddSectionToTemplate(string template, double? startSeconds, double? endSeconds)
    {
        if (template.Contains("%(section_", StringComparison.Ordinal))
        {
            return template;
        }

        var end = endSeconds is { } value ? FormatSectionTime(value) : "end";
        var section = $" ({FormatSectionTime(startSeconds ?? 0)}-{end})";
        foreach (var suffix in new[] { " [%(id)s].%(ext)s", ".%(ext)s" })
        {
            if (template.EndsWith(suffix, StringComparison.Ordinal))
            {
                return template[..^suffix.Length] + section + suffix;
            }
        }
        return template + section;
    }

    private static string FormatSectionTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"{(int)time.TotalHours:D2}.{time.Minutes:D2}.{time.Seconds:D2}");
        return time.Milliseconds == 0
            ? text
            : text + string.Create(CultureInfo.InvariantCulture, $".{time.Milliseconds:D3}");
    }

    private static void AddJsRuntime(List<string> args, string? denoPath)
    {
        if (!string.IsNullOrWhiteSpace(denoPath))
        {
            args.Add("--js-runtimes");
            args.Add("deno:" + denoPath);
        }
    }
}
