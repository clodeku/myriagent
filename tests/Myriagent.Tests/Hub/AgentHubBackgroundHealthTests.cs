using Myriagent.Agents;
using Myriagent.Background;
using Myriagent.Hub;
using Myriagent.Usage;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 背景工作健檢（AgentHub.BackgroundHealth.cs）：維護計時器讓探針取樣，標頭的 background.tasks[].health 與「詳細」的 health 帶出狀態；
/// 可疑的（沒有動靜、程序不在了、執行很久）在對話閒置時隱藏送出檢查訊息請代理確認，伺服器不檢查；次數記在 meta、有上限；
/// 設定 backgroundWatch 關掉就不自動送，「請代理檢查」（taskCheck）照樣可以。探針是假的（照劇本回讀到的程序）
/// </summary>
public sealed class AgentHubBackgroundHealthTests
{
    private static readonly AgentBackgroundTool Repair = new("執行指令", "bash", "node repair.mjs --batch 3", "node repair.mjs --batch 3", TaskId: "b1", StopId: "b1");
    private static readonly AgentBackgroundTool Subagent = new("子代理", "agent", "檢查文件裡的連結", "把 docs 裡的連結都點一遍", StopId: "a1");

    /// <summary>假的根程序（建立時間是現在：中樞拿它和回報的開始時間比，取較早的）</summary>
    private static readonly HealthStamp Root = new(4321, DateTime.UtcNow.ToFileTimeUtc());

    private sealed class FakeProbe : IBackgroundHealthProbe
    {
        private readonly object gate = new();
        private readonly List<IReadOnlyList<HealthTarget>> samples = [];

        /// <summary>每個背景工作讀到什麼（null＝對不到程序）</summary>
        public Func<HealthWorkTarget, HealthReading?> Read { get; set; } = _ => null;

        public IReadOnlyList<IReadOnlyList<HealthTarget>> Samples
        {
            get
            {
                lock (gate)
                    return samples.ToList();
            }
        }

        public IReadOnlyDictionary<string, IReadOnlyList<HealthReading>> Sample(IReadOnlyList<HealthTarget> targets)
        {
            lock (gate)
                samples.Add(targets);
            var read = Read;
            return targets.ToDictionary(t => t.ConversationId,
                t => (IReadOnlyList<HealthReading>)t.Works.Select(w => read(w) ?? new HealthReading(w.Id, null, null, [], [], [])).ToList());
        }
    }

    private static HealthReading Alive(HealthWorkTarget work, ulong cycles, params int[] ports)
        => new(work.Id, Root, "pwsh.exe", [new HealthProcess(Root.Pid, Root.CreatedAt, cycles)], [], ports, Firm: true);

    private static HealthReading Dead(HealthWorkTarget work) => new(work.Id, Root, null, [], [], [], Firm: true);

    private static FakeProbe Attach(HubHarness h)
    {
        var probe = new FakeProbe();
        h.Ui.Invoke(() => h.Hub.AttachBackgroundHealth(probe));
        return probe;
    }

    /// <summary>維護跑一次（現在時間由測試給）並等這次取樣套用完</summary>
    private static async Task SampleAsync(HubHarness h, DateTime now)
    {
        h.Ui.Invoke(() => h.Hub.RunMaintenance(now));
        await h.OnUi(() => h.Hub.BackgroundHealthSettled);
        await h.Ui.DrainAsync();
    }

    /// <summary>這一輪結束、背景工作還在跑</summary>
    private static void EndTurnWithBackground(HubHarness h, FakeSession s, params AgentBackgroundTool[] tools)
    {
        s.HasLiveBackgroundWork = true;
        h.Raise(s, new AgentBackgroundWorkEvent(tools.Length, tools));
        h.CompleteTurn(s);
    }

    /// <summary>標頭 background.tasks[index].health（background 是 JSON 的 null 時不能直接取子欄位）</summary>
    private static JObject? HealthOf(JObject header, int index = 0)
        => header["header"] is JObject hd && hd["background"] is JObject bg && bg["tasks"] is JArray tasks && tasks.Count > index && tasks[index] is JObject task
            ? task["health"] as JObject
            : null;

