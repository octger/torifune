namespace Torifune.Core.Services.Normalization;

/// <summary>
/// 音声正規化の動作モード。
/// Standard は通常の loudnorm + ピーク抑制を使い、LightReNormalize は既に正規化済みのファイルを再処理する際に音質劣化を抑える。
/// </summary>
public enum AudioNormalizationMode
{
    Standard,
    LightReNormalize,
}

/// <summary>音声ラウドネス正規化の設定。</summary>
public sealed record AudioNormalizationOptions(
    double IntegratedLoudnessLufs,
    double LoudnessRange,
    double TruePeakDb,
    int AudioBitrateKbps = 192,
    double? StartTimeSeconds = null,
    double? EndTimeSeconds = null,
    AudioNormalizationMode NormalizationMode = AudioNormalizationMode.Standard);

/// <summary>正規化処理の現在段階。</summary>
public sealed record AudioNormalizationProgress(string Message);

/// <summary>メディアファイル内の音声を正規化する。</summary>
public interface IAudioNormalizationService
{
    /// <summary>
    /// 2パス EBU R128 正規化を適用する。映像はコピーし、成功時のみ元ファイルを置換する。
    /// </summary>
    /// <returns>正規化した場合は true。無音で音量を測定できず、元ファイルを変更しなかった場合は false。</returns>
    Task<bool> NormalizeAsync(
        string mediaPath,
        AudioNormalizationOptions options,
        IProgress<AudioNormalizationProgress>? progress = null,
        CancellationToken ct = default);
}
