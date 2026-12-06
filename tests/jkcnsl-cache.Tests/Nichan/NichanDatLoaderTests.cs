using System.Net;
using jkcnsl_cache.Nichan;
using static jkcnsl_cache.Tests.Nichan.NichanTestData;

namespace jkcnsl_cache.Tests.Nichan;

public class NichanDatLoaderTests
{
    private static readonly NichanThreadAddress Address =
        new(new Uri("https://sora.5ch.io/livetx/"), "1764990000");

    private static readonly string ThreeLines =
        DatLine(1, "スレ立て", "テレ東実況 Part1") + DatLine(2, "a") + DatLine(3, "b");

    [Fact]
    public async Task FirstFetch_ReturnsAllResAndTitle()
    {
        var handler = new FakeHandler().Then(HttpStatusCode.OK, Sjis(ThreeLines));
        var loader = new NichanDatLoader(Address);

        var res = await loader.UpdateAsync(Client(handler), default);

        Assert.Equal([1, 2, 3], res.Select(r => r.Number));
        Assert.Equal("テレ東実況 Part1", loader.Title);
        Assert.Equal(3, loader.ResCount);
        Assert.Null(handler.Requests[0].Headers.Range);
        Assert.Equal(new Uri("https://sora.5ch.io/livetx/dat/1764990000.dat"), handler.Requests[0].RequestUri);
    }

    [Fact]
    public async Task SecondFetch_RequestsFromLengthMinusOne_AndReturnsOnlyNewRes()
    {
        var first = Sjis(ThreeLines);
        var added = Sjis("\n" + DatLine(4, "c"));
        var handler = new FakeHandler()
            .Then(HttpStatusCode.OK, first)
            .Then(HttpStatusCode.PartialContent, added, r => Partial(r, first.Length - 1, first.Length - 1 + added.Length - 1));
        var loader = new NichanDatLoader(Address);
        await loader.UpdateAsync(Client(handler), default);
        var client = Client(handler);

        var res = await loader.UpdateAsync(client, default);

        var range = Assert.Single(handler.Requests[1].Headers.Range!.Ranges);
        Assert.Equal(first.Length - 1, range.From);
        Assert.Equal([4], res.Select(r => r.Number));
        Assert.Equal("c", res[0].BodyHtml);
        Assert.Equal(4, loader.ResCount);
    }

    [Fact]
    public async Task PartialWhoseFirstByteIsNotNewline_RefetchesWholeDat()
    {
        var first = Sjis(ThreeLines);
        // dat が書き換えられて、差分の位置がずれた
        var shifted = Sjis("X" + DatLine(4, "c"));
        var whole = Sjis(ThreeLines + DatLine(4, "c"));
        var handler = new FakeHandler()
            .Then(HttpStatusCode.OK, first)
            .Then(HttpStatusCode.PartialContent, shifted, r => Partial(r, first.Length - 1, first.Length - 1 + shifted.Length - 1))
            .Then(HttpStatusCode.OK, whole);
        var loader = new NichanDatLoader(Address);
        await loader.UpdateAsync(Client(handler), default);

        var res = await loader.UpdateAsync(Client(handler), default);

        Assert.Null(handler.Requests[2].Headers.Range);
        Assert.Equal([4], res.Select(r => r.Number));
    }

    [Fact]
    public async Task RangeNotSatisfiable_RefetchesWholeDat()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.OK, Sjis(ThreeLines))
            .Then(HttpStatusCode.RequestedRangeNotSatisfiable)
            .Then(HttpStatusCode.OK, Sjis(DatLine(1, "スレ立て") + DatLine(2, "a")));
        var loader = new NichanDatLoader(Address);
        await loader.UpdateAsync(Client(handler), default);

        var res = await loader.UpdateAsync(Client(handler), default);

        Assert.Null(handler.Requests[2].Headers.Range);
        Assert.Empty(res);
        Assert.Equal(2, loader.ResCount);
    }

    [Fact]
    public async Task ServerIgnoringRange_ReturnsOnlyUnknownRes()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.OK, Sjis(ThreeLines))
            .Then(HttpStatusCode.OK, Sjis(ThreeLines + DatLine(4, "c") + DatLine(5, "d")));
        var loader = new NichanDatLoader(Address);
        await loader.UpdateAsync(Client(handler), default);

        var res = await loader.UpdateAsync(Client(handler), default);

        Assert.Equal([4, 5], res.Select(r => r.Number));
    }

    [Fact]
    public async Task NotModified_ReturnsNothing()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.OK, Sjis(ThreeLines), r => r.Content.Headers.LastModified = DateTimeOffset.UnixEpoch)
            .Then(HttpStatusCode.NotModified);
        var loader = new NichanDatLoader(Address);
        await loader.UpdateAsync(Client(handler), default);

        var res = await loader.UpdateAsync(Client(handler), default);

        Assert.Empty(res);
        Assert.True(handler.Requests[1].Headers.Contains("If-Modified-Since"));
    }

    [Fact]
    public async Task IncompleteLastLine_IsLeftForTheNextFetch()
    {
        var complete = Sjis(DatLine(1, "スレ立て") + DatLine(2, "a"));
        var cutLine = Sjis(DatLine(3, "b"));
        var firstBody = complete.Concat(cutLine[..10]).ToArray();
        var rest = Sjis("\n" + DatLine(3, "b"));
        var handler = new FakeHandler()
            .Then(HttpStatusCode.OK, firstBody)
            .Then(HttpStatusCode.PartialContent, rest, r => Partial(r, complete.Length - 1, complete.Length - 1 + rest.Length - 1));
        var loader = new NichanDatLoader(Address);

        var first = await loader.UpdateAsync(Client(handler), default);
        var second = await loader.UpdateAsync(Client(handler), default);

        Assert.Equal([1, 2], first.Select(r => r.Number));
        Assert.Equal(complete.Length - 1, handler.Requests[1].Headers.Range!.Ranges.Single().From);
        Assert.Equal([3], second.Select(r => r.Number));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task MissingThread_ThrowsThreadGone(HttpStatusCode code)
    {
        var handler = new FakeHandler().Then(code);
        var loader = new NichanDatLoader(Address);

        await Assert.ThrowsAsync<NichanThreadGoneException>(() => loader.UpdateAsync(Client(handler), default));
    }
}
