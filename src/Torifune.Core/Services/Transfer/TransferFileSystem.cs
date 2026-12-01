using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Torifune.Core.Services.Transfer;

internal static class TransferFileSystem
{
    internal const string PreservedDirectory = "System Volume Information";

    internal static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new ArgumentException("ローカルフォルダの絶対パスを指定してください。");
        }
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        EnsureNoLinks(fullPath);
        if (File.Exists(fullPath))
        {
            throw new IOException("フォルダの指定先に同名のファイルがあります。");
        }
        if (!OperatingSystem.IsWindows())
        {
            return fullPath;
        }

        // 8.3短縮名や末尾ドットによる別表記でも、コピー元との重複を検出する。
        Stack<string> missing = new();
        var existing = fullPath;
        while (!Directory.Exists(existing))
        {
            if (File.Exists(existing))
            {
                throw new IOException("フォルダの指定先に同名のファイルがあります。");
            }
            missing.Push(Path.GetFileName(existing));
            existing = Path.GetDirectoryName(existing)
                ?? throw new DirectoryNotFoundException("ドライブが準備できていません。");
        }
        const uint openExisting = 3;
        const uint fileFlagBackupSemantics = 0x02000000;
        using var handle = CreateFile(existing, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, openExisting, fileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "フォルダの実体を確認できません。");
        }
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "フォルダの実体パスを取得できません。");
        }
        var resolved = buffer.ToString();
        if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("ネットワーク共有ではなくローカルフォルダを指定してください。");
        }
        if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            resolved = resolved[4..];
        }
        while (missing.TryPop(out var segment))
        {
            resolved = Path.Combine(resolved, segment);
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(
        SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);

    internal static bool IsWithin(string path, string directory) =>
        string.Equals(path, directory, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static bool Overlap(string first, string second) =>
        IsWithin(first, second) || IsWithin(second, first);

    internal static void EnsureNoLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("シンボリックリンク・ジャンクション経由の転送はできません。");
                }
            }
            catch (FileNotFoundException)
            {
                // 作成予定の出力先でも、存在する親フォルダは検証する。
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }

    internal static HashSet<string>? ParseExtensions(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        HashSet<string> extensions = new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var extension = item.StartsWith('.') ? item : "." + item;
            if (extension.Length <= 1 || extension[1..].Any(character =>
                    !char.IsLetterOrDigit(character)))
            {
                throw new ArgumentException("拡張子は mp4,m4v,mov のようにカンマで区切って指定してください。");
            }
            extensions.Add(extension);
        }
        if (extensions.Count == 0)
        {
            throw new ArgumentException("拡張子が指定されていません。全ファイルの場合は欄を空にしてください。");
        }
        return extensions;
    }

    internal static IReadOnlyList<TransferSource> CollectSources(RandomTransferOptions options, CancellationToken ct)
    {
        var extensions = ParseExtensions(options.Extensions);
        List<TransferSource> sources = [];
        Stack<string> pending = new();
        pending.Push(options.SourceDirectory);
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            EnsureNoLinks(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (isDirectory && !options.Recursive)
                {
                    continue;
                }
                if (!isDirectory && extensions is not null && !extensions.Contains(Path.GetExtension(path)))
                {
                    continue;
                }
                EnsureNoLinks(path);
                if (isDirectory)
                {
                    pending.Push(path);
                    continue;
                }
                var file = new FileInfo(path);
                if (file.Length > TransferOrdering.MaximumFileBytes)
                {
                    throw new InvalidOperationException($"2GiBを超えるファイルがあります: {file.Name}");
                }
                if (options.Transcode && !new[] { ".mp4", ".m4v", ".mov" }
                    .Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("MP4変換の入力は mp4、m4v、mov のみです。");
                }
                sources.Add(new TransferSource(path, file.Length, file.LastWriteTimeUtc));
                if (sources.Count > TransferOrdering.MaximumFiles)
                {
                    throw new InvalidOperationException("コピー対象ファイル数は9999件までです。");
                }
            }
        }
        return Array.AsReadOnly(sources.OrderBy(source => source.Path, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    internal static IReadOnlyList<TransferPathSnapshot> CaptureDestination(string root, CancellationToken ct)
    {
        EnsureNoLinks(root);
        if (!Directory.Exists(root))
        {
            return Array.Empty<TransferPathSnapshot>();
        }
        List<TransferPathSnapshot> entries = [];
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            EnsureNoLinks(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (directory.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(path).Equals(PreservedDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                EnsureNoLinks(path);
                var isDirectory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
                var file = new FileInfo(path);
                entries.Add(new TransferPathSnapshot(path, isDirectory,
                    isDirectory ? 0 : file.Length,
                    isDirectory ? Directory.GetLastWriteTimeUtc(path) : file.LastWriteTimeUtc));
                if (isDirectory)
                {
                    pending.Push(path);
                }
            }
        }
        return Array.AsReadOnly(entries.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    internal static void ValidateLayout(
        IReadOnlyList<TransferEntry> entries, IReadOnlyList<TransferPathSnapshot> existing,
        string root, bool reset)
    {
        var current = reset ? Array.Empty<TransferPathSnapshot>() : existing;
        var planned = entries.Where(entry => entry.WillTransfer).Select(entry => entry.Destination).ToArray();
        foreach (var path in planned)
        {
            var name = Path.GetFileName(path);
            if (name.Length > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
                Regex.IsMatch(name, @"^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                throw new IOException($"転送先で使用できないファイル名です: {name}");
            }
        }
        var files = current.Where(entry => !entry.IsDirectory).Select(entry => entry.Path)
            .Concat(planned).ToArray();
        var filePaths = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (files.Length > TransferOrdering.MaximumFiles)
        {
            throw new InvalidOperationException("転送後のファイル数が9999件を超えます。");
        }
        var directories = current.Where(entry => entry.IsDirectory).Select(entry => entry.Path)
            .Concat(planned.Select(path => Path.GetDirectoryName(path)!))
            .Append(root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (directories.Count > TransferOrdering.MaximumFolders)
        {
            throw new InvalidOperationException("転送後のフォルダ数が3000を超えます。");
        }
        foreach (var directory in directories)
        {
            var depth = directory.Equals(root, StringComparison.OrdinalIgnoreCase) ? 1
                : Path.GetRelativePath(root, directory).Split(Path.DirectorySeparatorChar).Length + 1;
            if (depth > TransferOrdering.MaximumDepth)
            {
                throw new InvalidOperationException("転送後のフォルダ階層が8を超えます。");
            }
            if (filePaths.Contains(directory))
            {
                throw new IOException("作成予定のフォルダと同名のファイルがあります。");
            }
        }
        if (files.Any(path => directories.Contains(path) ||
                Path.GetFileName(path).Equals(PreservedDirectory, StringComparison.OrdinalIgnoreCase)))
        {
            throw new IOException("作成予定のファイルと同名のフォルダ、またはシステム予約名があります。");
        }
        if (files.GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() > TransferOrdering.MaximumFilesPerFolder))
        {
            throw new InvalidOperationException("転送後の1フォルダあたりのファイル数が255件を超えます。");
        }
    }

    internal static long AvailableBytes(string destination) =>
        new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace;

    internal static void ValidateCapacity(long required, long available)
    {
        if (required > available)
        {
            throw new IOException($"転送先の空き容量が不足しています（必要 {required:N0} / 利用可能 {available:N0} bytes）。");
        }
    }

    internal static void ValidateSource(TransferSource source)
    {
        EnsureNoLinks(source.Path);
        var current = new FileInfo(source.Path);
        if (!current.Exists || current.Length != source.Length || current.LastWriteTimeUtc != source.LastWriteTimeUtc)
        {
            throw new IOException("コピー元がプレビュー後に変更されました。プレビューを作成し直してください。");
        }
    }
}
