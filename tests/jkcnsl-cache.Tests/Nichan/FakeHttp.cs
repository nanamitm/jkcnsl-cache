using System.Net;
using System.Net.Http.Headers;
using System.Text;
using jkcnsl_cache.Nichan;
using Microsoft.Extensions.Logging.Abstractions;

namespace jkcnsl_cache.Tests.Nichan;

// 送られた要求を記録し、用意した応答を順に返すハンドラ
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
    public List<HttpRequestMessage> Requests { get; } = [];

    public FakeHandler Then(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _responses.Enqueue(respond);
        return this;
    }

    public FakeHandler Then(HttpStatusCode code, byte[]? body = null, Action<HttpResponseMessage>? configure = null) =>
        Then(_ =>
        {
            var response = new HttpResponseMessage(code) { Content = new ByteArrayContent(body ?? []) };
            configure?.Invoke(response);
            return response;
        });

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        if (_responses.Count == 0)
            throw new InvalidOperationException($"想定外の要求: {request.RequestUri}");
        var response = _responses.Dequeue()(request);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }
}

internal static class NichanTestData
{
    public static NichanOptions Options() => new()
    {
        Enabled = true,
        SubjectInterval = TimeSpan.FromSeconds(60),
        DatInterval = TimeSpan.FromSeconds(10),
        MaxThreadsPerChannel = 3,
        HostMinInterval = TimeSpan.Zero,
        MaxConcurrentRequests = 2,
        BlockedWait = TimeSpan.FromMinutes(60),
    };

    public static NichanHttpClient Client(FakeHandler handler) =>
        new(Options(), handler, NullLogger<NichanHttpClient>.Instance);

    public static byte[] Sjis(string text) => NichanDatParser.ShiftJis.GetBytes(text);

    public static string DatLine(int n, string body, string? title = null) =>
        $"名無し<>sage<>2026/12/06(日) 12:{n / 60:00}:{n % 60:00}.12 ID:id{n}<>{body}<>{title}\n";

    public static void Partial(HttpResponseMessage response, long from, long to, long? length = null) =>
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, length ?? to + 1);
}
