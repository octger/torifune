using Torifune.Core.Services.Transfer;

namespace Torifune.Core.Tests;

public sealed class TransferOrderingTests
{
    private static TransferSource Source(string name, long size = 100) => new(name, size, DateTime.UnixEpoch);

    [Theory]
    [InlineData("song - Mrs. GREEN APPLE [0].mp4", "mrsgreenapple")]
    [InlineData("song - 優里 × AiNA THE END.mp4", "優里,ainatheend")]
    [InlineData("song - 優里 × アイナ・ジ・エンド.mp4", "優里,ainatheend")]
    [InlineData("song - J-REXXX x APOLLO.mp4", "jrexxx,apollo")]
    [InlineData("song - Ａｒｔｉｓｔ [Ab123456789].mp4", "artist")]
    [InlineData("song without separator.mp4", "")]
    public void アーティストと共演者と別名を正規化する(string name, string expected)
    {
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(),
            TransferOrdering.ArtistKeys(name).Order());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void 同じシードで再現し間隔を守る(int cooldown)
    {
        var sources = Enumerable.Range(0, 24).Select(index => Source($"song{index} - Artist {index % 6}.mp4")).ToArray();
        var first = TransferOrdering.Order(sources, long.MaxValue, cooldown);
        var second = TransferOrdering.Order(sources, long.MaxValue, cooldown);
        Assert.Equal(first.Sources, second.Sources);
        Assert.Equal(0, first.FallbackCount);
        Assert.Equal(sources.Length, first.Sources.Distinct().Count());
        for (var index = 0; index < first.Sources.Count; index++)
        {
            var keys = TransferOrdering.ArtistKeys(first.Sources[index].Path);
            Assert.All(first.Sources.Skip(Math.Max(0, index - cooldown)).Take(Math.Min(index, cooldown)),
                previous => Assert.False(keys.Overlaps(TransferOrdering.ArtistKeys(previous.Path))));
        }
    }

    [Theory]
    [InlineData("曲名 - Artist (00.01.30-00.02.00) [abcdefghijk].mp4")]
    [InlineData("曲名 - Artist (00.00.30-end) [abcdefghijk].mp4")]
    public void 区間ダウンロードの表記はアーティスト名に含めない(string name)
    {
        Assert.Equal(["artist"], TransferOrdering.ArtistKeys(name));
    }

    [Fact]
    public void 不明なアーティストと回避不能な選択を報告する()
    {
        var unknown = TransferOrdering.Order([Source("unknown.mp4")], 1, 1);
        Assert.Equal(1, unknown.UnknownCount);
        Assert.Equal(0, unknown.FallbackCount);
        var fallback = TransferOrdering.Order(
            Enumerable.Range(0, 5).Select(index => Source($"song{index} - Artist.mp4")).ToArray(), 7, 1);
        Assert.Equal(4, fallback.FallbackCount);
        Assert.Equal(5, fallback.Sources.Count);
    }

    [Fact]
    public void 共演者の重複も避ける()
    {
        var sources = new[]
        {
            Source("one - 優里 × A.mp4"), Source("two - B.mp4"),
            Source("three - 優里 × C.mp4"), Source("four - D.mp4"), Source("five - B × E.mp4"),
        };
        var order = TransferOrdering.Order(sources, 42, 1);
        Assert.Equal(0, order.FallbackCount);
        for (var index = 1; index < order.Sources.Count; index++)
        {
            Assert.False(TransferOrdering.ArtistKeys(order.Sources[index - 1].Path)
                .Overlaps(TransferOrdering.ArtistKeys(order.Sources[index].Path)));
        }
    }

    [Theory]
    [InlineData(254, 1, 254, 254)]
    [InlineData(255, 2, 127, 128)]
    [InlineData(256, 2, 128, 128)]
    [InlineData(9999, 40, 249, 250)]
    public void ルートと連番フォルダに均等分散する(int count, int folders, int minimum, int maximum)
    {
        var sources = Enumerable.Range(0, count).Select(index => Source($"file{index:D5}.bin")).Reverse().ToArray();
        var plan = TransferOrdering.Layout(sources, @"D:\destination");
        var counts = plan.GroupBy(entry => Path.GetDirectoryName(entry.Destination)).Select(group => group.Count()).ToArray();
        Assert.Equal(folders, counts.Length);
        Assert.Equal(minimum, counts.Min());
        Assert.Equal(maximum, counts.Max());
        Assert.Equal(sources, plan.Select(entry => entry.Source));
        if (count == 9999)
        {
            Assert.Contains(plan, entry => Path.GetDirectoryName(entry.Destination) == @"D:\destination\039");
        }
    }

