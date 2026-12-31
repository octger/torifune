using System.Diagnostics;
using System.Globalization;
using Torifune.Core.Models;

namespace Torifune.Core.Services.Ytdlp;

/// <summary>区間ダウンロード中に FFmpeg が出力する -progress の key=value 行を進捗へ変換する。</summary>
internal sealed class FfmpegSectionProgressParser(double? startSeconds, double? endSeconds)
{
    private readonly double? _durationSeconds = endSeconds - (startSeconds ?? 0);
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private long? _downloadedBytes;
    private double _positionSeconds;

    /// <summary>FFmpeg の進捗ブロックの終わりで進捗を返す。それ以外の行は null。</summary>
    public DownloadProgress? TryParse(string line)
    {
        if (TryReadLong(line, "total_size=", out var size))
        {
            _downloadedBytes = size;
            return null;
        }
        if (TryReadLong(line, "out_time_us=", out var microseconds))
        {
            _positionSeconds = Math.Max(0, microseconds / 1_000_000.0);
            return null;
        }
        if (!line.StartsWith("progress=", StringComparison.Ordinal))
        {
            return null;
        }

        double? percent = null;
        TimeSpan? eta = null;
        var elapsed = _elapsed.Elapsed.TotalSeconds;
        if (_durationSeconds is > 0 && _positionSeconds > 0)
        {
            percent = Math.Clamp(_positionSeconds / _durationSeconds.Value * 100, 0, 100);
            var remaining = Math.Max(0, _durationSeconds.Value - _positionSeconds) / _positionSeconds * elapsed;
            eta = TimeSpan.FromSeconds(Math.Min(remaining, TimeSpan.FromDays(1).TotalSeconds));
        }
        return new DownloadProgress(
            DownloadState.Downloading,
            percent,
            _downloadedBytes,
            null,
            _downloadedBytes is { } bytes && elapsed > 0 ? bytes / elapsed : null,
            eta,
            null);
    }

    private static bool TryReadLong(string line, string key, out long value)
    {
        value = 0;
        return line.StartsWith(key, StringComparison.Ordinal) &&
               long.TryParse(line.AsSpan(key.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
