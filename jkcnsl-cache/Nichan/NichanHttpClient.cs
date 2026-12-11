using System.Collections.Concurrent;
using System.Net;

namespace jkcnsl_cache.Nichan;

public class NichanException : Exception
{
    public NichanException(string message, Exception? inner = null) : base(message, inner) { }
}

// 401/403 や長い Retry-After でホストへのアクセスを止めている間に投げる例外
public sealed class NichanHostBlockedException : NichanException
{
    public string Host { get; }
    public DateTimeOffset Until { get; }

    public NichanHostBlockedException(string host, DateTimeOffset until)
        : base($"{host} へのアクセスを {until.ToLocalTime():HH:mm:ss} まで停止しています")
    {
        Host = host;
        Until = until;
    }
}

// 5ch へのリクエストをすべてここに通し、全チャンネル合計でアクセス頻度を制限する。
// - 同一ホストへのリクエスト間隔を HostMinInterval 以上空ける
// - 同時リクエスト数を MaxConcurrentRequests 以下にする
// - 401/403 はホスト単位で BlockedWait の間止める、429/503 の Retry-After もホスト単位で守る
public sealed class NichanHttpClient : IDisposable
{
    private readonly HttpClient _client;
    private readonly NichanOptions _options;
    private readonly ILogger<NichanHttpClient> _logger;
    private readonly SemaphoreSlim _concurrency;
    private readonly ConcurrentDictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public NichanOptions Options => _options;
    public NichanStats Stats { get; } = new();

    // リダイレクトをたどる回数の上限
    private const int MaxRedirects = 5;

    public NichanHttpClient(IConfiguration config, ILogger<NichanHttpClient> logger)
        : this(NichanOptions.FromConfiguration(config), CreateHandler(), logger)
    {
    }

    // テスト用: 送信先のハンドラを差し替える
    internal NichanHttpClient(NichanOptions options, HttpMessageHandler handler, ILogger<NichanHttpClient> logger)
    {
        _options = options;
        _logger = logger;
        _concurrency = new SemaphoreSlim(_options.MaxConcurrentRequests);
        _client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", _options.UserAgent);
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        // dat の差分取得（Range）はバイト位置で行うため、自動展開はしない
        AutomaticDecompression = DecompressionMethods.None,
        // リダイレクトは SendAsync で 1 回ずつたどる。自動でたどると、リダイレクト先のホストに
        // 間隔の制限や 401/403 による停止がかからず、5ch 以外のホストへも行ってしまう
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseCookies = false,
    };

    public DateTimeOffset? GetBlockedUntil(string host)
    {
        if (!_hosts.TryGetValue(host, out var state))
            return null;
        var until = state.BlockedUntil;
        return until > DateTimeOffset.UtcNow ? until : null;
    }

    // 呼び出し側でレスポンスを Dispose すること。
    // リダイレクトは 1 回ずつここを通してたどる（どのホストへの要求にも間隔の制限と停止の確認がかかる）。
    // 行き先は 5ch のホストか元と同じホストに限る。最終的な URL は response.RequestMessage.RequestUri で分かる
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var originalHost = request.RequestUri!.Host;
        var current = request;
        List<HttpRequestMessage>? clones = null;
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                var response = await SendOnceAsync(current, ct);
                if (!IsRedirect(response.StatusCode))
                    return response;

