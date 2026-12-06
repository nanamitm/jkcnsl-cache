using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace jkcnsl_cache.Tests.PublicApi;

public class PublicApiGuardsTests
{
    [Theory]
    [InlineData("secret-key", "secret-key", true)]
    [InlineData("secret-key", "secret-kez", false)]
    [InlineData("short", "secret-key", false)]
    [InlineData("", "secret-key", false)]
    public void ApiKeysEqual_ComparesWholeValue(string left, string right, bool expected) =>
        Assert.Equal(expected, PublicApiGuards.ApiKeysEqual(left, right));

    private static HttpRequest Request(string? contentType, string body)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.ContentType = contentType;
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return ctx.Request;
    }

    private sealed record Sample(string Email, string Password);

    [Fact]
    public async Task TryReadJson_ValidJson_ReturnsValue()
    {
        var (ok, value) = await PublicApiGuards.TryReadJsonAsync<Sample>(
            Request("application/json", """{"email":"a@example.com","password":"p"}"""), default);
        Assert.True(ok);
        Assert.Equal("a@example.com", value!.Email);
    }

    [Theory]
    [InlineData("application/json", "{\"email\":")]          // 壊れた JSON
    [InlineData("application/json", "{\"email\": 123}")]     // 型が合わない
    [InlineData("text/plain", "{\"email\":\"a\"}")]          // JSON でない Content-Type
    [InlineData(null, "{\"email\":\"a\"}")]
    public async Task TryReadJson_InvalidInput_ReturnsFalseInsteadOfThrowing(string? contentType, string body)
    {
        var (ok, _) = await PublicApiGuards.TryReadJsonAsync<Sample>(Request(contentType, body), default);
        Assert.False(ok);
    }

    [Fact]
    public void ClientKey_MapsIpv4MappedAddressToIpv4()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:192.0.2.10");
        Assert.Equal("192.0.2.10", PublicApiGuards.ClientKey(ctx));
    }
}

public class ConnectionLimiterTests
{
    [Fact]
    public void PerClientLimit_RejectsOnlyThatClient()
    {
        var limiter = new ConnectionLimiter(maxTotal: 10, maxPerClient: 2);
        Assert.True(limiter.TryAcquire("a", out _));
        Assert.True(limiter.TryAcquire("a", out _));
        Assert.False(limiter.TryAcquire("a", out var rejected));
        Assert.Null(rejected);
        Assert.True(limiter.TryAcquire("b", out _));
        Assert.Equal(3, limiter.Current);
    }

    [Fact]
    public void TotalLimit_RejectsAnyClient()
    {
        var limiter = new ConnectionLimiter(maxTotal: 2, maxPerClient: 10);
        Assert.True(limiter.TryAcquire("a", out _));
        Assert.True(limiter.TryAcquire("b", out _));
        Assert.False(limiter.TryAcquire("c", out _));
    }

    [Fact]
    public void Release_FreesSlot_AndDoubleDisposeReleasesOnce()
    {
        var limiter = new ConnectionLimiter(maxTotal: 10, maxPerClient: 1);
        Assert.True(limiter.TryAcquire("a", out var lease1));
        Assert.True(limiter.TryAcquire("b", out var lease2));
        lease1!.Dispose();
        lease1.Dispose();
        Assert.Equal(1, limiter.Current);
        Assert.True(limiter.TryAcquire("a", out _));
        Assert.False(limiter.TryAcquire("b", out _)); // b の枠は二重解放で増えていない
        lease2!.Dispose();
    }

    [Fact]
    public void ZeroOrNegative_MeansUnlimited()
    {
        var limiter = new ConnectionLimiter(maxTotal: 0, maxPerClient: -1);
        for (var i = 0; i < 100; i++)
            Assert.True(limiter.TryAcquire("a", out _));
    }
}
