using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Tests.TestSupport;
using Myriagent.Usage;

namespace Myriagent.Tests.Usage;

/// <summary>
/// 維護時存的 token 計數、用量分段（open.json）與用量歷史接了背景存檔器（2026-12-08：磁碟忙的時候維護計時器在 UI 執行緒等一次落盤會卡上好幾秒）：
/// Flush 交給背景、內容和同步寫的相同；FlushNow（結束 app）同步寫最新的、排著的較舊那份作廢；背景寫失敗了下次 Flush 重寫；
/// 移除帳戶的歷史時排著的那份作廢（刪掉之後不會被寫回來）
/// </summary>
public sealed class UsageStoresBackgroundWriteTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly TempDirectory temp = new("usage-bg");
    private readonly BackgroundFileWriter writer = new("測試存檔");

    public void Dispose()
    {
        writer.Dispose();
        temp.Dispose();
    }

    /// <summary>讓背景執行緒卡在別的檔（磁碟很忙）：回傳放開它的開關</summary>
    private ManualResetEventSlim Block()
    {
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        writer.Enqueue("busy-disk", null, () =>
        {
            started.Set();
            gate.Wait(Wait);
        });
        started.Wait(Wait).Should().BeTrue();
        return gate;
    }

    private static AgentUsage U(long input, long output, long cached) => new(input, output, cached, null);

    [Fact]
    public void token計數_Flush交給背景_FlushNow同步寫最新的_排著的較舊那份不會晚到()
    {
        var path = temp.Combine("usage-tokens.json");
        var day = new DateTime(2026, 12, 8, 9, 0, 0);
        var store = new TokenTallyStore(path) { Writer = writer };
        var gate = Block();
        try
        {
            store.Add("a1", day, U(100, 1, 0));
            store.Flush();
            writer.IsKeyPending(path).Should().BeTrue("交給背景");
            File.Exists(path).Should().BeFalse("UI 執行緒不等落盤");

            store.Add("a1", day, U(5, 5, 0));
            store.FlushNow();
            writer.IsKeyPending(path).Should().BeFalse("排著的較舊那份作廢");
            new TokenTallyStore(path).Sum("a1", day, 1).Should().Be(U(105, 6, 0), "結束 app：同步寫最新的");
        }
        finally
        {
            gate.Set();
        }
        writer.Drain(Wait).Should().BeTrue();
        new TokenTallyStore(path).Sum("a1", day, 1).Should().Be(U(105, 6, 0));

        // 平常的 Flush：背景寫出來的和同步寫的逐位元組相同
        store.Add("a1", day, U(1, 1, 1));
        store.Flush();
        writer.Drain(Wait).Should().BeTrue();
        var syncPath = temp.Combine("sync", "usage-tokens.json");
        var sync = new TokenTallyStore(syncPath);
        sync.Add("a1", day, U(100, 1, 0));
        sync.Add("a1", day, U(5, 5, 0));
        sync.Add("a1", day, U(1, 1, 1));
        sync.Flush();
        File.ReadAllBytes(path).Should().Equal(File.ReadAllBytes(syncPath));
    }

    [Fact]
    public void token計數_背景寫失敗_下次Flush沒有新的變動也重寫()
    {
        var path = temp.Combine("usage-tokens.json");
        var day = new DateTime(2026, 12, 8, 9, 0, 0);
        var store = new TokenTallyStore(path) { Writer = writer };
        using (new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            store.Add("a1", day, U(7, 7, 0));
            store.Flush();
            writer.Drain(Wait).Should().BeTrue();
            File.Exists(path).Should().BeFalse("暫存檔被別的程式佔著：寫入失敗");
        }
        store.Flush();
        writer.Drain(Wait).Should().BeTrue();
        new TokenTallyStore(path).Sum("a1", day, 1).Should().Be(U(7, 7, 0), "失敗的那份下次重寫");
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 9, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset Resets = new(2026, 12, 12, 1, 0, 0, TimeSpan.Zero);
    private static readonly AgentAccount Account = new() { Id = "a1", Provider = AgentProvider.Claude, Label = "Claude 甲" };

    private static UsageSnapshot Snap(double weekly)
        => new(T0, "api", new List<UsageWindow> { new("weekly", "每週", weekly, Resets) }, null, null, null, false);

    [Fact]
    public void 用量分段_Flush交給背景_FlushNow同步寫最新的_失敗了下次重寫()
    {
        var dir = temp.Combine("usage-segments");
        var open = Path.Combine(dir, "open.json");
        var store = new UsageSegmentStore(dir) { Writer = writer };
        store.Observe(Account, Snap(12), T0);
        var gate = Block();
        try
        {
            store.AddTokens("a1", "claude-opus-5-5", U(1_000, 10, 0), 0);
            store.Flush();
            writer.IsKeyPending(open).Should().BeTrue("交給背景");

            store.AddTokens("a1", "claude-opus-5-5", U(500, 5, 0), 0);
            store.FlushNow();
            writer.IsKeyPending(open).Should().BeFalse("排著的較舊那份作廢");
            new UsageSegmentStore(dir).OpenSegments().Single().Models["claude-opus-5-5"].Input.Should().Be(1_500, "結束 app：同步寫最新的");
        }
        finally
        {
            gate.Set();
        }
        writer.Drain(Wait).Should().BeTrue();
        new UsageSegmentStore(dir).OpenSegments().Single().Models["claude-opus-5-5"].Input.Should().Be(1_500, "較舊那份沒有晚到");

        using (new FileStream(open + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            store.AddTokens("a1", "claude-opus-5-5", U(1, 0, 0), 0);
            store.Flush();
            writer.Drain(Wait).Should().BeTrue();
        }
        new UsageSegmentStore(dir).OpenSegments().Single().Models["claude-opus-5-5"].Input.Should().Be(1_500, "寫入失敗");
        store.Flush();
        writer.Drain(Wait).Should().BeTrue();
        new UsageSegmentStore(dir).OpenSegments().Single().Models["claude-opus-5-5"].Input.Should().Be(1_501, "下次 Flush 重寫");
    }

    private static UsageSnapshot History(double percent)
        => new(DateTimeOffset.UtcNow, "api", new[] { new UsageWindow("session", "5 小時", percent, null) }, null, null, null, false);

    [Fact]
    public void 用量歷史_Flush交給背景_FlushNow同步寫最新的_移除帳戶時排著的作廢()
    {
        var store = new UsageHistoryStore(temp.Root) { Writer = writer };
        var acc = Path.Combine(temp.Root, "acc.json");
        var gone = Path.Combine(temp.Root, "gone.json");
        var gate = Block();
        try
        {
            store.Record("acc", History(10));
            store.Record("gone", History(50));
            store.Flush();
            writer.IsKeyPending(acc).Should().BeTrue("交給背景");
            writer.IsKeyPending(gone).Should().BeTrue();

            store.Remove("gone");
            writer.IsKeyPending(gone).Should().BeFalse("移除帳戶：排著的作廢，刪掉之後不會被寫回來");

            store.Record("acc", History(30));
            store.FlushNow();
            new UsageHistoryStore(temp.Root).GetLastSnapshot("acc")!.Windows.Single().Percent.Should().Be(30, "結束 app：同步寫最新的");
        }
        finally
        {
            gate.Set();
        }
        writer.Drain(Wait).Should().BeTrue();
        new UsageHistoryStore(temp.Root).GetLastSnapshot("acc")!.Windows.Single().Percent.Should().Be(30, "較舊那份沒有晚到");
        File.Exists(gone).Should().BeFalse();

        // 背景寫失敗：下次 Flush 重寫
        using (new FileStream(acc + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            store.Record("acc", History(60));
            store.Flush();
            writer.Drain(Wait).Should().BeTrue();
        }
        new UsageHistoryStore(temp.Root).GetLastSnapshot("acc")!.Windows.Single().Percent.Should().Be(30, "寫入失敗");
        store.Flush();
        writer.Drain(Wait).Should().BeTrue();
        new UsageHistoryStore(temp.Root).GetLastSnapshot("acc")!.Windows.Single().Percent.Should().Be(60, "下次 Flush 重寫");
    }
}
