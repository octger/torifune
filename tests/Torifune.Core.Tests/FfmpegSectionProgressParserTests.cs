using Torifune.Core.Models;
using Torifune.Core.Services.Ytdlp;

namespace Torifune.Core.Tests;

public sealed class FfmpegSectionProgressParserTests
{
    [Fact]
    public void 進捗ブロックの終わりで区間に対する割合を返す()
    {
        var parser = new FfmpegSectionProgressParser(startSeconds: 30, endSeconds: 50);

        Assert.Null(parser.TryParse("frame=10"));
        Assert.Null(parser.TryParse("total_size=2048"));
        Assert.Null(parser.TryParse("out_time_us=5000000"));
        var progress = parser.TryParse("progress=continue");

        Assert.NotNull(progress);
        Assert.Equal(DownloadState.Downloading, progress.State);
        Assert.Equal(25, progress.Percent);
        Assert.Equal(2048, progress.DownloadedBytes);
    }

    [Theory]
    [InlineData("total_size=N/A")]
    [InlineData("out_time_us=N/A")]
    public void 値がまだない行は割合なしの進捗として扱う(string line)
    {
        var parser = new FfmpegSectionProgressParser(startSeconds: 30, endSeconds: null);

        Assert.Null(parser.TryParse(line));
        var progress = parser.TryParse("progress=end");

        Assert.NotNull(progress);
        Assert.Null(progress.Percent);
        Assert.Null(progress.DownloadedBytes);
    }
}
