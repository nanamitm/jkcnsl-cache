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

    [Fact]
    public async Task AddWithInitial_SendsInitialBeforeBroadcasts_AndReturnsNullWhenStuck()
    {
        var broadcaster = Create();
        var stuck = new UnresponsiveWebSocket();
        var stuckId = await broadcaster.AddWithInitialAsync(stuck, () => new { type = "snapshot" }, CancellationToken.None);
        Assert.Null(stuckId);
        Assert.True(stuck.Aborted);

        var recording = new RecordingWebSocket();
        var id = await broadcaster.AddWithInitialAsync(recording, () => new { type = "snapshot" }, CancellationToken.None);
        Assert.NotNull(id);
        await broadcaster.BroadcastAsync(new { type = "stats" }, CancellationToken.None);

        Assert.Equal(2, recording.SentMessages.Count);
        Assert.Contains("\"snapshot\"", recording.SentMessages[0]);
        Assert.Contains("\"stats\"", recording.SentMessages[1]);
    }

    [Fact]
    public async Task AddWithInitial_BroadcastDuringSnapshot_IsDeliveredAfterSnapshot()
    {
        var broadcaster = Create();
        var recording = new RecordingWebSocket();
        Task? broadcastDuringSnapshot = null;

        // snapshot を作っている最中（登録直後・送信前）に流れた更新も、取りこぼさず snapshot の後に届くこと
        var id = await broadcaster.AddWithInitialAsync(recording, () =>
        {
            broadcastDuringSnapshot = broadcaster.BroadcastAsync(new { type = "programs" }, CancellationToken.None);
            Assert.False(broadcastDuringSnapshot.IsCompleted);
            return new { type = "snapshot" };
        }, CancellationToken.None);
        Assert.NotNull(id);
        await broadcastDuringSnapshot!;

        Assert.Equal(2, recording.SentMessages.Count);
        Assert.Contains("\"snapshot\"", recording.SentMessages[0]);
        Assert.Contains("\"programs\"", recording.SentMessages[1]);
    }

    [Fact]
    public async Task AddWithInitial_FactoryThrows_UnregistersClient()
    {
        var broadcaster = Create();
        var recording = new RecordingWebSocket();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            broadcaster.AddWithInitialAsync(recording, () => throw new InvalidOperationException(), CancellationToken.None));
        await broadcaster.BroadcastAsync(new { type = "stats" }, CancellationToken.None);

        Assert.Empty(recording.SentMessages);
    }
}

internal sealed class RecordingWebSocket : WebSocket
{
    public List<string> SentMessages { get; } = new();
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) => Task.CompletedTask;
    public override void Dispose() { }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) =>
        Task.FromException<WebSocketReceiveResult>(new NotSupportedException());
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct)
    {
        SentMessages.Add(System.Text.Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
        return Task.CompletedTask;
    }
}
