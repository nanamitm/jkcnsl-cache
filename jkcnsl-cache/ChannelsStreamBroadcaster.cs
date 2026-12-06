using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace jkcnsl_cache;

public sealed class ChannelsStreamBroadcaster
{
    private readonly ConcurrentDictionary<Guid, StreamClient> _clients = new();
    private readonly TimeSpan _sendTimeout;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public ChannelsStreamBroadcaster(IConfiguration config)
    {
        _sendTimeout = TimeSpan.FromSeconds(Math.Max(1,
            config.GetValue<int>("CacheServer:BroadcastSendTimeoutSeconds", 5)));
    }

    public Guid Add(WebSocket ws)
    {
        var id = Guid.NewGuid();
        _clients[id] = new StreamClient(ws);
        return id;
    }

    // 初回メッセージ（snapshot 等）の送信が完了してからブロードキャスト対象へ登録する。
    // 先に登録すると、snapshot より先に定期 stats や programs が届いてしまう競合が起きる。
    public async Task<Guid?> AddWithInitialAsync(WebSocket ws, object initialPayload, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var client = new StreamClient(ws);
        var bytes = Serialize(initialPayload);
        if (!await SendToClientAsync(id, client, bytes, ct))
            return null;
        _clients[id] = client;
        return id;
    }

    public void Remove(Guid id) => _clients.TryRemove(id, out _);

    public Task SendAsync(Guid id, object payload, CancellationToken ct)
    {
        if (!_clients.TryGetValue(id, out var client))
            return Task.CompletedTask;
        var bytes = Serialize(payload);
        return SendToClientAsync(id, client, bytes, ct);
    }

    // 全クライアントへ並列送信する。応答が無いクライアントが1件でもいると
    // 逐次送信では他クライアントへの配信やこのメソッドの呼び出し元（ProgramInfoService の
    // 定期ループ）まで無期限に止まってしまうため、クライアントごとにタイムアウトを掛けて
    // 詰まった接続だけを切断する。JSONシリアライズは全クライアント共通なので1回だけ行い、
    // 得られたバイト列をそのまま使い回す（クライアントごとに再シリアライズしない）。
    public Task BroadcastAsync(object payload, CancellationToken ct)
    {
        var bytes = Serialize(payload);
        var tasks = _clients.ToArray()
            .Select(kv => SendToClientAsync(kv.Key, kv.Value, bytes, ct));
        return Task.WhenAll(tasks);
    }

    private static ReadOnlyMemory<byte> Serialize(object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        return Encoding.UTF8.GetBytes(json);
    }

    private async Task<bool> SendToClientAsync(Guid id, StreamClient client, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        if (client.WebSocket.State != WebSocketState.Open)
        {
            Remove(id);
            return false;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_sendTimeout);
        try
        {
            await client.SendAsync(bytes, timeoutCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 呼び出し元のキャンセル（切断・アプリ終了）。タイムアウト扱いにせず、
            // 通常のクローズ処理（CloseAllAsync や接続ハンドラの finally）に任せる。
            return false;
        }
        catch
        {
            Remove(id);
            try
            {
                if (client.WebSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var closeCts = new CancellationTokenSource(CloseTimeout);
                    await client.WebSocket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation,
                        "broadcast send timeout", closeCts.Token);
                }
            }
            catch
            {
                client.WebSocket.Abort();
            }
            return false;
        }
    }

    // サーバー停止時に全クライアントへ close を送る。相手の応答（close ハンドシェイク）は待たず、
    // 送信も時間制限付きで並列に行い、間に合わなければ Abort する。
    // 応答しないクライアントがいても停止処理が止まらないようにするため。
    public Task CloseAllAsync() =>
        Task.WhenAll(_clients.ToArray().Select(async kv =>
        {
            Remove(kv.Key);
            var ws = kv.Value.WebSocket;
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cts = new CancellationTokenSource(CloseTimeout);
                    await ws.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "Server stopping", cts.Token);
                }
            }
            catch
            {
                ws.Abort();
            }
        }));

    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private sealed class StreamClient(WebSocket webSocket)
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public WebSocket WebSocket { get; } = webSocket;

        public async Task SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
        {
            if (WebSocket.State != WebSocketState.Open) return;

            await _sendLock.WaitAsync(ct);
            try
            {
                if (WebSocket.State == WebSocketState.Open)
                    await WebSocket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }
}
