using Microsoft.Data.Sqlite;
using MyriagentHub.Data;
using MyriagentHub.Hosting;
using MyriagentHub.Tests.TestSupport;

namespace MyriagentHub.Tests.Data;

/// <summary>
/// hub.db 開太久的連線與 WAL 大小的監看（2026-11-30：一台伺服器有一條連線佔著讀取交易兩天半，WAL 長到 138 MB、檢查點完全做不了，
/// 從 SQLite 看不出是誰）：記下 EF 的連線是誰開的、開了多久，開太久的回報一次；只記錄、不關連線
/// </summary>
public sealed class HubDbConnectionWatchTests
{
    [Fact]
    public void 規則_開多久算太久_WAL的告警只發一次_回到門檻以下重新算()
    {
        var after = TimeSpan.FromMinutes(10);
        HubDbConnectionWatchRules.Stale(1_000, 1_000 + 599_999, after).Should().BeFalse();
        HubDbConnectionWatchRules.Stale(1_000, 1_000 + 600_000, after).Should().BeTrue();

        HubDbConnectionWatchRules.WalStep(4 * 1024 * 1024, warned: false).Should().Be((false, false));
        HubDbConnectionWatchRules.WalStep(HubDbConnectionWatchRules.WalWarnBytes, warned: false).Should().Be((true, true));
        HubDbConnectionWatchRules.WalStep(138L * 1024 * 1024, warned: true).Should().Be((false, true), "告警過了不重複");
        HubDbConnectionWatchRules.WalStep(1024, warned: true).Should().Be((false, false), "做了檢查點、回到門檻以下：下次再超過要再告警");
    }

    [Fact]
    public void 規則_堆疊只留伺服器自己的方法()
    {
        HubDbConnectionWatchRules.Describe([
            "MyriagentHub.Data.HubDbConnectionWatch.Opened",
            "MyriagentHub.Data.SqlitePragmaInterceptor.ConnectionOpenedAsync",
            "Microsoft.EntityFrameworkCore.Storage.RelationalConnection.OpenAsync",
            "Microsoft.Data.Sqlite.SqliteConnection.Open",
            "System.Runtime.CompilerServices.AsyncMethodBuilderCore.Start",
            "MyriagentHub.Auth.SqliteTicketStore+<RetrieveAsync>d__12.MoveNext",
            "",
            "MyriagentHub.Auth.SessionService.FindAsync",
        ]).Should().Be("MyriagentHub.Auth.SqliteTicketStore+<RetrieveAsync>d__12.MoveNext ← MyriagentHub.Auth.SessionService.FindAsync");
        HubDbConnectionWatchRules.Describe(["System.Threading.Tasks.Task.Run"]).Should().Be("（堆疊裡沒有伺服器自己的方法）");
        HubDbConnectionWatchRules.Describe(Enumerable.Range(0, 30).Select(i => "MyriagentHub.X.M" + i), max: 3).Should().Be("MyriagentHub.X.M0 ← MyriagentHub.X.M1 ← MyriagentHub.X.M2");
    }

    [Fact]
    public void 開太久的連線回報一次_帶是誰開的_關掉再開重新算()
    {
        var time = new ManualTimeProvider();
        var watch = new HubDbConnectionWatch(time);
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        watch.Opened(connection);
        watch.OpenCount.Should().Be(1);

        time.Advance(TimeSpan.FromMinutes(9));
        watch.TakeStale(HubDbConnectionWatchRules.StaleAfter).Should().BeEmpty("還沒到 10 分鐘");

        time.Advance(TimeSpan.FromMinutes(2));
        var stale = watch.TakeStale(HubDbConnectionWatchRules.StaleAfter).Should().ContainSingle().Subject;
        stale.OpenMs.Should().Be(11 * 60_000);
        stale.Opener.Should().Contain(nameof(HubDbConnectionWatchTests), "堆疊寫得出是哪個方法開的");
        watch.TakeStale(HubDbConnectionWatchRules.StaleAfter).Should().BeEmpty("同一次開啟只回報一次");

        watch.Closed(connection);
        watch.OpenCount.Should().Be(0);
        watch.Opened(connection);
        time.Advance(TimeSpan.FromMinutes(11));
        watch.TakeStale(HubDbConnectionWatchRules.StaleAfter).Should().ContainSingle("同一個連線物件重新開啟：重新算、可以再回報");
    }

    [Fact]
    public void 沒收到關閉通知的連線_以連線自己的狀態為準_不誤報()
    {
        var time = new ManualTimeProvider();
        var watch = new HubDbConnectionWatch(time);
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        watch.Opened(connection);
        connection.Close();   // 沒有經過攔截器的關閉事件（例如直接釋放）

        time.Advance(TimeSpan.FromHours(1));
        watch.TakeStale(HubDbConnectionWatchRules.StaleAfter).Should().BeEmpty();
        watch.OpenCount.Should().Be(0);
        watch.Closed(new SqliteConnection("Data Source=:memory:"));   // 沒記過的連線：不丟例外
    }

    [Fact]
    public async Task 服務的EF連線開關都有通知到_用完就不算開著()
    {
        var dir = TempDir.Create();
        try
        {
            await using var host = await HubTestHost.StartAsync(dataDir: dir);
            var watch = host.Services.GetRequiredService<HubDbConnectionWatch>();
            var kv = host.Services.GetRequiredService<KvStore>();
            await kv.SetAsync("watch_probe", 1);
            (await kv.GetAsync<int>("watch_probe")).Should().Be(1);

            watch.OpenCount.Should().Be(0, "EF 每個操作開關一次連線，做完就關");
            watch.TakeStale(TimeSpan.Zero).Should().BeEmpty("沒有開著的連線");
            // 監看的那一輪照常跑完（WAL 很小、不告警）
            host.Services.GetServices<IHostedService>().OfType<HubDbConnectionWatchService>().Should().ContainSingle().Which.Sweep();
        }
        finally
        {
            TempDir.TryDelete(dir);
        }
    }
}
