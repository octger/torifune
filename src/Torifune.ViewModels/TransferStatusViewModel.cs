using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Torifune.Core.Services.Transfer;

namespace Torifune.ViewModels;

public enum TransferRunState
{
    None,
    Preparing,
    Deleting,
    Transferring,
    Completed,
    Cancelled,
    Failed,
}

/// <summary>
/// ランダムSD転送の実行状況（ファイル数・処理中ファイル・時間・転送量）を表示用に保持する。
/// 進捗通知とタイマーが別スレッドから届いても、終了後の古い通知で表示が戻らないよう排他する。
/// </summary>
public sealed partial class TransferStatusViewModel(TimeProvider? timeProvider = null) : ViewModelBase
{
    private static readonly TimeSpan MinimumEstimateElapsed = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MinimumSpeedElapsed = TimeSpan.FromSeconds(1);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _sync = new();
    private long _startedAt;
    private long? _transferStartedAt;
    private TransferProgress? _last;
    private bool _showBytes;
    private long _processedBytes;
    private long _totalBytes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible), nameof(IsActive), nameof(IsCompleted), nameof(IsCancelled),
        nameof(IsFailed))]
    private TransferRunState _state;

    [ObservableProperty]
    private string _stateText = "";

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private double _overallValue;

    [ObservableProperty]
    private string _countText = "";

    [ObservableProperty]
    private string _currentFileText = "";

    [ObservableProperty]
    private string _currentDestination = "";

    [ObservableProperty]
    private double _currentFilePercent;

    [ObservableProperty]
    private string _currentFilePercentText = "";

    [ObservableProperty]
    private string _elapsedText = "";

    [ObservableProperty]
    private string _remainingText = "";

    [ObservableProperty]
    private string _bytesText = "";

    [ObservableProperty]
    private string _titlePrefix = "";

    public bool IsVisible => State != TransferRunState.None;

    public bool IsActive => State is TransferRunState.Preparing or TransferRunState.Deleting or TransferRunState.Transferring;

    public bool IsCompleted => State == TransferRunState.Completed;

    public bool IsCancelled => State == TransferRunState.Cancelled;

    public bool IsFailed => State == TransferRunState.Failed;

    /// <param name="totalCount">転送予定ファイル数。</param>
    /// <param name="totalBytes">転送予定量。変換時は見積もり値。</param>
    /// <param name="transcode">変換時は転送量が見積もりのため、転送量・速度を表示しない。</param>
    public void Start(int totalCount, long totalBytes, bool transcode)
    {
        lock (_sync)
        {
            _startedAt = _time.GetTimestamp();
            _transferStartedAt = null;
            _last = null;
            _showBytes = !transcode;
            _processedBytes = 0;
            _totalBytes = totalBytes;
            State = TransferRunState.Preparing;
            StateText = "転送前の確認をしています...";
            TotalCount = totalCount;
            ClearCurrentFile();
            UpdateCounts(0, 0);
            UpdateTimes();
        }
    }

    public void Report(TransferProgress progress)
    {
        lock (_sync)
        {
            if (!IsActive)
            {
                return;
            }
            switch (progress.Phase)
            {
                case TransferPhase.Deleting:
                    State = TransferRunState.Deleting;
                    StateText = progress.Message;
                    break;
                case TransferPhase.Transferring:
                    _transferStartedAt ??= _time.GetTimestamp();
                    State = TransferRunState.Transferring;
                    StateText = "転送中";
                    break;
                default:
                    return;
            }
            _last = progress;
            _processedBytes = progress.ProcessedBytes;
            if (progress.TotalBytes > 0)
            {
                _totalBytes = progress.TotalBytes;
            }
            TotalCount = progress.TotalCount;
            if (progress.CurrentEntry is { } entry)
            {
                CurrentFileText = $"{entry.Description}: {entry.SourceName}";
                CurrentDestination = entry.Destination;
                CurrentFilePercent = Math.Clamp(progress.FilePercent, 0, 100);
                CurrentFilePercentText = string.Create(CultureInfo.InvariantCulture, $"{CurrentFilePercent:0}%");
            }
            else
            {
                ClearCurrentFile();
            }
            UpdateCounts(progress.CompletedCount, progress.FilePercent);
            UpdateTimes();
        }
    }

    /// <summary>進捗通知が途切れている間も経過時間・推定残り時間を更新する。</summary>
    public void Tick()
    {
        lock (_sync)
        {
            if (IsActive)
            {
                UpdateTimes();
            }
        }
    }

    public void Complete(int completedCount)
    {
        lock (_sync)
        {
            if (!IsActive)
            {
                return;
            }
            _processedBytes = _totalBytes;
            UpdateCounts(completedCount, 0);
            Finish(TransferRunState.Completed, "転送完了");
        }
    }

    public void Cancel()
    {
        lock (_sync)
        {
            if (IsActive)
            {
                Finish(TransferRunState.Cancelled, "転送を中止しました");
            }
        }
    }

    public void Fail()
    {
        lock (_sync)
        {
            if (IsActive)
            {
                Finish(TransferRunState.Failed, "転送に失敗しました");
            }
        }
    }

    /// <summary>表示を非表示に戻す。実行中は誤って進捗を消さないよう何もしない。</summary>
    public void Reset()
    {
        lock (_sync)
        {
            if (IsActive)
            {
                return;
            }
            _last = null;
            _transferStartedAt = null;
            _processedBytes = 0;
            _totalBytes = 0;
            State = TransferRunState.None;
            StateText = "";
            TotalCount = 0;
            ClearCurrentFile();
            UpdateCounts(0, 0);
            ElapsedText = "";
            RemainingText = "";
            BytesText = "";
        }
    }

    private void Finish(TransferRunState state, string text)
    {
        UpdateTimes();
        State = state;
        StateText = text;
        ClearCurrentFile();
        RemainingText = "";
        TitlePrefix = "";
    }

    private void ClearCurrentFile()
    {
        CurrentFileText = "";
        CurrentDestination = "";
        CurrentFilePercent = 0;
        CurrentFilePercentText = "";
    }

    private void UpdateCounts(int completedCount, double filePercent)
    {
        CompletedCount = completedCount;
        OverallValue = Math.Clamp(completedCount + Math.Clamp(filePercent, 0, 100) / 100, 0, TotalCount);
        var percent = TotalCount == 0 ? 0 : OverallValue / TotalCount * 100;
        CountText = TotalCount == 0 ? "" : string.Create(CultureInfo.InvariantCulture,
            $"{completedCount:N0} / {TotalCount:N0} ファイル完了（{percent:0.0}%）・残り {TotalCount - completedCount:N0} ファイル");
        TitlePrefix = IsActive && TotalCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{percent:0}% ({completedCount}/{TotalCount}) — ")
            : "";
    }

    private void UpdateTimes()
    {
        var now = _time.GetTimestamp();
        ElapsedText = $"経過 {FormatDuration(_time.GetElapsedTime(_startedAt, now))}";
        var transferElapsed = _transferStartedAt is { } startedAt ? _time.GetElapsedTime(startedAt, now) : TimeSpan.Zero;
        if (IsActive)
        {
            var remaining = transferElapsed >= MinimumEstimateElapsed ? _last?.EstimateRemaining(transferElapsed) : null;
            RemainingText = remaining is { } value
                ? $"推定残り {FormatDuration(TimeSpan.FromSeconds(Math.Ceiling(value.TotalSeconds)))}"
                : "推定残り 計算中...";
        }
        if (!_showBytes || _totalBytes <= 0)
        {
            BytesText = "";
            return;
        }
        var bytes = $"転送量 {FormatBytes(_processedBytes)} / {FormatBytes(_totalBytes)}";
        if (transferElapsed >= MinimumSpeedElapsed && _processedBytes > 0)
        {
            bytes += $"・平均 {FormatBytes(_processedBytes / transferElapsed.TotalSeconds)}/s";
        }
        BytesText = bytes;
    }

    private static string FormatDuration(TimeSpan value) => value.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(int)value.TotalHours:D2}:{value.Minutes:D2}:{value.Seconds:D2}")
        : string.Create(CultureInfo.InvariantCulture, $"{value.Minutes:D2}:{value.Seconds:D2}");

    private static string FormatBytes(double bytes) => bytes >= 1024d * 1024 * 1024
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024 / 1024 / 1024:0.00} GiB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024 / 1024:0.0} MiB");
}
