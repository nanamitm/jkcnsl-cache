using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace jkcnsl_cache;

// ScheduledStartUtc が null = onair（即接続可）、non-null = 配信予定の開始時刻(UTC)
public record NicovideoSearchResult(string LvId, DateTime? ScheduledStartUtc, bool IsReserved = false);

public class NicovideoSearchService : IDisposable
{
    private readonly ILogger<NicovideoSearchService> _logger;
    private readonly TimeSpan _interval;
    private readonly HttpClient _http;

    // channel → 公式 ch ID（例 "ch2646436"）。対応する公式チャンネルがなければ null
    private readonly IReadOnlyDictionary<string, string?> _officialChIds;
    // channel → マッチに使うチャンネル名（例 "BS日テレ"）
    private readonly IReadOnlyDictionary<string, string> _searchNames;
    // 配信ページの時刻を UTC に変換するタイムゾーン
    private readonly TimeZoneInfo _broadcastTz;

    // 次の検索バッチを待つ TCS。volatile + Interlocked.Exchange で書き込み、Volatile.Read で読み取り
    private volatile TaskCompletionSource<IReadOnlyDictionary<string, NicovideoSearchResult?>> _nextBatch =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // 直近の検索結果キャッシュ（スリープ中にバッチを逃したチャンネルが即座に取得できるよう）
    private sealed record CachedBatch(IReadOnlyDictionary<string, NicovideoSearchResult?> Results, DateTimeOffset At);
    private volatile CachedBatch? _lastBatch;
    private readonly Dictionary<string, SearchLogState?> _lastLoggedStates = new();

    private sealed record SearchLogState(string LvId, bool IsReserved, DateTime? ScheduledStartUtc);

    // 検索ページの取得に失敗したときの再試行間隔（通常の検索間隔より短く）
    private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(2);
    // タイトル照合に使う全チャンネル名（"BS10" と "BS10スターチャンネル" のような包含関係を判定するため）
    private readonly string[] _allChannelNames;

