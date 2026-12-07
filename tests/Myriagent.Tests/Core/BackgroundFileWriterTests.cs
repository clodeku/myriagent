using Myriagent.Core;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Core;

/// <summary>
/// 背景落盤（BackgroundFileWriter，2026-12-08：磁碟忙的時候 UI 執行緒等一次落盤會卡上好幾秒）：同一個檔只留最新的、照第一次排的順序寫、
/// 作廢與補寫、結束時等不到的在呼叫端補寫、收掉之後不收、資料夾不在不算失敗
/// </summary>
public sealed class BackgroundFileWriterTests : IDisposable
{
    private readonly TempDirectory temp = new("bg-writer");

    public void Dispose() => temp.Dispose();

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>記下寫的順序與執行緒；擋住第一筆（started 之後等 gate）</summary>
    private sealed class Log
    {
        private readonly List<(string What, int Thread)> entries = new();

        public void Add(string what)
        {
            lock (entries)
                entries.Add((what, Environment.CurrentManagedThreadId));
        }

        public List<string> What
        {
            get
            {
                lock (entries)
                    return entries.Select(e => e.What).ToList();
            }
        }

        public List<int> Threads
        {
            get
            {
                lock (entries)
                    return entries.Select(e => e.Thread).ToList();
            }
        }
    }

    [Fact]
    public void 寫的內容和同步寫的逐位元組相同_在背景執行緒()
    {
        var value = new Dictionary<string, object> { ["a"] = 1, ["說明"] = "中文\n第二行" };
        var syncPath = temp.Combine("sync.json");
        JsonFile.Write(syncPath, value);
        var bgPath = temp.Combine("bg", "value.json");

        using var writer = new BackgroundFileWriter();
        var bytes = JsonFile.SerializeToBytes(value);
        writer.Enqueue(bgPath, null, () => JsonFile.WriteBytes(bgPath, bytes)).Should().BeTrue();
        writer.Drain(Wait).Should().BeTrue();

        File.ReadAllBytes(bgPath).Should().Equal(File.ReadAllBytes(syncPath));
        writer.WorkerThreadId.Should().NotBe(Environment.CurrentManagedThreadId);
        File.Exists(bgPath + ".tmp").Should().BeFalse("暫存檔換成正式的檔了");
    }

