namespace jkcnsl_cache;

public class ChannelMonitorService : IHostedService
{
    private static readonly TimeSpan RestartInitialDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RestartMaxDelay = TimeSpan.FromMinutes(30);

    private readonly ChannelManager _channelManager;
    private readonly IConfiguration _config;
    private readonly NicovideoSearchService _searchService;
    private readonly ILogger<ChannelMonitorService> _logger;

    public ChannelMonitorService(ChannelManager channelManager, IConfiguration config,
        NicovideoSearchService searchService, ILogger<ChannelMonitorService> logger)
    {
        _channelManager = channelManager;
        _config = config;
        _searchService = searchService;
        _logger = logger;
        _fallbackStuckThreshold = TimeSpan.FromMinutes(
            Math.Max(1, config.GetValue<int>("CacheServer:FallbackStuckMinutes", 10)));
    }

    private static readonly TimeSpan FallbackWatchdogInterval = TimeSpan.FromMinutes(1);
    private readonly TimeSpan _fallbackStuckThreshold;
    private readonly Dictionary<string, DateTimeOffset> _lastWatchdogRestartAt = new();

    // StartAsync の引数は「起動の中断」用で、アプリ停止時にはキャンセルされない。
    // 各ループは停止時に止める必要があるので、このサービス専用のトークンを渡す。
    private readonly CancellationTokenSource _stoppingCts = new();
    private Task[] _loops = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var ct = _stoppingCts.Token;
        _loops =
        [
            RunWithRestartAsync("SearchLoop", () => _searchService.RunAsync(ct), ct),
            RunWithRestartAsync("ChannelStartup", () => StartChannelsAsync(ct), ct),
            RunWithRestartAsync("FallbackWatchdog", () => RunFallbackWatchdogAsync(ct), ct),
        ];
        return Task.CompletedTask;
    }

    // RunLoopAsync が（バグ等で）静かに停止し、fallbackLocal（公式ローカル待機中）から
    // 復帰しなくなったチャンネルを検出し、強制的に再起動する応急処置。
    // 再起動後は _fallbackStuckThreshold が経過するまで同チャンネルを再起動しない。
    // これにより watch_page_unavailable の待機（NoStreamCheckIntervalMinutes）が毎分中断されるのを防ぐ。
    private async Task RunFallbackWatchdogAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(FallbackWatchdogInterval, ct); }
            catch (OperationCanceledException) { break; }

            var now = DateTimeOffset.UtcNow;
            foreach (var (channel, status, fallbackSinceUtc, isScheduled, isIntentionalWait) in _channelManager.GetMonitoredChannelFallbackStates())
            {
                if (status != "fallbackLocal" || fallbackSinceUtc is not { } since) continue;
                // 配信予定の枠を待機中は意図的な fallbackLocal なので再起動しない。
                // ただし last restart time を now に更新し、配信開始直後（isScheduled=false 直後）に
                // 古い fallbackSinceUtc によって即時再起動されるのを防ぐ。
                if (isScheduled) { _lastWatchdogRestartAt[channel] = now; continue; }
                // 配信なし確認インターバル等の意図的な待機中は再起動しない（_noStreamCheckInterval を守るため）
                if (isIntentionalWait) { _lastWatchdogRestartAt[channel] = now; continue; }
                if (now - since < _fallbackStuckThreshold) continue;
                if (_lastWatchdogRestartAt.TryGetValue(channel, out var lastRestart) &&
                    now - lastRestart < _fallbackStuckThreshold) continue;

                _logger.LogWarning(
                    "[ChannelMonitor] [{Channel}] fallbackLocalが{Minutes}分以上継続しているため再起動します",
                    channel, (int)(now - since).TotalMinutes);
                await _channelManager.RestartChannelAsync(channel);
                _lastWatchdogRestartAt[channel] = now;
            }
        }
    }

    private async Task RunWithRestartAsync(string name, Func<Task> action, CancellationToken ct)
    {
        var delay = RestartInitialDelay;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await action();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "[ChannelMonitor] {Name} で未処理の例外が発生しました。{Delay}秒後に再起動します",
                    name, (int)delay.TotalSeconds);
            }

            try { await Task.Delay(AddJitter(delay), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, RestartMaxDelay.TotalSeconds));
        }
    }

    private static TimeSpan AddJitter(TimeSpan delay)
    {
        var seconds = (int)delay.TotalSeconds;
        var jitter = Random.Shared.Next(-seconds / 4, seconds / 4 + 1);
        return TimeSpan.FromSeconds(Math.Max(5, seconds + jitter));
    }

    // localstream は外部上流へ接続しないため即時開始する。
    // その後、外部上流だけ3秒ずつずらして順次接続（上流への一斉アクセスを防ぐ）。
    private async Task StartChannelsAsync(CancellationToken ct)
    {
        var channels = _config.GetSection("CacheServer:Channels")
            .GetChildren()
            .Where(IsMonitorTarget)
            .ToArray();

        foreach (var ch in channels.Where(ch => IsLocalStreamValue(ch.Value)))
        {
            if (ct.IsCancellationRequested) break;
            _channelManager.StartMonitoring(ch.Key);
        }

        foreach (var ch in channels.Where(ch => !IsLocalStreamValue(ch.Value)))
        {
            if (ct.IsCancellationRequested) break;
            _channelManager.StartMonitoring(ch.Key);
            try { await Task.Delay(3_000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // 先にループを止める。止めないと、チャンネルを止めた後にウォッチドッグが再起動したり、
        // 起動途中（3秒ずつずらして接続中）の残りのチャンネルが開始されたりする。
        await _stoppingCts.CancelAsync();
        try { await Task.WhenAll(_loops).WaitAsync(cancellationToken); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogWarning(ex, "[ChannelMonitor] ループの停止中に例外が発生しました"); }
        await _channelManager.StopMonitoredAsync();
    }

    // 5ch（"5ch:"）はポーリング型でアクセスが視聴者数に依存しないため常時監視せず、
    // コメントクライアントが接続している間だけ取得する。
    // （受信者がいないときの勢いは NichanMomentumService が subject.txt だけを取得して出す）
    private static bool IsMonitorTarget(IConfigurationSection ch) =>
        (ch.Key.StartsWith("jk", StringComparison.Ordinal) ||
         ch.Key.StartsWith("co", StringComparison.Ordinal)) &&
        ch.Value?.StartsWith("5ch:", StringComparison.OrdinalIgnoreCase) != true;

    private static bool IsLocalStreamValue(string? upstreamValue) =>
        upstreamValue?.StartsWith("localstream:", StringComparison.OrdinalIgnoreCase) == true;
}