                var location = response.Headers.Location;
                response.Dispose();
                if (location == null)
                    throw new NichanException($"リダイレクト先がありません: {current.RequestUri}");
                if (redirects >= MaxRedirects)
                    throw new NichanException($"リダイレクトが多すぎます: {request.RequestUri}");
                var target = location.IsAbsoluteUri ? location : new Uri(current.RequestUri!, location);
                if (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
                    throw new NichanException($"リダイレクト先が http(s) ではありません: {target}");
                if (!NichanThreadAddress.Is5chHost(target.Host) &&
                    !target.Host.Equals(originalHost, StringComparison.OrdinalIgnoreCase))
                    throw new NichanException($"5ch 以外へのリダイレクトはたどりません: {target}");
                current = CloneForRedirect(current, target);
                (clones ??= []).Add(current);
            }
        }
        finally
        {
            if (clones != null)
            {
                foreach (var clone in clones)
                    clone.Dispose();
            }
        }
    }

    private static bool IsRedirect(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    // 5ch への要求はすべて本文なしの GET なので、ヘッダー（Range・If-Modified-Since）だけ引き継ぐ
    private static HttpRequestMessage CloneForRedirect(HttpRequestMessage source, Uri target)
    {
        var clone = new HttpRequestMessage(HttpMethod.Get, target);
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return clone;
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var host = request.RequestUri!.Host;
        var state = _hosts.GetOrAdd(host, _ => new HostState());

        await _concurrency.WaitAsync(ct);
        try
        {
            await state.Gate.WaitAsync(ct);
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (state.BlockedUntil > now)
                {
                    Stats.RecordSkippedBlocked(host);
                    throw new NichanHostBlockedException(host, state.BlockedUntil);
                }
                var wait = state.LastRequest + _options.HostMinInterval - now;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, ct);
                state.LastRequest = DateTimeOffset.UtcNow;
            }
            finally
            {
                state.Gate.Release();
            }

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            }
            catch (HttpRequestException ex)
            {
                Stats.RecordNetworkError(host);
                throw new NichanException($"5ch との通信に失敗しました: {ex.Message}", ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                Stats.RecordNetworkError(host);
                throw new NichanException("5ch との通信がタイムアウトしました", ex);
            }

            var code = (int)response.StatusCode;
            Stats.RecordResponse(host, code, response.Content.Headers.ContentLength ?? 0);
            if (code is 401 or 403)
            {
                var until = DateTimeOffset.UtcNow + _options.BlockedWait;
                state.ExtendBlockedUntil(until);
                _logger.LogWarning("5ch {Host} から {Code} が返りました。{Until} までこのホストへのアクセスを停止します: {Uri}",
                    host, code, until.ToLocalTime().ToString("HH:mm:ss"), request.RequestUri);
                response.Dispose();
                throw new NichanHostBlockedException(host, until);
            }
            if (code is 429 or 503)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(1);
                if (delay < TimeSpan.FromSeconds(10)) delay = TimeSpan.FromSeconds(10);
                if (delay > TimeSpan.FromHours(1)) delay = TimeSpan.FromHours(1);
                var until = DateTimeOffset.UtcNow + delay;
                state.ExtendBlockedUntil(until);
                _logger.LogWarning("5ch {Host} から {Code} が返りました。{Seconds} 秒間このホストへのアクセスを停止します",
                    host, code, (int)delay.TotalSeconds);
                response.Dispose();
                throw new NichanHostBlockedException(host, until);
            }
            return response;
        }
        finally
        {
            _concurrency.Release();
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _concurrency.Dispose();
        foreach (var state in _hosts.Values)
            state.Gate.Dispose();
    }

    private sealed class HostState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public DateTimeOffset LastRequest = DateTimeOffset.MinValue;
        private long _blockedUntilTicks;

        public DateTimeOffset BlockedUntil
        {
            get
            {
                var ticks = Interlocked.Read(ref _blockedUntilTicks);
                return ticks == 0 ? DateTimeOffset.MinValue : new DateTimeOffset(ticks, TimeSpan.Zero);
            }
            set => Interlocked.Exchange(ref _blockedUntilTicks, value.UtcTicks);
        }

        public void ExtendBlockedUntil(DateTimeOffset until)
        {
            var target = until.UtcTicks;
            while (true)
            {
                var current = Interlocked.Read(ref _blockedUntilTicks);
                if (target <= current) return;
                if (Interlocked.CompareExchange(ref _blockedUntilTicks, target, current) == current) return;
            }
        }
    }
}
