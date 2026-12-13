using System.Text.Json;
using Torifune.Core.Platform;

namespace Torifune.Core.Services.Transfer;

public sealed class TransferSettingsStore(IAppPaths paths)
{
    private readonly string _path = Path.Combine(paths.ConfigDirectory, "transfer-settings.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public async Task<RandomTransferOptions?> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }
            await using var stream = File.OpenRead(_path);
            return await JsonSerializer.DeserializeAsync<RandomTransferOptions>(stream, JsonOptions, ct)
                .ConfigureAwait(false) ?? throw new JsonException("転送設定が空です。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(RandomTransferOptions options, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            try
            {
                await using (var stream = File.Create(temporary))
                {
                    // 全消去の選択は次回起動に持ち越さない。
                    await JsonSerializer.SerializeAsync(stream,
                        options with { ResetWhenNewFilesExist = false }, JsonOptions, ct).ConfigureAwait(false);
                }
                File.Move(temporary, _path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
