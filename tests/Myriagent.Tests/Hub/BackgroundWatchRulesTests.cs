using Myriagent.Agents;
using Myriagent.Hub;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 背景工作健檢：什麼時候自動請代理檢查（BackgroundWatchRules.Due、CanSend）、檢查過幾次的紀錄（ChecksOf、Record）、給代理的訊息與對話裡的提示
/// </summary>
public sealed class BackgroundWatchRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 15, 0, 0, DateTimeKind.Local);
    private static readonly DateTimeOffset NowOffset = new(Now);

    private static BackgroundWatchRules.Work Work(BackgroundHealthState state, TimeSpan ran, TimeSpan inState, string key = "t1", string label = "node build.mjs",
        int[]? ports = null, int? pid = 4321, int procs = 2)
        => new(key, label, state, Now - ran, Now - inState, ports ?? [], pid, procs);

    private static TimeSpan Min(double m) => TimeSpan.FromMinutes(m);

    private static TimeSpan Hr(double h) => TimeSpan.FromHours(h);

    [Fact]
    public void Due_伺服器一律不檢查()
    {
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Server, Hr(200), Hr(200), ports: [18736]), 0, null, Now).Should().BeNull();
    }

    [Fact]
    public void Due_程序不在了_過了寬限請一次_檢查過就不再請()
    {
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Gone, Hr(1), Min(2)), 0, null, Now).Should().BeNull("等晚到的結束通知");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Gone, Hr(1), Min(3)), 0, null, Now).Should().Be("gone");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Gone, Hr(50), Hr(40)), 1, NowOffset - Hr(39), Now).Should().BeNull();
    }

    [Fact]
    public void Due_沒有動靜_第幾次檢查等得愈久()
    {
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(1), Min(44)), 0, null, Now).Should().BeNull();
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(1), Min(45)), 0, null, Now).Should().Be("quiet");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(3.5), Hr(2.9)), 1, NowOffset - Hr(2), Now).Should().BeNull("檢查過一次：等 3 小時");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(3.5), Hr(3)), 1, NowOffset - Hr(2), Now).Should().Be("quiet");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(11), Hr(11.9)), 2, NowOffset - Hr(8), Now).Should().BeNull();
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(11), Hr(12)), 2, NowOffset - Hr(8), Now).Should().Be("quiet");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(100), Hr(100)), 3, NowOffset - Hr(50), Now).Should().BeNull("一個背景工作最多檢查三次");
    }

    [Fact]
    public void Due_執行很久_有動靜與看不出來的也請代理確認()
    {
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Active, Hr(3.9), Min(1)), 0, null, Now).Should().BeNull();
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Active, Hr(4), Min(1)), 0, null, Now).Should().Be("long");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Unknown, Hr(4), Hr(4), pid: null, procs: 0), 0, null, Now).Should().Be("long");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Active, Hr(11), Min(1)), 1, NowOffset - Hr(7), Now).Should().BeNull();
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Active, Hr(12), Min(1)), 1, NowOffset - Hr(8), Now).Should().Be("long");
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Active, Hr(36), Min(1)), 2, NowOffset - Hr(24), Now).Should().Be("long");
        // 沒有動靜還不夠久、但已經執行很久
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(5), Min(20)), 0, null, Now).Should().Be("long");
    }

    [Fact]
    public void Due_同一個背景工作兩次檢查至少隔三十分鐘()
    {
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(20), Hr(20)), 1, NowOffset - Min(29), Now).Should().BeNull();
        BackgroundWatchRules.Due(Work(BackgroundHealthState.Quiet, Hr(20), Hr(20)), 1, NowOffset - Min(30), Now).Should().Be("quiet");
    }

    [Fact]
    public void CanSend_對話兩次自動檢查隔三十分鐘_一天最多六次()
    {
        BackgroundWatchRules.CanSend(null, NowOffset).Should().BeTrue();
        BackgroundWatchRules.CanSend([], NowOffset).Should().BeTrue();
        BackgroundWatchRules.CanSend([NowOffset - Min(29)], NowOffset).Should().BeFalse();
        BackgroundWatchRules.CanSend([NowOffset - Min(30)], NowOffset).Should().BeTrue();
        var five = Enumerable.Range(1, 5).Select(i => NowOffset - Hr(i * 4)).ToList();
        BackgroundWatchRules.CanSend(five, NowOffset).Should().BeTrue();
        BackgroundWatchRules.CanSend([.. five, NowOffset - Hr(23)], NowOffset).Should().BeFalse("24 小時內已經六次");
        BackgroundWatchRules.CanSend([.. five, NowOffset - Hr(25)], NowOffset).Should().BeTrue("超過 24 小時的不算");
    }

    [Fact]
    public void ChecksOf_上次檢查比它開始得還早的是另一個背景工作()
    {
        var log = new BackgroundWatchLog([], [new BackgroundWatchEntry("t1", 2, NowOffset - Hr(1))]);

        BackgroundWatchRules.ChecksOf(null, "t1", Now - Hr(5)).Should().Be((0, null));
        BackgroundWatchRules.ChecksOf(log, "t2", Now - Hr(5)).Should().Be((0, null));
        BackgroundWatchRules.ChecksOf(log, "t1", Now - Hr(5)).Should().Be((2, NowOffset - Hr(1)));
        BackgroundWatchRules.ChecksOf(log, "t1", Now - Min(10)).Should().Be((0, null), "同樣說明、之後才開始的另一個背景工作");
    }

    [Fact]
    public void Record_檢查的各加一次_從頭算的歸零_已經結束的拿掉_自動的才記進當天的次數()
    {
        var log = new BackgroundWatchLog([NowOffset - Hr(30), NowOffset - Hr(2)],
            [new BackgroundWatchEntry("t1", 1, NowOffset - Hr(2)), new BackgroundWatchEntry("t2", 2, NowOffset - Hr(9)), new BackgroundWatchEntry("ended", 3, NowOffset - Hr(9))]);

        var next = BackgroundWatchRules.Record(log, ["t1", "t3"], [], ["t1", "t2", "t3"], NowOffset, automatic: true);

        next.Sent.Should().Equal(NowOffset - Hr(2), NowOffset);
        next.Works.Should().BeEquivalentTo([new BackgroundWatchEntry("t2", 2, NowOffset - Hr(9)), new BackgroundWatchEntry("t1", 2, NowOffset), new BackgroundWatchEntry("t3", 1, NowOffset)]);

        // 使用者按的：不算進當天的自動次數，但這個背景工作檢查過了
        var manual = BackgroundWatchRules.Record(log, ["t2"], [], ["t1", "t2"], NowOffset, automatic: false);
        manual.Sent.Should().Equal(NowOffset - Hr(2));
        manual.Works.Single(w => w.Key == "t2").Should().Be(new BackgroundWatchEntry("t2", 3, NowOffset));

        // 以前同樣說明的另一個背景工作留下的紀錄：從頭算
        BackgroundWatchRules.Record(log, ["t2"], ["t2"], ["t2"], NowOffset, automatic: true).Works.Should().Equal(new BackgroundWatchEntry("t2", 1, NowOffset));
        BackgroundWatchRules.Record(null, ["t1"], ["t1"], ["t1"], NowOffset, automatic: true).Should().BeEquivalentTo(
            new BackgroundWatchLog([NowOffset], [new BackgroundWatchEntry("t1", 1, NowOffset)]));
    }

    [Fact]
    public void Label與Evidence_名稱取一行摘要_證據照狀態寫()
    {
        BackgroundWatchRules.Label(new AgentBackgroundTool("執行指令", "bash", "npm test\n--watch", null)).Should().Be("npm test");
        BackgroundWatchRules.Label(new AgentBackgroundTool("子代理", "agent", null, null)).Should().Be("子代理");
        BackgroundWatchRules.Label(new AgentBackgroundTool(" ", "x", " ", null)).Should().Be("背景工作");

        BackgroundWatchRules.Evidence(Work(BackgroundHealthState.Server, Hr(14), Hr(14), ports: [18736, 18737]), Now)
            .Should().Be("程序還在（PID 4321，共 2 個程序），在監聽連接埠 18736、18737——是伺服器，閒著是正常的");
        BackgroundWatchRules.Evidence(Work(BackgroundHealthState.Active, Hr(5), Min(1), procs: 1), Now).Should().Be("程序還在（PID 4321），最近有 CPU 活動");
        BackgroundWatchRules.Evidence(Work(BackgroundHealthState.Quiet, Hr(5), Min(52)), Now).Should().Be("程序還在（PID 4321，共 2 個程序），但已經 52 分鐘沒有 CPU 活動、也沒有開新的程序");
        BackgroundWatchRules.Evidence(Work(BackgroundHealthState.Gone, Hr(5), Min(4)), Now).Should().Be("它的程序已經不在了（4 分鐘前就看不到），卻還列為執行中");
        BackgroundWatchRules.Evidence(Work(BackgroundHealthState.Unknown, Hr(5), Hr(5), pid: null, procs: 0), Now).Should().Be("找不到它對應的程序，看不出狀態");
    }

    [Fact]
    public void CheckText_列出背景工作與證據_要確認的排前面並標出來_請代理看了再決定()
    {
        var server = Work(BackgroundHealthState.Server, Hr(14), Hr(14), key: "s", label: "node preview-server.mjs", ports: [18736]);
        var stuck = Work(BackgroundHealthState.Quiet, Hr(2), Min(52), key: "q", label: "node repair.mjs --batch 3");
        var works = new[] { server, stuck };

        var text = BackgroundWatchRules.CheckText(works, new Dictionary<string, string> { ["q"] = "quiet" }, Now, manual: false);

        var lines = text.Split('\n');
        lines[0].Should().Be("（系統通知：Clode Myriagent 定時檢查這個對話的背景工作，有需要你確認的，這不是使用者送的訊息。）");
        lines[2].Should().Be("1. 【要確認】`node repair.mjs --batch 3`：已執行 2 小時；程序還在（PID 4321，共 2 個程序），但已經 52 分鐘沒有 CPU 活動、也沒有開新的程序；可能卡住了。");
        lines[3].Should().Be("2. `node preview-server.mjs`：已執行 14 小時；程序還在（PID 4321，共 2 個程序），在監聽連接埠 18736——是伺服器，閒著是正常的。");
        text.Should().Contain("卡住了或壞了：停掉它，找出原因並修正").And.Contain("不要為了檢查而重跑還在正常執行的工作");

        var manual = BackgroundWatchRules.CheckText(works, new Dictionary<string, string> { ["s"] = "asked" }, Now, manual: true);
        manual.Split('\n')[0].Should().Contain("使用者按了背景工作的「請代理檢查」");
        manual.Split('\n')[2].Should().StartWith("1. 【要確認】`node preview-server.mjs`").And.EndWith("；使用者想知道它是不是還正常。");

        // 很多個：只列前八個，要確認的一定在裡面
        var many = Enumerable.Range(0, 11).Select(i => Work(BackgroundHealthState.Active, Hr(1), Min(1), key: "k" + i, label: "job " + i)).ToList();
        var crowded = BackgroundWatchRules.CheckText(many, new Dictionary<string, string> { ["k10"] = "long" }, Now, manual: false);
        crowded.Should().Contain("1. 【要確認】`job 10`").And.Contain("（另外還有 3 個沒有列出。）").And.NotContain("`job 7`");
        crowded.Should().Contain("已經執行很久，請確認它還在往前進");
        BackgroundWatchRules.CheckText([Work(BackgroundHealthState.Gone, Hr(1), Min(5))], new Dictionary<string, string> { ["t1"] = "gone" }, Now, manual: false)
            .Should().Contain("可能已經結束或當掉、結果沒有回報");
    }

    [Fact]
    public void Notice_對話裡的提示寫出為什麼請代理檢查()
    {
        var quiet = Work(BackgroundHealthState.Quiet, Hr(2), Min(52), key: "q", label: "node repair.mjs");
        var gone = Work(BackgroundHealthState.Gone, Hr(2), Min(5), key: "g", label: "python sync.py");
        var longRun = Work(BackgroundHealthState.Active, Hr(4.5), Min(1), key: "l", label: "bash loop.sh");
        var other = Work(BackgroundHealthState.Server, Hr(2), Hr(2), key: "s", label: "npm run dev", ports: [5173]);
        var works = new[] { other, quiet, gone, longRun };

        BackgroundWatchRules.Notice(works, new Dictionary<string, string> { ["q"] = "quiet" }, Now, manual: false)
            .Should().Be("背景工作健檢：`node repair.mjs` 已經 52 分鐘沒有動靜，請代理檢查是不是還正常。");
        BackgroundWatchRules.Notice(works, new Dictionary<string, string> { ["g"] = "gone", ["l"] = "long" }, Now, manual: false)
            .Should().Be("背景工作健檢：`python sync.py` 的程序已經不在了、卻還列為執行中；`bash loop.sh` 已經執行 4 小時 30 分，請代理檢查是不是還正常。");
        BackgroundWatchRules.Notice(works, new Dictionary<string, string> { ["s"] = "asked" }, Now, manual: true).Should().Be("已請代理檢查背景工作：`npm run dev`。");

        var many = Enumerable.Range(0, 5).Select(i => Work(BackgroundHealthState.Active, Hr(5), Min(1), key: "k" + i, label: "job " + i)).ToList();
        BackgroundWatchRules.Notice(many, many.ToDictionary(w => w.Key, _ => "long"), Now, manual: false)
            .Should().Be("背景工作健檢：`job 0` 已經執行 5 小時；`job 1` 已經執行 5 小時；`job 2` 已經執行 5 小時（共 5 個），請代理檢查是不是還正常。");
    }
}
