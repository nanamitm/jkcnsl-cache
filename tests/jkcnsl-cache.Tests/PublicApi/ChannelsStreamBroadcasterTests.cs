using System.Diagnostics;
using System.Net.WebSockets;
using Microsoft.Extensions.Configuration;

namespace jkcnsl_cache.Tests.PublicApi;

// 送信も close も相手が応答しないまま止まる WebSocket（キャンセルされるまで待つ）
internal sealed class UnresponsiveWebSocket : WebSocket
{
    private WebSocketState _state = WebSocketState.Open;
    public bool Aborted { get; private set; }
    public int CloseOutputCalls;

    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => _state;
    public override string? SubProtocol => null;

    public override void Abort()
    {
        Aborted = true;
        _state = WebSocketState.Aborted;
    }

    public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) =>
        await Task.Delay(Timeout.Infinite, ct);

    public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
    {
        Interlocked.Increment(ref CloseOutputCalls);
        await Task.Delay(Timeout.Infinite, ct);
    }

    public override void Dispose() { }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new UnreachableException();
    }

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct) =>
        await Task.Delay(Timeout.Infinite, ct);
}

public class ChannelsStreamBroadcasterTests
{
    private static ChannelsStreamBroadcaster Create() =>
        new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["CacheServer:BroadcastSendTimeoutSeconds"] = "1" })
            .Build());

    [Fact]
    public async Task CloseAll_DoesNotWaitForUnresponsiveClients()
    {
        var broadcaster = Create();
        var sockets = Enumerable.Range(0, 5).Select(_ => new UnresponsiveWebSocket()).ToArray();
        foreach (var ws in sockets) broadcaster.Add(ws);

        var sw = Stopwatch.StartNew();
        var close = broadcaster.CloseAllAsync();
        var finished = await Task.WhenAny(close, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(close, finished);
        // 並列に閉じるので、5 件でも 1 件分の制限時間（約 2 秒）で終わる
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6), $"elapsed={sw.Elapsed}");
        Assert.All(sockets, ws =>
        {
            Assert.Equal(1, ws.CloseOutputCalls);
            Assert.True(ws.Aborted);
        });
    }

    [Fact]
    public async Task Broadcast_StuckClient_IsDroppedWithoutHanging()
    {
        var broadcaster = Create();
        var ws = new UnresponsiveWebSocket();
        broadcaster.Add(ws);

        var send = broadcaster.BroadcastAsync(new { type = "stats" }, CancellationToken.None);
        var finished = await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(send, finished);
        Assert.True(ws.Aborted);
    }
}
