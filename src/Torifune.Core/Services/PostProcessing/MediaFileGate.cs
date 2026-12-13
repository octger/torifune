namespace Torifune.Core.Services.PostProcessing;

/// <summary>
/// 同じ動画を書き換える後処理をアプリ内で1件ずつ実行させる。
/// 一時ファイル名と FHD 変換の出力名は拡張子を除いたファイル名から決まるため、
/// 拡張子違いの同名ファイルも同じ順番待ちに入れる。
/// </summary>
internal static class MediaFileGate
{
    private static readonly Dictionary<string, Entry> Entries = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static async Task<IDisposable> EnterAsync(
        string mediaPath,
        Action onWaiting,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(mediaPath);
        var key = Path.Combine(
            Path.GetDirectoryName(fullPath) ?? "",
            Path.GetFileNameWithoutExtension(fullPath));
        Entry entry;
        lock (Entries)
        {
            if (!Entries.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                Entries.Add(key, entry);
            }
            entry.References++;
        }

        try
        {
            if (!entry.Semaphore.Wait(0))
            {
                onWaiting();
                await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            Leave(key, entry);
            throw;
        }

        return new Releaser(key, entry);
    }

    private static void Leave(string key, Entry entry)
    {
        lock (Entries)
        {
            entry.References--;
            if (entry.References == 0)
            {
                Entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }
    }

    private sealed class Releaser(string key, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            entry.Semaphore.Release();
            Leave(key, entry);
        }
    }
}
