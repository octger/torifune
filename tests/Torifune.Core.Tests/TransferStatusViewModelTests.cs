using Torifune.Core.Services.Transfer;
using Torifune.ViewModels;

namespace Torifune.Core.Tests;

public sealed class TransferStatusViewModelTests
{
    private const long MiB = 1024 * 1024;

    [Fact]
    public void 予定件数に対する完了数と処理中ファイルと時間と転送量を表示する()
    {
        var time = new ManualTimeProvider();
        var status = new TransferStatusViewModel(time);
        Assert.False(status.IsVisible);
        status.Start(totalCount: 4, totalBytes: 400 * MiB, transcode: false);
        Assert.Equal((TransferRunState.Preparing, true), (status.State, status.IsVisible));
        Assert.Equal("0 / 4 ファイル完了（0.0%）・残り 4 ファイル", status.CountText);
        Assert.Equal("0% (0/4) — ", status.TitlePrefix);
        Assert.Equal("推定残り 計算中...", status.RemainingText);

        var entry = new TransferEntry(new TransferSource(@"C:\source\song.mp4", 100 * MiB, DateTime.UnixEpoch),
            @"E:\001\song.mp4", TransferOperation.Copy)
        { EstimatedBytes = 100 * MiB };
        status.Report(Transferring(0, 0, 0, entry));
        time.Advance(TimeSpan.FromSeconds(10));
        status.Report(Transferring(1, 50, 150 * MiB, entry));
        Assert.Equal((TransferRunState.Transferring, "転送中"), (status.State, status.StateText));
        Assert.Equal((1, 4, 1.5), (status.CompletedCount, status.TotalCount, status.OverallValue));
        Assert.Equal("1 / 4 ファイル完了（37.5%）・残り 3 ファイル", status.CountText);
        Assert.Equal("38% (1/4) — ", status.TitlePrefix);
        Assert.Equal(("コピー: song.mp4", @"E:\001\song.mp4", 50d, "50%"),
            (status.CurrentFileText, status.CurrentDestination, status.CurrentFilePercent, status.CurrentFilePercentText));
        Assert.Equal("経過 00:10", status.ElapsedText);
        Assert.Equal("推定残り 00:17", status.RemainingText);
        Assert.Equal("転送量 150.0 MiB / 400.0 MiB・平均 15.0 MiB/s", status.BytesText);

        time.Advance(TimeSpan.FromSeconds(5));
        status.Tick();
        Assert.Equal(("経過 00:15", "推定残り 00:25"), (status.ElapsedText, status.RemainingText));

        status.Complete(4);
        Assert.Equal((TransferRunState.Completed, true, "転送完了"), (status.State, status.IsCompleted, status.StateText));
        Assert.Equal((4, 4d), (status.CompletedCount, status.OverallValue));
        Assert.Equal("4 / 4 ファイル完了（100.0%）・残り 0 ファイル", status.CountText);
        Assert.Equal(("", "", ""), (status.CurrentFileText, status.RemainingText, status.TitlePrefix));
        Assert.Equal("転送量 400.0 MiB / 400.0 MiB・平均 26.7 MiB/s", status.BytesText);

        status.Report(Transferring(2, 10, 210 * MiB, entry));
        status.Tick();
        Assert.Equal((TransferRunState.Completed, 4, "経過 00:15"), (status.State, status.CompletedCount, status.ElapsedText));

        status.Reset();
        Assert.Equal((false, "", ""), (status.IsVisible, status.CountText, status.BytesText));
    }

    [Fact]
    public void 削除中と中止と失敗を表示し変換時は見積もりの転送量を表示しない()
    {
        var status = new TransferStatusViewModel(new ManualTimeProvider());
        status.Start(totalCount: 2, totalBytes: 100 * MiB, transcode: true);
        status.Report(new TransferProgress(0, 2, 0, "既存データを削除しています... (1 / 3)") { Phase = TransferPhase.Deleting });
        Assert.Equal((TransferRunState.Deleting, "既存データを削除しています... (1 / 3)"), (status.State, status.StateText));
        Assert.Equal(("", ""), (status.CurrentFileText, status.BytesText));
        status.Reset();
        Assert.True(status.IsVisible);
        status.Cancel();
        Assert.Equal((true, "転送を中止しました", ""), (status.IsCancelled, status.StateText, status.TitlePrefix));

        status.Start(totalCount: 2, totalBytes: 100 * MiB, transcode: true);
        status.Report(new TransferProgress(1, 2, 0, "完了: a.mp4") { Phase = TransferPhase.Transferring });
        status.Fail();
        Assert.Equal((true, "転送に失敗しました", 1, 1d), (status.IsFailed, status.StateText, status.CompletedCount, status.OverallValue));
        Assert.Equal("1 / 2 ファイル完了（50.0%）・残り 1 ファイル", status.CountText);
    }

    private static TransferProgress Transferring(int completed, double filePercent, long processedBytes, TransferEntry entry) =>
        new(completed, 4, filePercent, $"{entry.Description}: {entry.SourceName}")
        {
            Phase = TransferPhase.Transferring,
            CurrentEntry = entry,
            ProcessedBytes = processedBytes,
            TotalBytes = 400 * MiB,
        };

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan value) => _timestamp += value.Ticks;
    }
}
