using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace jkcnsl_cache.Tests.Epg;

// TVer / NHK 番組API の応答を返す偽のハンドラー。失敗させたいエリア・サービスを指定できる
internal sealed class FakeEpgHandler : HttpMessageHandler
{
    private static readonly TimeSpan Jst = TimeSpan.FromHours(9);
    public HashSet<int> FailingTVerAreas { get; } = new();
    public HashSet<string> FailingNhkServices { get; } = new();
    public List<string> Requests { get; } = new();

    // TVer のエリア → (broadcaster id, チャンネル)
    private static readonly Dictionary<(int Area, string Type), (string Id, string Label)[]> TVerBroadcasters = new()
    {
        [(23, "ota")] = [("120", "jk1"), ("128", "jk4")],
        [(41, "ota")] = [("588", "jk14")],
    };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        lock (Requests) Requests.Add(uri.ToString());
        var query = HttpUtility.ParseQueryString(uri.Query);

        if (uri.Host == "service-api.tver.jp")
        {
            var area = int.Parse(query["area"]!);
            var type = query["type"]!;
            if (FailingTVerAreas.Contains(area))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var date = DateOnly.ParseExact(query["date"]!, "yyyy/MM/dd");
            var contents = TVerBroadcasters.TryGetValue((area, type), out var list)
                ? list.Select(b => (object)new
                {
                    broadcaster = new { id = b.Id },
                    programs = new[] { Program($"TVer {b.Label} {date:MM-dd}", date) },
                }).ToArray()
                : [];
            return Json(new { result = new { contents } });
        }

        if (uri.Host == "program-api.nhk.jp")
        {
            var service = query["service"]!;
            if (FailingNhkServices.Contains(service))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var date = DateOnly.ParseExact(query["date"]!, "yyyy-MM-dd");
            var start = BroadcastStart(date);
            var body = new Dictionary<string, object>
            {
                ["list"] = new Dictionary<string, object>
                {
                    [service] = new[]
                    {
                        new
                        {
                            title = $"NHK {service} {date:MM-dd}",
                            start_time = start.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                            end_time = start.AddDays(1).ToString("yyyy-MM-ddTHH:mm:sszzz"),
                        },
                    },
                },
            };
            return Json(body);
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public static DateTimeOffset BroadcastStart(DateOnly date) =>
        new(date.ToDateTime(new TimeOnly(5, 0)), Jst);

    // 放送日の 5:00 から 24 時間の番組 1 本
    private static object Program(string title, DateOnly date)
    {
        var start = BroadcastStart(date);
        return new { title, startAt = start.ToUnixTimeSeconds(), endAt = start.AddDays(1).ToUnixTimeSeconds() };
    }

    private static Task<HttpResponseMessage> Json(object body) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        });
}

