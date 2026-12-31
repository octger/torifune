using Torifune.Core.Models;
using Torifune.Core.Services.Ytdlp;

namespace Torifune.Core.Tests;

public class YtdlpArgumentBuilderTests
{
    private static DownloadOptions DefaultOptions => new()
    {
        Url = "https://example.com/watch?v=abc",
        OutputDirectory = @"C:\Downloads",
    };

    [Fact]
    public void BuildDownloadArgs_既定でAVC1080pとAAC高品質優先のソートが指定される()
    {
        var args = YtdlpArgumentBuilder.BuildDownloadArgs(DefaultOptions, @"C:\tools\ffmpeg");

        var sortIndex = args.IndexOf("-S");
        Assert.True(sortIndex >= 0, "-S が指定されていること");
        Assert.Equal("vcodec:h264,res:1080,fps,acodec:aac,abr,lang,quality,hdr:12", args[sortIndex + 1]);
    }

    [Fact]
    public void BuildDownloadArgs_既定でmp4コンテナが指定される()
    {
        var args = YtdlpArgumentBuilder.BuildDownloadArgs(DefaultOptions, @"C:\tools\ffmpeg");

        var remuxIndex = args.IndexOf("--remux-video");
        Assert.True(remuxIndex >= 0);
        Assert.Equal("mp4", args[remuxIndex + 1]);

        var mergeIndex = args.IndexOf("--merge-output-format");
        Assert.True(mergeIndex >= 0);
        Assert.Equal("mp4", args[mergeIndex + 1]);
    }

    [Fact]
    public void BuildDownloadArgs_URLは末尾のセパレータ後に置かれる()
    {
        var args = YtdlpArgumentBuilder.BuildDownloadArgs(DefaultOptions, @"C:\tools\ffmpeg");

        Assert.Equal("--", args[^2]);
        Assert.Equal(DefaultOptions.Url, args[^1]);
    }

    [Fact]
    public void BuildDownloadArgs_同じ動画の別区間は別のファイル名になる()
    {
        string Template(int? start, int? end)
        {
            var args = YtdlpArgumentBuilder.BuildDownloadArgs(
                new DownloadOptions
                {
                    Url = "https://example.com/v",
                    OutputDirectory = "out",
                    OutputTemplate = "%(title)s [%(id)s].%(ext)s",
                    StartTimeSeconds = start,
                    EndTimeSeconds = end,
                },
                "ffmpeg");
            return args[args.IndexOf("-o") + 1];
        }

        Assert.Equal("%(title)s [%(id)s].%(ext)s", Template(null, null));
        Assert.Equal("%(title)s (00.00.00-00.00.10) [%(id)s].%(ext)s", Template(0, 10));
        Assert.Equal("%(title)s (00.01.30-01.00.00) [%(id)s].%(ext)s", Template(90, 3600));
        Assert.Equal("%(title)s (00.00.30-end) [%(id)s].%(ext)s", Template(30, null));
    }

    [Theory]
    [InlineData("%(title)s.%(ext)s", "%(title)s (00.00.01-00.00.02).%(ext)s")]
    [InlineData("%(title)s %(section_start)s.%(ext)s", "%(title)s %(section_start)s.%(ext)s")]
    [InlineData("fixed", "fixed (00.00.01-00.00.02)")]
    public void AddSectionToTemplate_独自テンプレートにも区間を含める(string template, string expected)
    {
        Assert.Equal(expected, YtdlpArgumentBuilder.AddSectionToTemplate(template, 1, 2));
    }

    [Fact]
    public void BuildDownloadArgs_区間指定時だけFFmpegの進捗を出力させる()
    {
        var options = new DownloadOptions { Url = "https://example.com/v", OutputDirectory = "out" };

        Assert.DoesNotContain("--downloader-args", YtdlpArgumentBuilder.BuildDownloadArgs(options, "ffmpeg"));
        var args = YtdlpArgumentBuilder.BuildDownloadArgs(options with { StartTimeSeconds = 5 }, "ffmpeg");
        Assert.Equal("ffmpeg:-nostats -progress pipe:1", args[args.IndexOf("--downloader-args") + 1]);
    }

    [Fact]
    public void 導入済みのDenoだけをJavaScriptランタイムとして渡す()
    {
        const string deno = @"C:\Tools\deno.exe";
        var options = new DownloadOptions { Url = "https://example.com/v", OutputDirectory = "out" };

        var download = YtdlpArgumentBuilder.BuildDownloadArgs(options, "ffmpeg", deno);
        var info = YtdlpArgumentBuilder.BuildFetchInfoArgs(options.Url, deno);

        Assert.Equal("deno:" + deno, download[download.IndexOf("--js-runtimes") + 1]);
        Assert.Equal("deno:" + deno, info[info.IndexOf("--js-runtimes") + 1]);
        Assert.Equal(["--", options.Url], info[^2..]);
        Assert.DoesNotContain("--js-runtimes", YtdlpArgumentBuilder.BuildDownloadArgs(options, "ffmpeg"));
        Assert.DoesNotContain("--js-runtimes", YtdlpArgumentBuilder.BuildFetchInfoArgs(options.Url));
    }

    [Fact]
    public void BuildDownloadArgs_開始終了時間を指定するとdownload_sectionsが追加される()
    {
        var options = DefaultOptions with
        {
            StartTimeSeconds = 15,
            EndTimeSeconds = 45,
        };

        var args = YtdlpArgumentBuilder.BuildDownloadArgs(options, @"C:\tools\ffmpeg");

        var sectionsIndex = args.IndexOf("--download-sections");
        Assert.True(sectionsIndex >= 0);
        Assert.Equal("*15-45", args[sectionsIndex + 1]);
    }
}
