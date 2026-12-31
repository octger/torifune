using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Torifune.Core.Platform;

namespace Torifune.Core.Services.Tools;

/// <summary>
/// yt-dlp / ffmpeg / Deno を GitHub 公式リリースから取得・更新する。
/// バイナリは配布物に同梱せず、ユーザーの明示同意後にユーザー環境へダウンロードする。
/// </summary>
public sealed class ToolManager : IToolManager
{
    private const string YtdlpDownloadBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    private const string FfmpegDownloadBase = "https://github.com/yt-dlp/FFmpeg-Builds/releases/latest/download/";
    private const string DenoDownloadBase = "https://github.com/denoland/deno/releases/latest/download/";
    private const string YtdlpChecksumManifest = "SHA2-256SUMS";
    private const string FfmpegChecksumManifest = "checksums.sha256";

    private readonly IAppPaths _paths;
    private readonly HttpClient _http;
    private readonly ILogger<ToolManager> _logger;

    public ToolManager(IAppPaths paths, HttpClient http, ILogger<ToolManager> logger)
    {
        _paths = paths;
        _http = http;
        _logger = logger;
    }

    public string YtdlpPath => Path.Combine(_paths.ToolsDirectory, YtdlpAssetName);

    public string FfmpegDirectory => Path.Combine(_paths.ToolsDirectory, "ffmpeg");

    public string FfmpegPath => Path.Combine(FfmpegDirectory, ExecutableName("ffmpeg"));

    private string FfprobePath => Path.Combine(FfmpegDirectory, ExecutableName("ffprobe"));

    public string? DenoPath => File.Exists(ManagedDenoPath) ? ManagedDenoPath : null;

    private string ManagedDenoPath => Path.Combine(_paths.ToolsDirectory, ExecutableName("deno"));

    public async Task<IReadOnlyList<ToolStatus>> GetStatusAsync(CancellationToken ct = default) =>
        await Task.WhenAll(GetYtdlpStatusAsync(ct), GetFfmpegStatusAsync(ct), GetDenoStatusAsync(ct))
            .ConfigureAwait(false);

    private async Task<ToolStatus> GetYtdlpStatusAsync(CancellationToken ct) =>
        CreateStatus(
            ToolKind.Ytdlp,
            await TryGetVersionAsync(YtdlpPath, "--version", ct).ConfigureAwait(false),
            YtdlpPath);

    private async Task<ToolStatus> GetFfmpegStatusAsync(CancellationToken ct)
    {
        // ffmpeg だけ展開された状態も未導入とみなす。
        var versions = await Task.WhenAll(
                TryGetVersionAsync(FfmpegPath, "-version", ct),
                TryGetVersionAsync(FfprobePath, "-version", ct))
            .ConfigureAwait(false);
        return CreateStatus(ToolKind.Ffmpeg, versions[1] is null ? null : versions[0], FfmpegPath);
    }

    private async Task<ToolStatus> GetDenoStatusAsync(CancellationToken ct)
    {
        foreach (var path in new[] { ManagedDenoPath, FindOnPath(ExecutableName("deno")) })
        {
            if (path is not null &&
                await TryGetVersionAsync(path, "--version", ct).ConfigureAwait(false) is { } version)
            {
                return CreateStatus(ToolKind.Deno, version, path);
            }
        }
        return CreateStatus(ToolKind.Deno, null, ManagedDenoPath);
    }

    /// <summary>複数行の版情報は "ffmpeg version N-xxxxx ..." のような先頭行だけを使う。</summary>
    private static ToolStatus CreateStatus(ToolKind kind, string? version, string path) =>
        version is null
            ? new ToolStatus(kind, false, null, null)
            : new ToolStatus(kind, true, version.Split('\n')[0].Trim(), path);