    public NicovideoSearchService(IConfiguration config, ILogger<NicovideoSearchService> logger,
        ChannelCatalog channelCatalog)
    {
        _logger = logger;
        var intervalMinutes = Math.Max(1,
            config.GetValue<double>("CacheServer:NoStreamCheckIntervalMinutes", 30));
        _interval = TimeSpan.FromMinutes(intervalMinutes);

        var tzId = config.GetValue<string>("CacheServer:BroadcastTimeZone");
        _broadcastTz = string.IsNullOrEmpty(tzId)
            ? TimeZoneInfo.Local
            : ResolveTimeZone(tzId);
        _logger.LogInformation("[SearchService] 配信時刻のタイムゾーン: {Tz}", _broadcastTz.DisplayName);

        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
        }) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");
        _http.DefaultRequestHeaders.Add("Accept", "*/*");

        var officialChIds = new Dictionary<string, string?>();
        var searchNames = new Dictionary<string, string>();

        foreach (var ch in config.GetSection("CacheServer:Channels").GetChildren())
        {
            if (!ch.Key.StartsWith("co", StringComparison.Ordinal)) continue;

            var jkId = "jk" + ch.Key["co".Length..];  // "co141" → "jk141"

            // 対応する公式チャンネルの ch ID を config から取得
            var officialValue = config[$"CacheServer:Channels:{jkId}"];
            string? officialChId = null;
            if (officialValue != null && officialValue.StartsWith("nicovideo:ch", StringComparison.Ordinal))
                officialChId = officialValue["nicovideo:".Length..];  // → "ch2646436"

            var channelInfo = channelCatalog.All.FirstOrDefault(c => c.Video == jkId);
            if (channelInfo == null) continue;

            officialChIds[ch.Key] = officialChId;
            searchNames[ch.Key] = channelInfo.Name;
        }

        _officialChIds = officialChIds;
        _searchNames = searchNames;
        _allChannelNames = channelCatalog.All.Select(c => c.Name).Distinct().ToArray();
    }

    // タイトルに含まれるチャンネル名のうち最も長いものが name のときだけ一致とする。
    // 部分一致だけだと、"BS10" が "BS10スターチャンネル" の配信にも一致してしまう。
    internal static bool TitleMatchesChannel(string title, string name, IEnumerable<string> allNames)
    {
        if (!title.Contains(name, StringComparison.OrdinalIgnoreCase))
            return false;
        return !allNames.Any(other =>
            other.Length > name.Length &&
            other.Contains(name, StringComparison.OrdinalIgnoreCase) &&
            title.Contains(other, StringComparison.OrdinalIgnoreCase));
    }

    // NicovideoUpstreamChannel から呼ばれる：次の検索バッチ結果が来るまでブロック
    // スリープ中にバッチを逃した場合は直近キャッシュを即座に返す。
    // ただし「配信なし(null)」は即返ししない。チャンネル側が短周期で再確認を繰り返し、
    // メンテナンス時などにログと接続試行が増えるため、次の検索バッチまで待たせる。
    public async Task<NicovideoSearchResult?> WaitForNextResultAsync(string channel, string? failedLvId, CancellationToken ct)
    {
        var cached = _lastBatch;
        if (cached != null && DateTimeOffset.UtcNow - cached.At < _interval)
        {
            cached.Results.TryGetValue(channel, out var cachedResult);
            // スクレイピングに失敗した lv と同じキャッシュはスキップして次のバッチを待つ
            if (cachedResult != null && (failedLvId == null || cachedResult.LvId != failedLvId))
                return cachedResult;
        }

        var results = await _nextBatch.Task.WaitAsync(ct);
        results.TryGetValue(channel, out var result);
        return result;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (_searchNames.Count == 0) return;

        _logger.LogInformation("[SearchService] 開始 (間隔={Min}分, 対象={Channels})",
            (int)_interval.TotalMinutes, string.Join(", ", _searchNames.Keys));

        // 初回は即時実行。検索ページを取得できなかったときは結果を配らず（「配信なし」と
        // 区別できなくなるため）、短い間隔でやり直す。待っているチャンネルはそのまま待ち続ける。
        while (true)
        {
            var ok = await RunCycleAsync(ct);
            await Task.Delay(ok ? _interval : Min(_interval, FailureRetryInterval), ct);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private async Task<bool> RunCycleAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, NicovideoSearchResult?> results;
        try
        {
            results = await SearchAllAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SearchService] 検索に失敗しました。{Seconds}秒後に再試行します",
                (int)Min(_interval, FailureRetryInterval).TotalSeconds);
            return false;
        }

        // キャッシュを更新してから TCS を発火
        _lastBatch = new CachedBatch(results, DateTimeOffset.UtcNow);
        var tcs = Interlocked.Exchange(ref _nextBatch,
            new TaskCompletionSource<IReadOnlyDictionary<string, NicovideoSearchResult?>>(
                TaskCreationOptions.RunContinuationsAsynchronously));
        tcs.SetResult(results);
        return true;
    }

    private async Task<IReadOnlyDictionary<string, NicovideoSearchResult?>> SearchAllAsync(CancellationToken ct)
    {
        var results = _searchNames.Keys.ToDictionary(k => k, _ => (NicovideoSearchResult?)null);

        // 1リクエストで全 onair / reserved 結果を取得
        var onairPairs = await FetchPairsAsync("onair", ct);
        var reservedPairs = await FetchPairsAsync("reserved", ct);

        _logger.LogDebug("[SearchService] onair={OnairCount}件, reserved={ReservedCount}件",
            onairPairs.Count, reservedPairs.Count);

        // 同じ名前のチャンネル（放送大学テレビ jk231/jk232 など）が同じ枠を取り合わないよう、
        // 1 サイクルの中で 1 つの枠は 1 チャンネルにだけ割り当てる
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (channel, name) in _searchNames)
        {
            // onair から一致するものを検索
            foreach (var (lvId, title) in onairPairs)
            {
                if (assigned.Contains(lvId) || !TitleMatchesChannel(title, name, _allChannelNames)) continue;
                if (_officialChIds[channel] is { } chId &&
                    await IsOfficialStreamAsync(lvId, chId, ct))
                {
                    _logger.LogDebug("[SearchService] [{Channel}] {LvId} は公式配信のためスキップ", channel, lvId);
                    continue;
                }
                results[channel] = new NicovideoSearchResult(lvId, null);
                assigned.Add(lvId);
                LogResultChange(channel, results[channel], title);
                break;
            }
            if (results[channel] != null) continue;

            // reserved から一致するものを検索
            foreach (var (lvId, title) in reservedPairs)
            {
                if (assigned.Contains(lvId) || !TitleMatchesChannel(title, name, _allChannelNames)) continue;
                if (_officialChIds[channel] is { } chId &&
                    await IsOfficialStreamAsync(lvId, chId, ct))
                {
                    _logger.LogDebug("[SearchService] [{Channel}] {LvId} は公式配信のためスキップ", channel, lvId);
                    continue;
                }
                var startTime = await GetScheduledTimeAsync(lvId, ct);
                if (!startTime.HasValue)
                {
                    // watch ページで取得できない場合はタイトルの日付（年月日）を使う
                    var dm = Regex.Match(title, @"(\d{4})年(\d{1,2})月(\d{1,2})日");
                    if (dm.Success && DateTime.TryParseExact(
                            $"{dm.Groups[1].Value}/{dm.Groups[2].Value}/{dm.Groups[3].Value}",
                            "yyyy/M/d", System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.None, out var jst))
                        startTime = TimeZoneInfo.ConvertTimeToUtc(jst, _broadcastTz);
                }
                results[channel] = new NicovideoSearchResult(lvId, startTime, IsReserved: true);
                assigned.Add(lvId);
                LogResultChange(channel, results[channel], title);
                break;
            }

            if (results[channel] == null)
            {
                LogResultChange(channel, null, null);
                _logger.LogDebug("[SearchService] [{Channel}] 配信なし・予定なし", channel);
            }
        }

        return results;
    }

    // 【ニコニコ実況】で検索し (lvId, title) ペアの一覧を返す
    private async Task<List<(string LvId, string Title)>> FetchPairsAsync(string status, CancellationToken ct)
    {
        try
        {
            var url = $"https://live.nicovideo.jp/search?keyword={Uri.EscapeDataString("【ニコニコ実況】")}&status={status}";
            var html = await _http.GetStringAsync(url, ct);
            var matches = Regex.Matches(html,
                @"href=""(?:https://live\.nicovideo\.jp)?/watch/(lv\d{8,})[^""]*""[^>]*>\s*([^<\r\n]{3,80})");
            return matches
                .Select(m => (m.Groups[1].Value, WebUtility.HtmlDecode(m.Groups[2].Value).Trim()))
                .Where(p => !string.IsNullOrEmpty(p.Item2))
                .DistinctBy(p => p.Item1)
                .ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 空の一覧を返すと「配信なし」と区別できないので、呼び出し元へ失敗を伝える
            throw new InvalidOperationException($"検索ページを取得できませんでした (status={status})", ex);
        }
    }

    private void LogResultChange(string channel, NicovideoSearchResult? result, string? title)
    {
        var next = result == null
            ? null
            : new SearchLogState(result.LvId, result.IsReserved, result.ScheduledStartUtc);

        _lastLoggedStates.TryGetValue(channel, out var previous);
        if (Equals(previous, next))
        {
            if (result != null)
            {
                _logger.LogDebug("[SearchService] [{Channel}] {State}: {LvId} (変化なし)",
                    channel, result.IsReserved ? "reserved" : "onair", result.LvId);
            }
            return;
        }

        _lastLoggedStates[channel] = next;
        if (result == null)
        {
            _logger.LogInformation("[SearchService] [{Channel}] 配信なし・予定なし", channel);
            return;
        }

        if (result.IsReserved)
        {
            _logger.LogInformation("[SearchService] [{Channel}] 配信予定: {LvId} → {Time} JST",
                channel, result.LvId,
                result.ScheduledStartUtc.HasValue ? TimeZoneInfo.ConvertTimeFromUtc(result.ScheduledStartUtc.Value, _broadcastTz).ToString("MM/dd HH:mm") : "時刻不明");
            return;
        }

        _logger.LogInformation("[SearchService] [{Channel}] onair: {LvId} ({Title})",
            channel, result.LvId, title ?? "");
    }

    // lv が officialChId の公式チャンネル配信かどうかを確認（watch ページの embedded-data を参照）
    private async Task<bool> IsOfficialStreamAsync(string lvId, string officialChId, CancellationToken ct)
    {
        try
        {
            var html = await _http.GetStringAsync($"https://live.nicovideo.jp/watch/{lvId}", ct);
            var match = Regex.Match(html, @"<script[^>]* id=""embedded-data""[^>]*>");
            if (!match.Success) return false;
            match = Regex.Match(match.Value, @" data-props=""([^""]*)""");
            if (!match.Success) return false;
            using var doc = JsonDocument.Parse(HttpUtility.HtmlDecode(match.Groups[1].Value));
            if (!doc.RootElement.TryGetProperty("channel", out var ch)) return false;
            if (!ch.TryGetProperty("id", out var idProp)) return false;
            return idProp.GetString() == officialChId;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "[SearchService] 公式チャンネル確認失敗: {LvId}", lvId);
            return false;
        }
    }

    // reserved な lv の配信開始時刻を watch ページから取得（JST 表記 "2026/4/25(土) 17:00開始" をパース）
    private async Task<DateTime?> GetScheduledTimeAsync(string lvId, CancellationToken ct)
    {
        try
        {
            var html = await _http.GetStringAsync($"https://live.nicovideo.jp/watch/{lvId}", ct);
            // 形式1: "2026/4/27(土) 21:00開始"
            var m = Regex.Match(html, @"(\d{4}/\d{1,2}/\d{1,2})\([^)]+\)\s+(\d{2}:\d{2})開始");
            if (m.Success && DateTime.TryParseExact($"{m.Groups[1].Value} {m.Groups[2].Value}",
                    "yyyy/M/d HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var jst1))
                return TimeZoneInfo.ConvertTimeToUtc(jst1, _broadcastTz);
            // 形式2: "2026年4月27日(土) 21:00開始"
            var m2 = Regex.Match(html, @"(\d{4})年(\d{1,2})月(\d{1,2})日[^<]{0,20}(\d{2}:\d{2})開始");
            if (m2.Success && DateTime.TryParseExact(
                    $"{m2.Groups[1].Value}/{m2.Groups[2].Value}/{m2.Groups[3].Value} {m2.Groups[4].Value}",
                    "yyyy/M/d HH:mm", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var jst2))
                return TimeZoneInfo.ConvertTimeToUtc(jst2, _broadcastTz);
            return null;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogWarning(ex, "[SearchService] 配信予定時刻取得失敗: {LvId}", lvId);
            return null;
        }
    }

    // DI のシングルトンとして作られるので、コンテナの破棄時に HttpClient も片付ける
    public void Dispose() => _http.Dispose();

    // 設定のタイムゾーン ID が見つからない環境（Windows と Linux で ID が違うなど）でも起動を止めず、JST に寄せる
    private static TimeZoneInfo ResolveTimeZone(string tzId)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(tzId); }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time"); }
            catch { return TimeZoneInfo.CreateCustomTimeZone("JST", TimeSpan.FromHours(9), "JST", "JST"); }
        }
    }
}