    [Theory]
    [InlineData("作品名 [aB12_-cdEF3].mp4", "作品名.mp4")]
    [InlineData("movie[1234567890].mp4", "movie.mp4")]
    [InlineData("archive [123456789012].tar.gz", "archive.tar.gz")]
    [InlineData("手動でハッシュ除去済み.mp4", "手動でハッシュ除去済み.mp4")]
    [InlineData("extensionless-file", "extensionless-file")]
    [InlineData("movie [123456789].mp4", "movie [123456789].mp4")]
    [InlineData("movie [1234567890123].mp4", "movie [1234567890123].mp4")]
    [InlineData("[category] movie [1234567890].mp4", "[category] movie.mp4")]
    public void 転送先名だけから10から12文字のIDを除く(string source, string destination)
    {
        var plan = TransferOrdering.Layout([Source(source)], @"D:\destination");
        Assert.Equal(source, plan[0].Source.Path);
        Assert.Equal(destination, Path.GetFileName(plan[0].Destination));
    }

    [Theory]
    [InlineData("1234567890", 100, true)]
    [InlineData("1234567890", 200, false)]
    [InlineData("abcdefghij", 100, false)]
    public void 同名かつ同一IDとサイズのときだけ重複を除外する(string hash, long size, bool duplicate)
    {
        var first = Source(@"first\movie [1234567890].mp4");
        var second = Source($@"second\movie [{hash}].mp4", size);
        var plan = TransferOrdering.Layout([first, second], @"D:\destination");
        Assert.Equal(duplicate, plan[1].Operation == TransferOperation.Duplicate);
        Assert.Equal(duplicate, plan[0].Destination == plan[1].Destination);
        if (duplicate)
        {
            Assert.Equal(first.Path, plan[1].DuplicateOf);
            Assert.EndsWith("movie.mp4", plan[0].Destination);
        }
        else
        {
            Assert.EndsWith("movie [0].mp4", plan[0].Destination);
            Assert.EndsWith("movie [1].mp4", plan[1].Destination);
        }
    }

    [Fact]
    public void IDの大小文字を区別し既存の連番名とは衝突しない()
    {
        var plan = TransferOrdering.Layout([
            Source(@"first\movie [ABCDEFGHIJ].mp4"), Source(@"second\movie [abcdefghij].mp4"), Source("movie [0].mp4"),
        ], @"D:\destination");
        Assert.All(plan, entry => Assert.True(entry.WillTransfer));
        Assert.Equal(3, plan.Select(entry => entry.Destination).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.EndsWith("movie [1].mp4", plan[0].Destination);
    }

    [Fact]
    public void 変換時はMP4拡張子への変更後に衝突を解決する()
    {
        var plan = TransferOrdering.Layout([Source("movie.mov"), Source("movie.mp4")], @"D:\destination", true);
        Assert.EndsWith("movie [0].mp4", plan[0].Destination);
        Assert.EndsWith("movie [1].mp4", plan[1].Destination);
        Assert.All(plan, entry => Assert.Equal(TransferOperation.Transcode, entry.Operation));
    }

    [Fact]
    public void ファイル数とサイズの境界を検証する()
    {
        Assert.Single(TransferOrdering.Layout([Source("limit.mp4", TransferOrdering.MaximumFileBytes)], @"D:\destination"));
        Assert.Throws<InvalidOperationException>(() =>
            TransferOrdering.Layout([Source("large.mp4", TransferOrdering.MaximumFileBytes + 1)], @"D:\destination"));
        Assert.Throws<InvalidOperationException>(() => TransferOrdering.Layout(
            Enumerable.Range(0, 10000).Select(index => Source($"{index}.bin")).ToArray(), @"D:\destination"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TransferOrdering.Order([], 1, -1));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => TransferOrdering.Order([Source("file.mp4")], 1, 0, cts.Token));
    }

    [Theory]
    [InlineData("libx264", "main", "main")]
    [InlineData("libopenh264", "baseline", "constrained_baseline")]
    public void 変換引数がカーナビ互換仕様に一致する(string encoder, string profile, string expectedProfile)
    {
        var args = TransferTranscoder.BuildArguments(@"D:\input with spaces.mp4", "output.part", profile, "3.1", encoder).ToList();
        string Value(string key) => args[args.IndexOf(key) + 1];
        Assert.Equal(encoder, Value("-c:v"));
        Assert.Equal(expectedProfile, Value("-profile:v"));
        Assert.Equal("3.1", Value("-level:v"));
        Assert.Equal("yuv420p", Value("-pix_fmt"));
        Assert.Equal("30", Value("-fpsmax"));
        Assert.Equal("44100", Value("-ar"));
        Assert.Equal("2", Value("-ac"));
        Assert.Equal("192k", Value("-b:a"));
        Assert.Equal("mp4", Value("-f"));
        Assert.Contains("force_original_aspect_ratio=decrease", Value("-vf"));
        Assert.Contains("-n", args);
        Assert.DoesNotContain("-y", args);
        Assert.Equal("output.part", args[^1]);
        if (encoder == "libopenh264")
        {
            Assert.DoesNotContain("-crf", args);
            Assert.Equal("3000k", Value("-b:v"));
        }
    }
}
