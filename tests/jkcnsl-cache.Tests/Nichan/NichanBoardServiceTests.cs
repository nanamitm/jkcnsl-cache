using System.Net;
using jkcnsl_cache.Nichan;
using Microsoft.Extensions.Logging.Abstractions;
using static jkcnsl_cache.Tests.Nichan.NichanTestData;

namespace jkcnsl_cache.Tests.Nichan;

public class NichanBoardServiceTests
{
    private static NichanBoardService Service(FakeHandler handler) =>
        new(Client(handler), NullLogger<NichanBoardService>.Instance);

    [Fact]
    public async Task SubjectRedirectedToNonBoardPage_ThrowsNichanException()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.Found, configure: r => r.Headers.Location = new Uri("https://sora.5ch.io/maintenance.html"))
            .Then(HttpStatusCode.OK, Sjis("<html>メンテナンス中</html>"));

        // FormatException のまま漏れると、5ch チャンネルの取得ループごと作り直しになる
        await Assert.ThrowsAsync<NichanException>(() =>
            Service(handler).GetThreadsAsync(new Uri("https://sora.5ch.io/livetx/"), default));
    }

    [Fact]
    public async Task SubjectRedirectedToMovedBoard_UsesTheNewBoard()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.MovedPermanently, configure: r => r.Headers.Location = new Uri("https://fate.5ch.io/livemx/subject.txt"))
            .Then(HttpStatusCode.OK, Sjis("1764990000.dat<>MX実況 Part1 (12)\n"));
        var service = Service(handler);

        var threads = await service.GetThreadsAsync(new Uri("https://sora.5ch.io/livemx/"), default);

        var thread = Assert.Single(threads);
        Assert.Equal(new Uri("https://fate.5ch.io/livemx/"), thread.Address.BoardUri);
        Assert.Equal("https://fate.5ch.io/livemx/", service.GetBoardStatuses().Single().MovedTo);
    }

    [Fact]
    public async Task SubjectLineWithHugeResCount_IsSkipped()
    {
        var handler = new FakeHandler().Then(HttpStatusCode.OK,
            Sjis("1764990000.dat<>正常 (12)\n1764990001.dat<>壊れた行 (99999999999)\n"));

        var threads = await Service(handler).GetThreadsAsync(new Uri("https://sora.5ch.io/livetx/"), default);

        Assert.Equal(["正常"], threads.Select(t => t.Title));
    }

    [Fact]
    public void RecentMomentum_IsNullUntilTheMinimumSpanThenCountsPerHour()
    {
        var cache = new NichanBoardService.BoardCache();
        var t0 = DateTimeOffset.UnixEpoch;
        var thread = new NichanThreadInfo(new NichanThreadAddress(new Uri("https://sora.5ch.io/livetx/"), "1764990000"), "t", 0);

        var first = NichanBoardService.WithRecentMomentum(cache, [thread], t0).Single();
        var later = NichanBoardService.WithRecentMomentum(cache, [thread with { ResCount = 30 }], t0.AddMinutes(3)).Single();

        Assert.Null(first.RecentMomentum);
        Assert.Null(first.DisplayMomentum);
        Assert.Equal(600, later.RecentMomentum!.Value, 3);
        Assert.Equal(600, later.DisplayMomentum!.Value, 3);
    }

    [Fact]
    public void RecentMomentum_DropsSamplesOutsideTheWindow_AndForgetsDroppedThreads()
    {
        var cache = new NichanBoardService.BoardCache();
        var t0 = DateTimeOffset.UnixEpoch;
        var thread = new NichanThreadInfo(new NichanThreadAddress(new Uri("https://sora.5ch.io/livetx/"), "1764990000"), "t", 0);
        NichanBoardService.WithRecentMomentum(cache, [thread], t0);
        NichanBoardService.WithRecentMomentum(cache, [thread with { ResCount = 500 }], t0.AddMinutes(9));

        // 12 分後: t0 の記録は 10 分の窓から外れ、9 分時点（3 分前）の記録が基準になる
        var now = NichanBoardService.WithRecentMomentum(cache, [thread with { ResCount = 530 }], t0.AddMinutes(12)).Single();
        Assert.Equal(600, now.RecentMomentum!.Value, 3);

        NichanBoardService.WithRecentMomentum(cache, [], t0.AddMinutes(13));
        Assert.Empty(cache.Samples);
    }
}
