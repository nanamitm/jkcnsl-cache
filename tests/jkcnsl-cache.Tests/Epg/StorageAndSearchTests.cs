using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace jkcnsl_cache.Tests.Epg;

public sealed class EpgStorageServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jkcnsl-epgdb-" + Guid.NewGuid().ToString("N"));

    private EpgStorageService Create() =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EpgStorage:DbPath"] = Path.Combine(_dir, "epg.db"),
            ["EpgStorage:RetentionDays"] = "60",
        }).Build(), NullLogger<EpgStorageService>.Instance);

    private static EpgProgram P(string title, DateTimeOffset start) =>
        new(title, start, start.AddHours(1), "test", null, null);

    [Fact]
    public void Save_BeforeBackgroundStart_CreatesSchema()
    {
        // ProgramInfoService が ExecuteAsync より先に保存しに来ても失われない
        var storage = Create();
        var start = DateTimeOffset.UtcNow;
        storage.SavePrograms("jk1", [P("a", start)]);
        Assert.Single(storage.QueryPrograms(start.AddHours(-1), start.AddHours(2))["jk1"]);
    }

    [Fact]
    public void DateRange_IncludesImportedPrograms()
    {
        var storage = Create();
        var saved = DateTimeOffset.UtcNow;
        var imported = saved.AddDays(3);
        storage.SavePrograms("jk1", [P("a", saved)]);
        storage.ReplaceImportedPrograms("jk1", [P("b", imported)]);

        var (earliest, latest) = storage.GetDateRange();
        Assert.Equal(saved.ToUnixTimeSeconds(), earliest!.Value.ToUnixTimeSeconds());
        Assert.Equal(imported.AddHours(1).ToUnixTimeSeconds() - 1, latest!.Value.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DateRange_LastSecondMatchesScheduleAtBroadcastBoundary(int secondsPastFive)
    {
        var storage = Create();
        var boundary = new DateTimeOffset(2026, 6, 26, 5, 0, 0, TimeSpan.FromHours(9));
        var end = boundary.AddSeconds(secondsPastFive);
        storage.SavePrograms("jk1", [P("early", end.AddHours(-1))]);

        var (_, latest) = storage.GetDateRange();
        Assert.Equal(end.AddSeconds(-1), latest);
        var nextDay = storage.QueryPrograms(boundary, boundary.AddDays(1));
        Assert.Equal(nextDay.ContainsKey("jk1"), latest >= boundary);
    }

    [Fact]
    public void Cleanup_AlsoRemovesOldImportedPrograms()
    {
        var storage = Create();
        var old = DateTimeOffset.UtcNow.AddDays(-90);
        var recent = DateTimeOffset.UtcNow;
        storage.ReplaceImportedPrograms("jk1", [P("old", old)]);
        storage.ReplaceImportedPrograms("jk2", [P("recent", recent)]);

        storage.CleanupOldForTest();

        var all = storage.QueryImportedPrograms(old.AddDays(-1), recent.AddDays(1));
        Assert.False(all.ContainsKey("jk1"));
        Assert.True(all.ContainsKey("jk2"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}

public sealed class CommentStorageServiceTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "jkcnsl-notadir-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Export_UsesExactHalfOpenBoundsForWholeSecondRows()
    {
        using var service = new CommentStorageService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommentStorage:DbPath"] = _file,
            }).Build(), NullLogger<CommentStorageService>.Instance);
        async Task<List<CommentRow>> Read(DateTimeOffset from, DateTimeOffset to)
        {
            var rows = new List<CommentRow>();
            await foreach (var row in service.ExportAsync(from, to, "jk1"))
                rows.Add(row);
            return rows;
        }

        service.TryEnqueue("jk1", """{"chat":{"content":"test"}}"""u8.ToArray());
        await service.StartAsync(CancellationToken.None);
        // 起動直後に止めると .NET 10 では保存処理が一度も動かないことがあるため、書き込みを待ってから止める
        List<CommentRow> all = [];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((all = await Read(DateTimeOffset.MinValue, DateTimeOffset.MaxValue)).Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var at = Assert.Single(all).ReceivedAt;
        Assert.Single(await Read(at, at.AddTicks(1)));
        Assert.Empty(await Read(at.AddTicks(1), at.AddSeconds(1)));
        Assert.Empty(await Read(at.AddSeconds(-1), at));
    }

    [Fact]
    public async Task Start_WithUnusableDbPath_DoesNotFailOrBlockHostStartup()
    {
        // ディレクトリにしたい場所がファイルなので DB を作れない
        File.WriteAllText(_file, "x");
        var service = new CommentStorageService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CommentStorage:DbPath"] = Path.Combine(_file, "sub", "comments.db"),
            }).Build(),
            NullLogger<CommentStorageService>.Instance);

        await service.StartAsync(CancellationToken.None);   // 以前はここで例外になりサーバーが起動しなかった
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_file); } catch { }
    }
}

public class NicovideoSearchMatchTests
{
    private static readonly string[] Names = ChannelList.All.Select(c => c.Name).Distinct().ToArray();

    [Theory]
    [InlineData("【ニコニコ実況】BS10", "BS10", true)]
    [InlineData("【ニコニコ実況】BS10スターチャンネル", "BS10", false)]
    [InlineData("【ニコニコ実況】BS10スターチャンネル", "BS10スターチャンネル", true)]
    [InlineData("【ニコニコ実況】BS日テレ", "BS日テレ", true)]
    [InlineData("【ニコニコ実況】BS朝日", "BS日テレ", false)]
    [InlineData("【ニコニコ実況】NHK BSプレミアム4K", "NHK BS", false)]
    public void TitleMatchesChannel_PrefersLongestChannelName(string title, string name, bool expected) =>
        Assert.Equal(expected, NicovideoSearchService.TitleMatchesChannel(title, name, Names));
}
