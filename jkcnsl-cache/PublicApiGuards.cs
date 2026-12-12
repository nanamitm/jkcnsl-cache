using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace jkcnsl_cache;

// 公開 API の入口で使う小さな検証・制限の部品（Program.cs から使う）
public static class PublicApiGuards
{
    // 日単位の API は翌日の境界を終了時刻にする。
    public static bool TryParseDay(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date) && date < DateOnly.MaxValue;

    // 長さの違いも含めて比較時間が変わらないよう、両方をハッシュしてから比べる
    public static bool ApiKeysEqual(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }

    // 本文の JSON を読む。JSON でない・壊れている・型が合わないときは例外にせず false を返す
    // （ReadFromJsonAsync の例外をそのまま出すと 500 になり、スタックトレースがエラーログに残る）
    public static async Task<(bool Ok, T? Value)> TryReadJsonAsync<T>(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType())
            return (false, default);
        try
        {
            return (true, await request.ReadFromJsonAsync<T>(ct));
        }
        catch (JsonException)
        {
            return (false, default);
        }
    }

    // 回数制限などで使うクライアントの識別キー（リバースプロキシ配下では UseForwardedHeaders 適用後の値）
    public static string ClientKey(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip
            ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString()
            : "unknown";
}

// 同時接続数を全体とクライアントごとに制限する（0 以下は無制限）
public sealed class ConnectionLimiter(int maxTotal, int maxPerClient)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _perClient = new(StringComparer.Ordinal);
    private int _total;

    public int Current { get { lock (_lock) return _total; } }

    public bool TryAcquire(string clientKey, out IDisposable? lease)
    {
        lease = null;
        lock (_lock)
        {
            if (maxTotal > 0 && _total >= maxTotal)
                return false;
            _perClient.TryGetValue(clientKey, out var count);
            if (maxPerClient > 0 && count >= maxPerClient)
                return false;
            _perClient[clientKey] = count + 1;
            _total++;
        }
        lease = new Lease(this, clientKey);
        return true;
    }

    private void Release(string clientKey)
    {
        lock (_lock)
        {
            _total--;
            if (_perClient.TryGetValue(clientKey, out var count))
            {
                if (count <= 1) _perClient.Remove(clientKey);
                else _perClient[clientKey] = count - 1;
            }
        }
    }

    private sealed class Lease(ConnectionLimiter owner, string clientKey) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(clientKey);
        }
    }
}