    private static List<AgentChatItem> WatchNotices(HubHarness h, string id)
        => h.Items(id).Where(i => i.Kind == AgentItemKind.Notice && i.Text != null && (i.Text.StartsWith("背景工作健檢", StringComparison.Ordinal) || i.Text.StartsWith("已請代理檢查", StringComparison.Ordinal))).ToList();

    [Fact]
    public async Task 伺服器_標頭與詳細帶出狀態_跑再久也不自動檢查()
    {
        using var h = new HubHarness();
        var probe = Attach(h);
        probe.Read = w => Alive(w, 1000, 18736);
        var (id, s) = h.StartConversation(h.Main, h.Codex, "開預覽伺服器");
        h.Raise(s, new AgentToolStartedEvent("dev1", "執行指令", "bash", "node preview-server.mjs", "node preview-server.mjs --port 18736"));
        s.HasLiveBackgroundWork = true;
        var server = new AgentBackgroundTool("執行指令", "bash", "node preview-server.mjs", "node preview-server.mjs --port 18736", StopId: "dev1");
        h.Raise(s, new AgentBackgroundWorkEvent(1, [server], ["dev1"]));
        h.CompleteTurn(s);
        var t0 = DateTime.Now.AddMinutes(5);

        var mark = h.Main.Mark();
        await SampleAsync(h, t0);

        var header = await h.Main.WaitForAsync("header", m => HealthOf(m) != null, mark, conversationId: id);
        var health = HealthOf(header)!;
        health.Value<string>("state").Should().Be("server");
        health["ports"]!.Values<int>().Should().Equal(18736);
        health.Value<int>("pid").Should().Be(4321);
        health.Value<long>("since").Should().Be(new DateTimeOffset(t0).ToUnixTimeMilliseconds());
        var target = probe.Samples[0].Single();
        target.ConversationId.Should().Be(id);
        target.Works.Single().Command.Should().Be("node preview-server.mjs --port 18736", "指令全文交給探針比對命令列");
        target.Works.Single().Root.Should().BeNull("第一次還沒對到過程序");

        // 之後的取樣帶著上次對到的程序；狀態沒變不重送標頭
        mark = h.Main.Mark();
        await SampleAsync(h, t0.AddMinutes(1));
        var again = probe.Samples[1].Single().Works.Single();
        again.Root.Should().Be(Root);
        again.Firm.Should().BeTrue();
        again.Members.Should().Equal(Root);
        h.Main.Messages("header", mark, id).Should().NotContain(m => HealthOf(m) == null, "標頭一直帶著狀態");

        // 開了一整天：伺服器閒著是正常的，不請代理檢查
        await SampleAsync(h, t0.AddHours(30));
        s.Sent.Count.Should().Be(1);
        WatchNotices(h, id).Should().BeEmpty();
        h.Conversation(id)!.BackgroundWatch.Should().BeNull();

        // 「詳細」多了程序的資訊
        h.Command(h.Main, "taskDetail", new { conversationId = id, key = BackgroundTaskDetailRules.Key(server), requestId = "td1" });
        var detail = (await h.Main.WaitForAsync("taskDetail", m => m.Value<string>("requestId") == "td1"))["health"]!;
        detail.Value<string>("state").Should().Be("server");
        detail.Value<string>("program").Should().Be("pwsh.exe");
        detail.Value<int>("procs").Should().Be(1);
        detail.Value<long>("activeAt").Should().Be(new DateTimeOffset(t0).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task 沒有動靜_對話閒置時請代理檢查_記進meta_愈檢查等愈久_最多三次()
    {
        using var h = new HubHarness();
        var journal = new FakeJournal();
        h.Ui.Invoke(() => h.Hub.AttachBackgroundJournal(journal));
        var probe = Attach(h);
        probe.Read = w => Alive(w, 1000);
        var (id, s) = h.StartConversation(h.Main, h.Claude, "修影片");
        EndTurnWithBackground(h, s, Repair);
        var key = BackgroundTaskDetailRules.Key(Repair);
        var t0 = DateTime.Now.AddMinutes(3);

        var mark = h.Main.Mark();
        await SampleAsync(h, t0);
        HealthOf(await h.Main.WaitForAsync("header", m => HealthOf(m) != null, mark, conversationId: id))!.Value<string>("state").Should().Be("active", "第一次對到算有動靜");

        mark = h.Main.Mark();
        await SampleAsync(h, t0.AddMinutes(11));
        var quiet = HealthOf(await h.Main.WaitForAsync("header", m => HealthOf(m)?.Value<string>("state") == "quiet", mark, conversationId: id))!;
        quiet.Value<long>("since").Should().Be(new DateTimeOffset(t0).ToUnixTimeMilliseconds(), "從最後一次有動靜算起");

        await SampleAsync(h, t0.AddMinutes(44));
        s.Sent.Count.Should().Be(1, "還不到 45 分鐘");

        await SampleAsync(h, t0.AddMinutes(46));
        await h.WaitUntilAsync(() => s.Sent.Count == 2, "隱藏送出檢查訊息");
        var text = s.Sent.All[1].Input.Text;
        text.Should().StartWith("（系統通知：Clode Myriagent 定時檢查這個對話的背景工作");
        text.Should().Contain("【要確認】`node repair.mjs --batch 3`").And.Contain("已經 46 分鐘沒有 CPU 活動").And.Contain("可能卡住了").And.Contain("PID 4321");
        var notice = WatchNotices(h, id).Single();
        notice.Text.Should().Be("背景工作健檢：`node repair.mjs --batch 3` 已經 46 分鐘沒有動靜，請代理檢查是不是還正常。");
        notice.NoticeKind.Should().Be(AgentNoticeKind.BackgroundTask);
        h.Items(id).Should().NotContain(i => i.Kind == AgentItemKind.User && i.Text != null && i.Text.Contains("系統通知"), "檢查訊息不顯示成使用者的訊息");
        var log = h.Conversation(id)!.BackgroundWatch!;
        log.Sent.Should().Equal(new DateTimeOffset(t0.AddMinutes(46)));
        log.Works.Should().Equal(new BackgroundWatchEntry(key, 1, new DateTimeOffset(t0.AddMinutes(46))));
        journal.Of("bg.health").Select(e => (e["data"] ?? e).Value<string>("to")).Should().Equal("active", "quiet");
        var watch = journal.Of("bg.watch").Single();
        (watch["data"] ?? watch)["due"]![0]!.Value<string>("why").Should().Be("quiet");

        // 代理看過說沒事（背景工作還在）：下一次要連續 3 小時沒有動靜
        h.CompleteTurn(s);
        await SampleAsync(h, t0.AddMinutes(120));
        s.Sent.Count.Should().Be(2);
        await SampleAsync(h, t0.AddMinutes(181));
        await h.WaitUntilAsync(() => s.Sent.Count == 3, "第二次檢查");
        h.CompleteTurn(s);
        await SampleAsync(h, t0.AddHours(11));
        s.Sent.Count.Should().Be(3);
        await SampleAsync(h, t0.AddHours(12).AddMinutes(1));
        await h.WaitUntilAsync(() => s.Sent.Count == 4, "第三次檢查");
        h.CompleteTurn(s);
        h.Conversation(id)!.BackgroundWatch!.Works.Single().Checks.Should().Be(3);

        // 三次之後不再自動檢查
        await SampleAsync(h, t0.AddHours(100));
        s.Sent.Count.Should().Be(4);
        WatchNotices(h, id).Should().HaveCount(3);
    }

    [Fact]
    public async Task 有動靜就不算沒有動靜_執行中與有排隊的訊息時不送_方便了才送()
    {
        using var h = new HubHarness();
        var probe = Attach(h);
        ulong cycles = 1000;
        probe.Read = w => Alive(w, cycles);
        var (id, s) = h.StartConversation(h.Main, h.Claude, "修影片");
        EndTurnWithBackground(h, s, Repair);
        var t0 = DateTime.Now.AddMinutes(3);
        await SampleAsync(h, t0);

        // 每次取樣都有用到 CPU：一直是有動靜
        for (int i = 1; i <= 5; i++)
        {
            cycles += BackgroundHealthRules.ActiveCycles;
            await SampleAsync(h, t0.AddMinutes(i * 20));
        }
        s.Sent.Count.Should().Be(1);

        // 之後不動了；使用者正好送了一則、代理在執行：不插進去
        await SampleAsync(h, t0.AddMinutes(100 + 11));
        h.Send(h.Main, id, "順便看一下記錄");
        await h.WaitUntilAsync(() => s.Sent.Count == 2, "使用者的訊息送出");
        await SampleAsync(h, t0.AddMinutes(100 + 50));
        s.Sent.Count.Should().Be(2, "代理這一輪還在執行");
        WatchNotices(h, id).Should().BeEmpty();

        // 這一輪結束了：送
        h.CompleteTurn(s);
        await SampleAsync(h, t0.AddMinutes(100 + 60));
        await h.WaitUntilAsync(() => s.Sent.Count == 3, "對話閒置了才請代理檢查");
        s.Sent.All[2].Input.Text.Should().Contain("【要確認】`node repair.mjs --batch 3`");
    }

    [Fact]
    public async Task 接回程序後回報的開始時間重來_照根程序的建立時間算_一輪剛結束先等兩分鐘()
    {
        using var h = new HubHarness();
        var probe = Attach(h);
        var old = new HealthStamp(777, DateTime.UtcNow.AddHours(-5).ToFileTimeUtc());
        ulong cycles = 0;
        probe.Read = w => new HealthReading(w.Id, old, "bash.exe", [new HealthProcess(old.Pid, old.CreatedAt, cycles += BackgroundHealthRules.ActiveCycles)], [], [], Firm: true);
        var (id, s) = h.StartConversation(h.Main, h.Claude, "長時間的工作");
        EndTurnWithBackground(h, s, Repair);

        await SampleAsync(h, DateTime.Now.AddMinutes(1));
        s.Sent.Count.Should().Be(1, "一輪剛結束：先等兩分鐘");

        await SampleAsync(h, DateTime.Now.AddMinutes(3));
        await h.WaitUntilAsync(() => s.Sent.Count == 2, "根程序 5 小時前就開始了");
        s.Sent.All[1].Input.Text.Should().Contain("已執行 5 小時").And.Contain("最近有 CPU 活動").And.Contain("已經執行很久");
        WatchNotices(h, id).Single().Text.Should().StartWith("背景工作健檢：`node repair.mjs --batch 3` 已經執行 5 小時");
    }

    [Fact]
    public async Task 程序不在了卻還列為執行中_過了寬限請代理確認一次()
    {
        using var h = new HubHarness();
        var probe = Attach(h);
        probe.Read = w => Alive(w, 1000);
        var (id, s) = h.StartConversation(h.Main, h.Claude, "同步資料");
        EndTurnWithBackground(h, s, Repair);
        var t0 = DateTime.Now.AddMinutes(3);
        await SampleAsync(h, t0);

        probe.Read = Dead;
        var mark = h.Main.Mark();
        await SampleAsync(h, t0.AddMinutes(1));
        var gone = HealthOf(await h.Main.WaitForAsync("header", m => HealthOf(m)?.Value<string>("state") == "gone", mark, conversationId: id))!;
        gone.Value<long>("since").Should().Be(new DateTimeOffset(t0.AddMinutes(1)).ToUnixTimeMilliseconds());
        await SampleAsync(h, t0.AddMinutes(3));
        s.Sent.Count.Should().Be(1, "等晚到的結束通知");

        await SampleAsync(h, t0.AddMinutes(5));
        await h.WaitUntilAsync(() => s.Sent.Count == 2, "請代理確認");
        s.Sent.All[1].Input.Text.Should().Contain("它的程序已經不在了").And.Contain("可能已經結束或當掉、結果沒有回報");
        WatchNotices(h, id).Single().Text.Should().Be("背景工作健檢：`node repair.mjs --batch 3` 的程序已經不在了、卻還列為執行中，請代理檢查是不是還正常。");

        h.CompleteTurn(s);
        await SampleAsync(h, t0.AddHours(50));
        s.Sent.Count.Should().Be(2, "只請一次");
    }

    [Fact]
    public async Task 看不到程序的背景工作_執行很久才請代理確認_標頭不帶health()
    {
        using var h = new HubHarness();
        var probe = Attach(h);
        var (id, s) = h.StartConversation(h.Main, h.Claude, "檢查連結");
        EndTurnWithBackground(h, s, Subagent);
        var start = DateTime.Now;

        var mark = h.Main.Mark();
        await SampleAsync(h, start.AddHours(3.9));
        probe.Samples[0].Single().Works.Single().Command.Should().BeNull("子代理不是程序");
        h.Main.Messages("header", mark, id).Should().NotContain(m => HealthOf(m) != null);
        s.Sent.Count.Should().Be(1);

        await SampleAsync(h, start.AddHours(4).AddMinutes(1));
        await h.WaitUntilAsync(() => s.Sent.Count == 2, "執行了 4 小時");
        s.Sent.All[1].Input.Text.Should().Contain("【要確認】`檢查文件裡的連結`").And.Contain("找不到它對應的程序，看不出狀態").And.Contain("已經執行很久");
        WatchNotices(h, id).Single().Text.Should().StartWith("背景工作健檢：`檢查文件裡的連結` 已經執行 4 小時");
    }

    [Fact]
    public async Task 設定關掉不自動檢查_請代理檢查照樣可以_不方便時只提示()
    {
        using var h = new HubHarness();
        var probe = Attach(h);
        probe.Read = w => Alive(w, 1000);
        h.Command(h.Main, "setting", new { key = "backgroundWatch", value = false });
        h.Settings.BackgroundWatch.Should().BeFalse();
        var (id, s) = h.StartConversation(h.Main, h.Claude, "修影片");
        EndTurnWithBackground(h, s, Repair);
        var key = BackgroundTaskDetailRules.Key(Repair);
        var t0 = DateTime.Now.AddMinutes(3);
        await SampleAsync(h, t0);
        var mark = h.Main.Mark();
        await SampleAsync(h, t0.AddHours(5));
        s.Sent.Count.Should().Be(1, "設定關掉：不自動送");
        HealthOf(await h.Main.WaitForAsync("header", m => HealthOf(m)?.Value<string>("state") == "quiet", mark, conversationId: id)).Should().NotBeNull("狀態照樣標出來");

        // 不認得的背景工作
        mark = h.Main.Mark();
        h.Command(h.Main, "taskCheck", new { conversationId = id, key = "tzzz" });
        (await h.Main.WaitForAsync("toast", null, mark)).Value<string>("text").Should().Be("這個背景工作已經結束了");

        // 手動請代理檢查
        h.Command(h.Main, "taskCheck", new { conversationId = id, key });
        await h.WaitUntilAsync(() => s.Sent.Count == 2, "請代理檢查");
        var text = s.Sent.All[1].Input.Text;
        text.Should().StartWith("（系統通知：使用者按了背景工作的「請代理檢查」").And.Contain("【要確認】`node repair.mjs --batch 3`").And.Contain("使用者想知道它是不是還正常");
        WatchNotices(h, id).Single().Text.Should().Be("已請代理檢查背景工作：`node repair.mjs --batch 3`。");
        var log = h.Conversation(id)!.BackgroundWatch!;
        log.Sent.Should().BeEmpty("使用者按的不算自動檢查的次數");
        log.Works.Single().Should().BeEquivalentTo(new { Key = key, Checks = 1 });

        // 代理還在執行：只提示送指令的視窗
        mark = h.Main.Mark();
        h.Command(h.Main, "taskCheck", new { conversationId = id, key });
        (await h.Main.WaitForAsync("toast", null, mark)).Value<string>("text").Should().Be("代理這一輪還在執行，結束後再按一次");
        s.Sent.Count.Should().Be(2);
    }

    [Fact]
    public async Task 每週額度快用完時不自動檢查()
    {
        using var h = new HubHarness();
        var probe = Attach(h);
        probe.Read = Dead;
        var (id, s) = h.StartConversation(h.Main, h.Claude, "同步資料");
        EndTurnWithBackground(h, s, Repair);
        var now = DateTimeOffset.Now;
        h.Ui.Invoke(() => h.Accounts.SeedUsage(h.Claude.Id, new UsageSnapshot(now, "api", [new UsageWindow(UsageRules.WeeklyKey, "每週", 95, now.AddDays(2))], null, null, null, false)));
        var t0 = DateTime.Now.AddMinutes(3);

        await SampleAsync(h, t0);
        await SampleAsync(h, t0.AddMinutes(10));
        s.Sent.Count.Should().Be(1, "每週額度只剩 5%");
        WatchNotices(h, id).Should().BeEmpty();

        h.Ui.Invoke(() => h.Accounts.SeedUsage(h.Claude.Id, new UsageSnapshot(now, "api", [new UsageWindow(UsageRules.WeeklyKey, "每週", 40, now.AddDays(2))], null, null, null, false)));
        await SampleAsync(h, t0.AddMinutes(12));
        await h.WaitUntilAsync(() => s.Sent.Count == 2, "額度夠了就檢查");
    }

    [Fact]
    public async Task 背景工作結束後狀態清掉_同樣說明的下一個從頭算_沒接探針時什麼都不做()
    {
        using var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude, "修影片");
        EndTurnWithBackground(h, s, Repair);
        // 還沒接探針：維護照跑、不取樣
        h.Ui.Invoke(() => h.Hub.RunMaintenance(DateTime.Now.AddHours(9)));
        await h.OnUi(() => h.Hub.BackgroundHealthSettled);
        s.Sent.Count.Should().Be(1);

        var probe = Attach(h);
        probe.Read = w => Alive(w, 1000);
        var t0 = DateTime.Now.AddMinutes(3);
        await SampleAsync(h, t0);
        var mark = h.Main.Mark();
        await SampleAsync(h, t0.AddMinutes(20));
        await h.Main.WaitForAsync("header", m => HealthOf(m)?.Value<string>("state") == "quiet", mark, conversationId: id);

        // 背景工作結束：標頭的 background 沒了
        mark = h.Main.Mark();
        s.HasLiveBackgroundWork = false;
        h.Raise(s, new AgentBackgroundWorkEvent(0, []));
        await h.Main.WaitForAsync("header", m => m["header"]!["background"] is not JObject, mark, conversationId: id);
        int samples = probe.Samples.Count;
        await SampleAsync(h, t0.AddMinutes(30));
        probe.Samples.Count.Should().Be(samples, "沒有背景工作：不取樣");

        // 同樣說明的又開了一個：從頭算（第一次對到算有動靜，不沿用上一個的沒有動靜）
        mark = h.Main.Mark();
        s.HasLiveBackgroundWork = true;
        h.Raise(s, new AgentBackgroundWorkEvent(1, [Repair]));
        await SampleAsync(h, t0.AddMinutes(40));
        HealthOf(await h.Main.WaitForAsync("header", m => HealthOf(m) != null, mark, conversationId: id))!.Value<string>("state").Should().Be("active");
        probe.Samples[^1].Single().Works.Single().Root.Should().BeNull("新的背景工作還沒對到過程序");
    }
}