public sealed class ProgramInfoServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jkcnsl-epg-" + Guid.NewGuid().ToString("N"));
    private readonly FakeEpgHandler _handler = new();
    private static readonly DateOnly Day = new(2026, 11, 15);

    private ProgramInfoService Create(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["EpgStorage:DbPath"] = Path.Combine(_dir, "epg.db"),
            ["CacheServer:BroadcastTimeZone"] = "Asia/Tokyo",
            ["CacheServer:NhkProgramApi:API_Key"] = "test-key",
            ["CacheServer:AtxProgram:Enabled"] = "false",
            ["CacheServer:OujProgram:Enabled"] = "false",
            ["CacheServer:Bs4SubChannelProgram:Enabled"] = "false",
            ["CacheServer:BsTbsSubChannelProgram:Enabled"] = "false",
            ["CacheServer:BsFujiSubChannelProgram:Enabled"] = "false",
        };
        foreach (var (k, v) in extra ?? []) settings[k] = v;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ProgramInfoService(config, NullLogger<ProgramInfoService>.Instance,
            new ChannelsStreamBroadcaster(config), new ChannelCatalog(config),
            new EpgStorageService(config, NullLogger<EpgStorageService>.Instance), _handler);
    }

    [Theory]
    [InlineData("0001-01-01", true, false)]
    [InlineData("0001-01-02", true, true)]
    [InlineData("2026-02-29", false, false)]
    [InlineData("9999-12-30", true, true)]
    [InlineData("9999-12-31", false, false)]
    public void DayQueries_RequireRepresentableBoundaries(string text, bool utcDay, bool tokyoDay)
    {
        Assert.Equal(utcDay, PublicApiGuards.TryParseDay(text, out _));
        using var service = Create();
        Assert.Equal(tokyoDay, service.TryParseBroadcastDate(text, out var date));
        if (tokyoDay) ScheduleTitles(service, date);
    }

    // スケジュール API の結果から、チャンネルごとの番組名を取り出す
    private static Dictionary<string, string[]> ScheduleTitles(ProgramInfoService service, DateOnly date)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(service.CreateSchedulePayload(date)));
        return doc.RootElement.GetProperty("channels").EnumerateArray().ToDictionary(
            c => c.GetProperty("video").GetString()!,
            c => c.GetProperty("programs").EnumerateArray()
                .Select(p => p.GetProperty("title").GetString()!).ToArray());
    }

    [Fact]
    public async Task Nhk_FetchesTwoDays_SoTomorrowScheduleIsNotEmpty()
    {
        var service = Create();
        await service.RefreshEpgAsync(Day, CancellationToken.None);

        var today = ScheduleTitles(service, Day);
        var tomorrow = ScheduleTitles(service, Day.AddDays(1));

        Assert.Equal(["NHK g1 11-15"], today["jk1"]);
        Assert.Equal(["NHK g1 11-16"], tomorrow["jk1"]);   // 以前は NHK の当日分だけで置き換えて空になっていた
        Assert.Equal(["NHK s6 11-16"], tomorrow["jk104"]);
        Assert.Equal(["TVer jk4 11-16"], tomorrow["jk4"]);
    }

    [Fact]
    public async Task Nhk_Unavailable_TVerRemainsForJk1()
    {
        var service = Create();
        _handler.FailingNhkServices.Add("g1");
        await service.RefreshEpgAsync(Day, CancellationToken.None);

        Assert.Equal(["TVer jk1 11-15"], ScheduleTitles(service, Day)["jk1"]);
        Assert.Equal(["TVer jk1 11-16"], ScheduleTitles(service, Day.AddDays(1))["jk1"]);
    }

    [Fact]
    public async Task TVer_OneAreaFailing_DoesNotStopOtherSources()
    {
        var service = Create();
        _handler.FailingTVerAreas.Add(41);

        await service.RefreshEpgAsync(Day, CancellationToken.None);   // 以前はここで例外になり全体が止まった

        var today = ScheduleTitles(service, Day);
        Assert.Equal(["TVer jk4 11-15"], today["jk4"]);
        Assert.Equal(["NHK s5 11-15"], today["jk103"]);
        Assert.Empty(today["jk14"]);
    }

    [Fact]
    public async Task TVer_OneAreaFailing_KeepsPreviousProgramsForThatArea()
    {
        var service = Create();
        await service.RefreshEpgAsync(Day, CancellationToken.None);
        Assert.Equal(["TVer jk14 11-15"], ScheduleTitles(service, Day)["jk14"]);

        _handler.FailingTVerAreas.Add(41);
        await service.RefreshEpgAsync(Day, CancellationToken.None);

        Assert.Equal(["TVer jk14 11-15"], ScheduleTitles(service, Day)["jk14"]);
    }

    [Fact]
    public async Task TVer_AllAreasFailing_Throws()
    {
        var service = Create();
        foreach (var area in new[] { 23, 24, 27, 29, 41, 42 })
            _handler.FailingTVerAreas.Add(area);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefreshEpgAsync(Day, CancellationToken.None));
    }

    [Fact]
    public async Task Nhk_OneServiceFailing_OthersAreStillUsed()
    {
        var service = Create();
        _handler.FailingNhkServices.Add("s6");
        await service.RefreshEpgAsync(Day, CancellationToken.None);

        var today = ScheduleTitles(service, Day);
        Assert.Equal(["NHK s5 11-15"], today["jk103"]);
        Assert.Empty(today["jk104"]);

        // 成功したサービスは更新間隔内なので取り直さない。失敗したサービスも再試行間隔内は取り直さない
        _handler.Requests.Clear();
        _handler.FailingNhkServices.Clear();
        await service.RefreshEpgAsync(Day, CancellationToken.None);
        Assert.DoesNotContain(_handler.Requests, r => r.Contains("program-api.nhk.jp"));
        Assert.Equal(["NHK s5 11-15"], ScheduleTitles(service, Day)["jk103"]);
    }

    private static DateOnly CurrentBroadcastDate()
    {
        var jst = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9));
        var date = DateOnly.FromDateTime(jst.DateTime);
        return jst.Hour < 5 ? date.AddDays(-1) : date;
    }

    [Fact]
    public async Task AvoidWindow_PostponesOnlyWhenTodaysProgramsAreLoaded()
    {
        // 終日を回避時間帯にして、実行時刻に依存せず確認する
        var service = Create(new()
        {
            ["CacheServer:EpgUpdateAvoidWindow:Start"] = "00:00",
            ["CacheServer:EpgUpdateAvoidWindow:End"] = "23:59:59",
        });
        var now = new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.FromHours(9));
        var today = CurrentBroadcastDate();
        Assert.True(service.IsInEpgUpdateAvoidWindow(now));

        // 起動直後（今日の番組表がない）は時間帯の中でも取得する
        Assert.False(service.ShouldPostponeRefresh(now, today));

        await service.RefreshEpgAsync(today, CancellationToken.None);
        Assert.True(service.ShouldPostponeRefresh(now, today));
        // 放送日が切り替わった直後（前日に取得した当日分がある）も見送る
        Assert.True(service.ShouldPostponeRefresh(now, today.AddDays(1)));
        Assert.False(service.ShouldPostponeRefresh(now, today.AddDays(2)));
    }

    [Fact]
    public void AvoidWindow_Disabled_NeverPostpones()
    {
        var service = Create(new() { ["CacheServer:EpgUpdateAvoidWindow:Enabled"] = "false" });
        Assert.False(service.IsInEpgUpdateAvoidWindow(DateTimeOffset.UtcNow));
    }

    // らくらく番組表（BS4/BS-TBS サブチャンネル）形式の HTML。日付ごとに 1 番組（20:00 開始）
    private static string RakurakuHtml(params string[] dates)
    {
        var sb = new StringBuilder();
        foreach (var d in dates)
            sb.Append($@"<th data-date-string=""{d}""></th>");
        for (var i = 0; i < dates.Length; i++)
            sb.Append($@"<div class=""broadcaster_box""><ul>" +
                $@"<li data-program=""p{i}"" style=""height: 60px""><a href=""/p/{i}"">" +
                $@"<span class=""time"">20:00</span><span class=""title"">番組{i}</span></a></li>" +
                "</ul></div>");
        return sb.ToString();
    }

    [Fact]
    public void Rakuraku_PairsEachDayBlockWithItsDate()
    {
        var service = Create();
        var programs = service.ParseRakurakuSubChannelPrograms(RakurakuHtml("20261115", "20261116"), "test");

        Assert.Equal(2, programs.Count);
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 20, 0, 0, TimeSpan.FromHours(9)), programs[0].StartAt);
        Assert.Equal("番組0", programs[0].Title);
        Assert.Equal(new DateTimeOffset(2026, 11, 16, 20, 0, 0, TimeSpan.FromHours(9)), programs[1].StartAt);
        Assert.Equal("番組1", programs[1].Title);
    }

    [Fact]
    public void Rakuraku_InvalidDate_IgnoresWholePageInsteadOfShiftingDays()
    {
        var service = Create();
        // 2 日目が存在しない日付。捨てて詰めると 3 日目の番組が 2 日目の日付になってしまう
        var programs = service.ParseRakurakuSubChannelPrograms(
            RakurakuHtml("20261115", "20261399", "20261117"), "test");

        Assert.Empty(programs);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