    private static string? FindOnPath(string fileName) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), fileName))
            .FirstOrDefault(File.Exists);

    public async Task DownloadMissingToolsAsync(
        ToolDownloadConsent consent,
        IProgress<ToolProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!consent.Accepted)
        {
            throw new InvalidOperationException("依存ツールのダウンロードにはユーザーの明示同意が必要です。");
        }

        // 壊れた実行ファイルも取得し直せるよう、存在ではなく起動できるかで判定する。
        var missing = (await GetStatusAsync(ct).ConfigureAwait(false))
            .Where(status => !status.IsInstalled)
            .Select(status => status.Kind)
            .ToHashSet();
        if (missing.Contains(ToolKind.Ytdlp))
        {
            await DownloadYtdlpAsync(progress, ct).ConfigureAwait(false);
        }

        if (missing.Contains(ToolKind.Ffmpeg))
        {
            await DownloadFfmpegAsync(progress, ct).ConfigureAwait(false);
        }

        if (missing.Contains(ToolKind.Deno))
        {
            await DownloadDenoAsync(progress, ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> UpdateYtdlpAsync(IProgress<ToolProgress>? progress = null, CancellationToken ct = default)
    {
        if (!File.Exists(YtdlpPath))
        {
            throw new InvalidOperationException(
                "yt-dlp は未導入です。依存ツールの同意画面からダウンロードしてください。");
        }

        // yt-dlp 自身の自己更新機能を利用する(チャネル固定: stable)
        progress?.Report(new ToolProgress(ToolKind.Ytdlp, "更新確認中", null));
        var psi = new ProcessStartInfo(YtdlpPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--update-to");
        psi.ArgumentList.Add("stable");

        var (exitCode, stdout, stderr) = await RunToolAsync(psi, ct).ConfigureAwait(false);
        _logger.LogInformation("yt-dlp update result: exitCode={ExitCode}, {Output}", exitCode, stdout.Trim());
        return InterpretUpdateResult(exitCode, stdout, stderr);
    }

    /// <summary>yt-dlp の自己更新結果を判定する。更新したら true、最新なら false、失敗なら例外。</summary>
    internal static bool InterpretUpdateResult(int exitCode, string stdout, string stderr)
    {
        if (exitCode == 0)
        {
            return stdout.Contains("Updated yt-dlp to", StringComparison.OrdinalIgnoreCase);
        }

        var lines = (stderr + "\n" + stdout)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var detail = lines.LastOrDefault(line => line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault()
            ?? $"終了コード {exitCode}";
        throw new InvalidOperationException($"yt-dlp を更新できませんでした: {detail}");
    }

    // ---- yt-dlp ----

    private async Task DownloadYtdlpAsync(IProgress<ToolProgress>? progress, CancellationToken ct)
    {
        var assetName = YtdlpAssetName;
        var url = YtdlpDownloadBase + assetName;
        _logger.LogInformation("Downloading yt-dlp from {Url}", url);

        var tempFile = Path.Combine(_paths.ToolsDirectory, assetName + ".tmp");
        try
        {
            await DownloadFileAsync(url, tempFile, ToolKind.Ytdlp, progress, ct).ConfigureAwait(false);

            // 公式チェックサム(SHA2-256SUMS)で検証
            progress?.Report(new ToolProgress(ToolKind.Ytdlp, "検証中", null));
            await VerifyChecksumAsync(
                    tempFile,
                    YtdlpDownloadBase + YtdlpChecksumManifest,
                    assetName,
                    ct)
                .ConfigureAwait(false);

            File.Move(tempFile, YtdlpPath, overwrite: true);
            MakeExecutableIfNeeded(YtdlpPath);
            progress?.Report(new ToolProgress(ToolKind.Ytdlp, "完了", 100));
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    // ---- ffmpeg ----

    private async Task DownloadFfmpegAsync(IProgress<ToolProgress>? progress, CancellationToken ct)
    {
        var assetName = FfmpegAssetName;
        var url = FfmpegDownloadBase + assetName;
        _logger.LogInformation("Downloading ffmpeg from {Url}", url);

        var tempZip = Path.Combine(_paths.ToolsDirectory, assetName + ".tmp");
        try
        {
            await DownloadFileAsync(url, tempZip, ToolKind.Ffmpeg, progress, ct).ConfigureAwait(false);

            progress?.Report(new ToolProgress(ToolKind.Ffmpeg, "検証中", null));
            await VerifyChecksumAsync(
                    tempZip,
                    FfmpegDownloadBase + FfmpegChecksumManifest,
                    assetName,
                    ct)
                .ConfigureAwait(false);

            progress?.Report(new ToolProgress(ToolKind.Ffmpeg, "展開中", null));
            // zip 内の bin/ffmpeg.exe, bin/ffprobe.exe のみ抽出(トップレベルフォルダ名は可変)
            await InstallFromArchiveAsync(tempZip, FfmpegDirectory, [ExecutableName("ffmpeg"), ExecutableName("ffprobe")], ct)
                .ConfigureAwait(false);
            progress?.Report(new ToolProgress(ToolKind.Ffmpeg, "完了", 100));
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
        }
    }

    // ---- Deno ----

    private async Task DownloadDenoAsync(IProgress<ToolProgress>? progress, CancellationToken ct)
    {
        var assetName = DenoAssetName;
        var url = DenoDownloadBase + assetName;
        _logger.LogInformation("Downloading Deno from {Url}", url);

        var tempZip = Path.Combine(_paths.ToolsDirectory, assetName + ".tmp");
        try
        {
            await DownloadFileAsync(url, tempZip, ToolKind.Deno, progress, ct).ConfigureAwait(false);

            progress?.Report(new ToolProgress(ToolKind.Deno, "検証中", null));
            await VerifyChecksumAsync(tempZip, url + ".sha256sum", assetName, ct).ConfigureAwait(false);

            progress?.Report(new ToolProgress(ToolKind.Deno, "展開中", null));
            await InstallFromArchiveAsync(tempZip, _paths.ToolsDirectory, [ExecutableName("deno")], ct)
                .ConfigureAwait(false);
            progress?.Report(new ToolProgress(ToolKind.Deno, "完了", 100));
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                File.Delete(tempZip);
            }
        }
    }

    // ---- 共通ヘルパ ----

    /// <summary>
    /// アーカイブから指定した実行ファイルを取り出す。すべて展開し終えてから配置するので、
    /// 途中で止まっても書きかけの実行ファイルが残らない。
    /// </summary>
    internal static async Task InstallFromArchiveAsync(
        string archivePath,
        string destinationDirectory,
        IReadOnlyList<string> fileNames,
        CancellationToken ct)
    {
        Directory.CreateDirectory(destinationDirectory);
        var staging = Path.Combine(destinationDirectory, $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                foreach (var fileName in fileNames)
                {
                    var entry = archive.Entries.FirstOrDefault(entry => Path.GetFileName(entry.FullName) == fileName)
                        ?? throw new InvalidOperationException($"アーカイブに {fileName} が見つかりませんでした。");
                    await using var source = entry.Open();
                    await using var target = File.Create(Path.Combine(staging, fileName));
                    await source.CopyToAsync(target, ct).ConfigureAwait(false);
                }
            }

            foreach (var fileName in fileNames)
            {
                var destination = Path.Combine(destinationDirectory, fileName);
                File.Move(Path.Combine(staging, fileName), destination, overwrite: true);
                MakeExecutableIfNeeded(destination);
            }
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private async Task DownloadFileAsync(
        string url, string destPath, ToolKind kind, IProgress<ToolProgress>? progress, CancellationToken ct)
    {
        using var response = await _http
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength;
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dest = File.Create(destPath);

        var buffer = new byte[81920];
        long read = 0;
        int n;
        while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await dest.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            read += n;
            if (total is > 0)
            {
                progress?.Report(new ToolProgress(kind, "ダウンロード中", read * 100.0 / total.Value));
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private async Task VerifyChecksumAsync(
        string filePath,
        string manifestUrl,
        string assetName,
        CancellationToken ct)
    {
        string manifest;
        try
        {
            manifest = await _http.GetStringAsync(manifestUrl, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"{assetName} の公式チェックサムを取得できないため、インストールを中止しました。",
                ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"{assetName} の公式チェックサム取得がタイムアウトしたため、インストールを中止しました。",
                ex);
        }

        var expected = ParseChecksum(manifest, assetName)
            ?? throw new InvalidOperationException(
                $"公式チェックサム一覧に {assetName} がないため、インストールを中止しました。");
        var actual = await ComputeSha256Async(filePath, ct).ConfigureAwait(false);
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{assetName} のチェックサム検証に失敗したため、インストールを中止しました。");
        }

        _logger.LogInformation("Checksum verified: {AssetName} sha256={Checksum}", assetName, actual);
    }

    internal static string? ParseChecksum(string manifest, string assetName)
    {
        // Deno の Windows 版は PowerShell の Get-FileHash | Format-List 形式で、対象は1ファイルだけ。
        var formatList = Regex.Match(
            manifest,
            @"^Hash\s*:\s*(?<hash>[0-9A-Fa-f]{64})\s*$\s*^Path\s*:\s*(?<path>.+?)\s*$",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);
        if (formatList.Success)
        {
            return formatList.Groups["path"].Value.Split('\\', '/')[^1]
                .Equals(assetName, StringComparison.OrdinalIgnoreCase)
                ? formatList.Groups["hash"].Value
                : null;
        }

        foreach (var line in manifest.Split('\n'))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            var fileName = parts[^1].TrimStart('*');
            if (!string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var checksum = parts[0];
            return checksum.Length == 64 && checksum.All(Uri.IsHexDigit)
                ? checksum
                : null;
        }

        return null;
    }

    private static async Task<string?> TryGetVersionAsync(string exePath, string arg, CancellationToken ct)
    {
        if (!File.Exists(exePath))
        {
            return null;
        }

        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add(arg);

            var (exitCode, output, _) = await RunToolAsync(psi, ct).ConfigureAwait(false);
            return exitCode == 0 ? output.Trim() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunToolAsync(
        ProcessStartInfo startInfo,
        CancellationToken ct)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"{Path.GetFileName(startInfo.FileName)} の起動に失敗しました。");
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return (process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 既に終了済み
            }
            throw;
        }
    }

    private static string YtdlpAssetName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "yt-dlp.exe"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "yt-dlp_macos"
        : "yt-dlp";

    private static string FfmpegAssetName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "ffmpeg-master-latest-win64-gpl.zip"
            : "ffmpeg-master-latest-linux64-gpl.tar.xz"; // Linux/macOS は将来対応

    private static string DenoAssetName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "deno-x86_64-pc-windows-msvc.zip"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "deno-aarch64-apple-darwin.zip"
        : "deno-x86_64-unknown-linux-gnu.zip";

    private static string ExecutableName(string baseName) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? baseName + ".exe" : baseName;

    private static void MakeExecutableIfNeeded(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }
}
