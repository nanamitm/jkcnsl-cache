using System.Net;
using System.Net.Http.Headers;
using jkcnsl_cache.Nichan;
using static jkcnsl_cache.Tests.Nichan.NichanTestData;

namespace jkcnsl_cache.Tests.Nichan;

public class NichanHttpClientTests
{
    private static Action<HttpResponseMessage> Location(string url) => r => r.Headers.Location = new Uri(url, UriKind.RelativeOrAbsolute);

    [Fact]
    public async Task RedirectWithinSameHost_IsFollowedWithHeaders()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.Found, configure: Location("/newboard/dat/1.dat"))
            .Then(HttpStatusCode.OK, [1]);
        var client = Client(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://sora.5ch.io/oldboard/dat/1.dat");
        request.Headers.Range = new RangeHeaderValue(10, null);

        using var response = await client.SendAsync(request, default);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new Uri("https://sora.5ch.io/newboard/dat/1.dat"), response.RequestMessage!.RequestUri);
        Assert.Equal(10, handler.Requests[1].Headers.Range!.Ranges.Single().From);
    }

    [Fact]
    public async Task RedirectToAnother5chHost_IsFollowed()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.MovedPermanently, configure: Location("https://fate.5ch.io/livemx/subject.txt"))
            .Then(HttpStatusCode.OK);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://sora.5ch.io/livemx/subject.txt");

        using var response = await Client(handler).SendAsync(request, default);

        Assert.Equal("fate.5ch.io", response.RequestMessage!.RequestUri!.Host);
    }

    [Fact]
    public async Task RedirectOutside5ch_IsNotFollowed()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.Found, configure: Location("https://example.com/livetx/subject.txt"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://sora.5ch.io/livetx/subject.txt");

        await Assert.ThrowsAsync<NichanException>(() => Client(handler).SendAsync(request, default));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task EndlessRedirects_AreCutOff()
    {
        var handler = new FakeHandler();
        for (var i = 0; i < 10; i++)
            handler.Then(HttpStatusCode.Found, configure: Location("/loop/subject.txt"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://sora.5ch.io/loop/subject.txt");

        await Assert.ThrowsAsync<NichanException>(() => Client(handler).SendAsync(request, default));
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task ForbiddenAtRedirectTarget_BlocksThatHost()
    {
        var handler = new FakeHandler()
            .Then(HttpStatusCode.Found, configure: Location("https://fate.5ch.io/livemx/subject.txt"))
            .Then(HttpStatusCode.Forbidden);
        var client = Client(handler);
        using var first = new HttpRequestMessage(HttpMethod.Get, "https://sora.5ch.io/livemx/subject.txt");
        await Assert.ThrowsAsync<NichanHostBlockedException>(() => client.SendAsync(first, default));

        // 停止中のホストへは送らずに例外になる
        using var second = new HttpRequestMessage(HttpMethod.Get, "https://fate.5ch.io/livemx/dat/1.dat");
        await Assert.ThrowsAsync<NichanHostBlockedException>(() => client.SendAsync(second, default));
        Assert.Equal(2, handler.Requests.Count);
        Assert.NotNull(client.GetBlockedUntil("fate.5ch.io"));
        Assert.Null(client.GetBlockedUntil("sora.5ch.io"));
    }
}