    [Fact]
    public async Task 同一個檔只留最新的_照第一次排的順序寫()
    {
        var log = new Log();
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        using var writer = new BackgroundFileWriter();
        writer.Enqueue("block", "g0", () =>
        {
            started.Set();
            gate.Wait(Wait);
            log.Add("block");
        });
        started.Wait(Wait).Should().BeTrue();

        // 第一筆寫到一半：A 排了兩次（只寫最後那份、位置是第一次排的）、B 在中間
        writer.Enqueue("A", "g1", () => log.Add("A1"));
        writer.Enqueue("B", "g1", () => log.Add("B"));
        writer.Enqueue("A", "g1", () => log.Add("A2"));
        writer.IsKeyPending("A").Should().BeTrue();
        writer.IsPending("g1").Should().BeTrue();

        gate.Set();
        writer.Drain(Wait).Should().BeTrue();
        log.What.Should().Equal("block", "A2", "B");
        writer.IsPending("g1").Should().BeFalse();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Forget整組作廢_等正在寫的寫完_作廢之後重排的照新的位置()
    {
        var log = new Log();
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        using var writer = new BackgroundFileWriter();
        writer.Enqueue("c1/items", "c1", () =>
        {
            started.Set();
            gate.Wait(Wait);
            log.Add("items");
        });
        started.Wait(Wait).Should().BeTrue();
        writer.Enqueue("c1/meta", "c1", () => log.Add("meta"));
        writer.Enqueue("c2/meta", "c2", () => log.Add("c2"));

        var forget = Task.Run(() => writer.Forget("c1"));
        await Task.Delay(100);
        forget.IsCompleted.Should().BeFalse("正在寫的還沒寫完");
        gate.Set();
        (await forget.WaitAsync(Wait)).Should().BeTrue();

        // 作廢之後重排：排在 c2 之後（不會借用作廢掉的那個位置插隊）
        writer.Enqueue("c1/meta", "c1", () => log.Add("meta again"));
        writer.Drain(Wait).Should().BeTrue();
        log.What.Should().Equal("items", "c2", "meta again");
    }

    [Fact]
    public async Task ForgetKey只作廢那個檔_回傳有沒有作廢掉_正在寫的等它寫完()
    {
        var log = new Log();
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        using var writer = new BackgroundFileWriter();
        writer.Enqueue("p1", "c1", () =>
        {
            started.Set();
            gate.Wait(Wait);
            log.Add("p1");
        });
        started.Wait(Wait).Should().BeTrue();
        writer.Enqueue("p2", "c1", () => log.Add("p2"));
        writer.Enqueue("p3", "c1", () => log.Add("p3"));

        writer.ForgetKey("p2").Should().BeTrue("排著的被作廢");
        var forgetBusy = Task.Run(() => writer.ForgetKey("p1"));
        await Task.Delay(100);
        forgetBusy.IsCompleted.Should().BeFalse("p1 正在寫：等它寫完");
        gate.Set();
        (await forgetBusy.WaitAsync(Wait)).Should().BeFalse("p1 已經開始寫，不是作廢掉的");
        writer.Drain(Wait).Should().BeTrue();
        log.What.Should().Equal("p1", "p3");
        writer.ForgetKey("p3").Should().BeFalse("已經寫完");
    }

    [Fact]
    public async Task Settle在呼叫端寫完排著的_同一組正在寫的先等它()
    {
        var log = new Log();
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        using var writer = new BackgroundFileWriter();
        // 背景卡在別的組：c1 排著的只會由 Settle 寫
        writer.Enqueue("c2/items", "c2", () =>
        {
            started.Set();
            gate.Wait(Wait);
            log.Add("c2 items");
        });
        started.Wait(Wait).Should().BeTrue();
        writer.Enqueue("c1/meta", "c1", () => log.Add("meta"));
        writer.Enqueue("c1/running", "c1", () => log.Add("running"));

        writer.Settle("c1", "c1/running").Should().BeTrue();
        log.What.Should().Equal("running");
        log.Threads.Should().Equal(new[] { Environment.CurrentManagedThreadId }, "在呼叫端寫");
        writer.IsKeyPending("c1/meta").Should().BeTrue("只補寫指定的檔");
        writer.Settle("c1").Should().BeTrue();
        log.What.Should().Equal("running", "meta");

        // 同一組正在背景寫：Settle 等它寫完，回來時那一組排著的都寫好了
        writer.Enqueue("c2/meta", "c2", () => log.Add("c2 meta"));
        var settle = Task.Run(() => writer.Settle("c2"));
        await Task.Delay(100);
        settle.IsCompleted.Should().BeFalse("c2 正在寫：等它寫完");
        gate.Set();
        (await settle.WaitAsync(Wait)).Should().BeTrue();
        log.What.Should().Equal("running", "meta", "c2 items", "c2 meta");
    }

    [Fact]
    public async Task 結束時等不到的在呼叫端補寫_卡住的那一組逾時放棄()
    {
        var log = new Log();
        var stuck = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        using var writer = new BackgroundFileWriter();
        writer.Enqueue("slow/items", "slow", () =>
        {
            started.Set();
            stuck.Wait(Wait);
            log.Add("slow items");
        });
        started.Wait(Wait).Should().BeTrue();
        writer.Enqueue("slow/meta", "slow", () => log.Add("slow meta"));
        writer.Enqueue("a/meta", "a", () => log.Add("a"));
        writer.Enqueue("b/meta", "b", () => log.Add("b"));

        writer.Drain(TimeSpan.FromMilliseconds(200)).Should().BeFalse("背景卡在很慢的落盤");
        writer.SettleAll(TimeSpan.FromMilliseconds(300));
        log.What.Should().Equal("a", "b");
        log.Threads.Should().OnlyContain(t => t == Environment.CurrentManagedThreadId, "在呼叫端補寫");
        writer.IsKeyPending("slow/meta").Should().BeTrue("卡住的那一組放棄補寫（背景之後照樣會寫）");

        stuck.Set();
        writer.Drain(Wait).Should().BeTrue();
        log.What.Should().Equal("a", "b", "slow items", "slow meta");
        await Task.CompletedTask;
    }

    [Fact]
    public void 收掉之後不收_資料夾不在不算失敗_其他失敗回報()
    {
        var failures = new List<Exception>();
        var writer = new BackgroundFileWriter();
        var gone = temp.Combine("deleted-conversation", "meta.json");
        writer.Enqueue(gone, "c1", () => JsonFile.WriteBytes(gone, [1, 2, 3], createDirectory: false), ex => { lock (failures) failures.Add(ex); });
        writer.Enqueue("bad", "c2", () => throw new IOException("磁碟滿了"), ex => { lock (failures) failures.Add(ex); });
        writer.Drain(Wait).Should().BeTrue();

        Directory.Exists(Path.GetDirectoryName(gone)).Should().BeFalse("刪掉的對話不能被重建");
        lock (failures)
            failures.Select(f => f.Message).Should().Equal("磁碟滿了");
        writer.Written.Should().Be(2);

        writer.Dispose();
        writer.Enqueue("later", null, () => throw new InvalidOperationException("不該執行")).Should().BeFalse("收掉之後呼叫端自己同步寫");
    }
}
