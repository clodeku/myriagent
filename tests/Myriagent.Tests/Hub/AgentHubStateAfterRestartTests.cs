using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Cli;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;
using Myriagent.Update;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// app 重新啟動（換版）、紀錄不在記憶體時，對話的狀態不能跟著不見（2026-12-23 徹底檢查）：等你回答的提問照樣標著而且按得動、
/// 閒置時加的項目存得進去、最近的指令讀得回來、留守的背景工作的結果照樣交給代理
/// </summary>
public sealed class AgentHubStateAfterRestartTests
{
    private static readonly CliBinaryIdentity ClaudeCli = CliIdentities.Claude("2.1.295", fileId: 1);

    private static readonly AgentBackgroundTool Scan = new("執行指令", "bash", "dotnet test 擷取第一批", null, TaskId: "b1", StopId: "b1");

    private static bool Loaded(HubHarness h, string id) => h.OnUi(() => h.Hub.ItemsLoadedForTests(id));

    private static bool PublishedWaiting(HubHarness h, string id)
        => h.OnUi(() => ((IConversationPublishSource)h.Hub).SnapshotMeta([id])).Single().Waiting;

    private static void Maintain(HubHarness h, DateTime? now = null) => h.Ui.Invoke(() => h.Hub.RunMaintenance(now ?? DateTime.Now));

    private static List<AgentChatItem> OnDisk(HubHarness h, string id) => h.Store.LoadItems(id);

    // ───────────────────────────── 等你回答的提問 ─────────────────────────────

    /// <summary>Codex 問了問題、停下這一輪等回答，接著 app 重新啟動</summary>
    private static async Task<(HubHarness H, string Id, string CardId)> AskedThenRestartedAsync()
    {
        var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Codex, "查一下為什麼卡住");
        h.Raise(s, new AgentQuestionEvent("async:m1",
            [new AgentQuestion { Id = "m1:0", Text = "要哪種格式？", Options = { new AgentQuestionOption { Label = "Excel" }, new AgentQuestionOption { Label = "CSV" } } }], AnswerAsMessage: true));
        h.CompleteTurn(s, AgentTurnOutcome.Interrupted);
        var card = h.Items(id).Single(i => i.Kind == AgentItemKind.Question).Id;
        h.Store.LoadConversations().Single(c => c.Id == id).AwaitsAnswer.Should().BeTrue("記在 meta.json");
        await h.RestartAsync();
        return (h, id, card);
    }

    [Fact]
    public async Task 重新啟動之後_紀錄還沒讀進來_等你回應的標記照樣在_同步出去的也是()
    {
        var (h, id, card) = await AskedThenRestartedAsync();
        using var _ = h;
        Loaded(h, id).Should().BeFalse("還沒有人開它");

        PublishedWaiting(h, id).Should().BeTrue("手機與其他電腦的標記靠它");
        h.Command(h.Main, "ready");
        var row = (h.Main.Messages("init").Single()["conversations"] as JArray)!.Single(c => c.Value<string>("id") == id);
        row.Value<bool>("waiting").Should().BeTrue("側欄的清單");
        Loaded(h, id).Should().BeFalse("不必為了標記讀紀錄");

        h.Command(h.Main, "answer", new { conversationId = id, itemId = card, answers = new Dictionary<string, string[]> { ["m1:0"] = ["CSV"] } });

        await h.WaitUntilAsync(() => h.Sessions.Count == 2 && h.Sessions[1].Sent.Count == 1, "回答當成下一則訊息送出");
        h.Sessions[1].Sent.All[0].Input.Text.Should().Contain("我的回答：\n要哪種格式？：CSV");
        PublishedWaiting(h, id).Should().BeFalse();
        h.CompleteTurn(h.Sessions[1]);
        h.Store.LoadConversations().Single(c => c.Id == id).AwaitsAnswer.Should().BeNull("回答了：不再記");
    }

    [Fact]
    public async Task 重新啟動之後_略過提問_卡片標成略過_標記拿掉()
    {
        var (h, id, card) = await AskedThenRestartedAsync();
        using var _ = h;

        h.Command(h.Main, "skipQuestion", new { conversationId = id, itemId = card });

        h.Items(id).Single(i => i.Id == card).Status.Should().NotBe(AgentItemStatus.Waiting);
        PublishedWaiting(h, id).Should().BeFalse();
        await h.RestartAsync();
        PublishedWaiting(h, id).Should().BeFalse("存進去了");
    }

    // ───────────────────────────── 閒置時加的項目 ─────────────────────────────

    [Fact]
    public async Task 閒置時加的提示_維護時存進檔案_還沒維護就結束也存()
    {
        using var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude);
        h.CompleteTurn(s);

        h.Raise(s, new AgentNoticeEvent("背景程式結束了", IsError: false));
        OnDisk(h, id).Should().NotContain(i => i.Text == "背景程式結束了");
        Maintain(h);
        await h.WaitUntilAsync(() => OnDisk(h, id).Any(i => i.Text == "背景程式結束了"), "維護時在背景存");
        h.OnUi(() => h.Hub.ItemsUnsavedForTests(id)).Should().BeFalse("存了：之後才放得掉紀錄");

        h.Raise(s, new AgentNoticeEvent("第二則提示", IsError: false));
        await h.RestartAsync();
        OnDisk(h, id).Should().Contain(i => i.Text == "第二則提示", "結束時一起存");
        h.Items(id).Select(i => i.Text).Should().ContainInOrder("背景程式結束了", "第二則提示");
    }

    [Fact]
    public void 沒經過正常結束的收尾_閒置時加的提示也存()
    {
        using var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude);
        h.CompleteTurn(s);
        h.Raise(s, new AgentNoticeEvent("登出之前的提示", IsError: false));

        h.Ui.Invoke(() => h.Hub.Dispose());

        OnDisk(h, id).Should().Contain(i => i.Text == "登出之前的提示");
    }

    // ───────────────────────────── 最近的指令 ─────────────────────────────

    [Fact]
    public async Task 紀錄不在記憶體時要最近的指令_讀回來再回覆()
    {
        using var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude, "第一個指令");
        h.CompleteTurn(s);
        h.Send(h.Main, id, "第二個指令");
        h.CompleteTurn(s);
        await h.RestartAsync();
        Loaded(h, id).Should().BeFalse();

        h.Command(h.Main, "promptHistory", new { conversationId = id, requestId = "ph1" });

        var reply = await h.Main.WaitForAsync("promptHistory", m => m.Value<string>("requestId") == "ph1");
        reply["prompts"]!.Select(p => p.Value<string>("text")).Should().BeEquivalentTo("第一個指令", "第二個指令");
    }

    // ───────────────────────────── 留守的背景工作的結果 ─────────────────────────────

    private static void SetBackground(HubHarness h, FakeSession s, params AgentBackgroundTool[] tools)
    {
        s.HasLiveBackgroundWork = tools.Length > 0;
        s.LiveBackgroundTools = tools;
        h.Raise(s, new AgentBackgroundWorkEvent(tools.Length, tools, null));
    }

    /// <summary>閒置時還有背景工作、換到副帳戶、使用者接著送了一則（新帳戶的代理執行中），原本的程序留著跑完背景工作</summary>
    private static (string Id, FakeSession Old, FakeSession New) RunningWithCarried(HubHarness h)
    {
        h.Ui.Invoke(() => h.Hub.CarriedRetireDelay = TimeSpan.FromMilliseconds(20));
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "擷取競業資料");
        SetBackground(h, s1, Scan);
        h.CompleteTurn(s1);
        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id });
        h.Send(h.Main, id, "先整理第一批");
        var s2 = h.Sessions[^1];
        s2.Should().NotBeSameAs(s1);
        h.Raise(s2, new AgentSessionStartedEvent(h.Conversation(id)!.SessionId ?? "sess-2", null, null));
        return (id, s1, s2);
    }

    private static void ScanEnds(HubHarness h, FakeSession s)
    {
        h.Raise(s, new AgentTaskLifecycleEvent("b1", Ended: true, "local_bash", null, "tu-b1", Backgrounded: true, "completed", "exit code 0", null, false));
        SetBackground(h, s);
    }

    [Fact]
    public async Task 執行中收到的結果_還沒交給代理就重新啟動_之後照樣交給代理_只交一次()
    {
        using var h = new HubHarness();
        var (id, s1, _) = RunningWithCarried(h);
        ScanEnds(h, s1);
        h.Store.LoadConversations().Single(c => c.Id == id).CarriedResults.Should().ContainSingle("代理還在做別的：先記著")
            .Which.Label.Should().Be("執行指令：dotnet test 擷取第一批");

        await h.RestartAsync();
        var before = h.Sessions.Count;
        Maintain(h);

        await h.WaitUntilAsync(() => h.Sessions.Skip(before).SelectMany(s => s.Sent.All).Any(), "閒置時的維護交給代理");
        var sent = h.Sessions.Skip(before).SelectMany(s => s.Sent.All).Should().ContainSingle().Subject;
        sent.Input.Text.Should().Contain("1. 執行指令：dotnet test 擷取第一批——已完成");
        h.Store.LoadConversations().Single(c => c.Id == id).CarriedResults.Should().BeNull("交出去了");
        h.CompleteTurn(h.Sessions[^1]);
        Maintain(h);
        h.Sessions.Skip(before).SelectMany(s => s.Sent.All).Should().ContainSingle("只交一次");
    }

    [Fact]
    public async Task 停了很久才重開_結果不自動叫代理_附在下一則訊息()
    {
        using var h = new HubHarness();
        var (id, s1, _) = RunningWithCarried(h);
        ScanEnds(h, s1);
        await h.Ui.Invoke(() => h.Hub.ShutdownAsync());
        // 沒有接續這一輪（標記刪掉），meta.json 是兩個小時前寫的
        File.Delete(RunningTurnStore.PathFor(h.Store.GetConversationDirectory(id)));
        File.SetLastWriteTime(h.Store.GetMetaPath(id), DateTime.Now.AddHours(-2));
        var hub = h.OnUi(() => new AgentHub(h.Store, h.Host, h.Accounts, h.Cli, h.Settings, _ => throw new InvalidOperationException("不該開會話"), File.Exists));
        try
        {
            h.Ui.Invoke(() => hub.RunMaintenance(DateTime.Now));
            await h.Ui.DrainAsync();
            h.OnUi(() => hub.GetConversation(id)!.CarriedResults).Should().ContainSingle("留著，等使用者的下一則");
        }
        finally
        {
            h.Ui.Invoke(hub.Dispose);
        }
    }

    [Fact]
    public async Task 強制更新時留守的程序還在跑_這一輪由新版接回_記成中斷並告訴代理()
    {
        using var h = new HubHarness();
        await h.SwitchCliAsync(AgentProvider.Claude, null, ClaudeCli);
        h.Ui.Invoke(() =>
        {
            h.Hub.BackgroundSettle = TimeSpan.Zero;
            h.Hub.HandoffPoll = TimeSpan.FromMilliseconds(15);
            h.Hub.AttachProcessHost(new NullHost());
        });
        var (id, _, s2) = RunningWithCarried(h);
        h.ProcessStarted(s2, "r2", ClaudeCli);
        s2.SucceedRestarts("r");
        s2.Detachable = true;
        s2.DetachableWhileRunning = true;
        h.Raise(s2, new AgentToolStartedEvent("t1", "執行指令", "bash", "npm test", "npm test"));
        s2.SafePoint = false;
        h.Raise(s2, new AgentSafePointChangedEvent(ToolRunning: true, WaitingForUser: false, HasLiveBackgroundWork: false));

        // 留守的程序放不開（假會話預設）：一般的更新會一直等它，強制更新時跟著 app 結束
        (await h.OnUi(() =>
        {
            var preparing = h.Hub.PrepareForAppUpdateAsync(CancellationToken.None);
            h.Hub.ForceAppUpdate();
            return preparing;
        }).WaitAsync(TimeSpan.FromSeconds(10))).Ready.Should().BeTrue();
        var file = JsonConvert.DeserializeObject<AppResumeFile>(JsonConvert.SerializeObject(h.OnUi(() => h.Hub.BuildAppResume("tok", "0.2.1-aaaaaa1", "0.2.2-bbbbbb2"))))!;
        await h.RestartAsync();

        var saved = h.Store.LoadConversations().Single(c => c.Id == id).CarriedResults.Should().ContainSingle().Subject;
        saved.Outcome.Should().Be(CarriedOutcome.Lost);
        saved.Why.Should().Contain("更新");
        h.Ui.Invoke(() =>
        {
            h.Hub.AttachProcessHost(new NullHost());
            h.Hub.ScheduleAppResume(new PendingAppResume(file, ResumeValidity.Ok, "0.2.2", RolledBack: false));
        });
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => h.Sessions[^1].Attaches.Count == 1 && h.IsRunning(id), "這一輪由新版接回");
        var resumed = h.Sessions[^1];
        resumed.Sent.Count.Should().Be(0, "接回的一輪照常執行");
        h.CompleteTurn(resumed);

        await h.WaitUntilAsync(() => resumed.Sent.Count == 1, "這一輪結束後告訴代理");
        resumed.Sent.All[0].Input.Text.Should().Contain("1. 執行指令：dotnet test 擷取第一批——").And.Contain("Clode Myriagent 更新時");
    }

    /// <summary>只讓會話當成經主機開的（放得開）；接回由假會話自己做</summary>
    private sealed class NullHost : IAgentProcessHost
    {
        public HostedProcess Spawn(string fileName, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyList<KeyValuePair<string, string>> environment)
            => throw new AgentHostUnavailableException("測試用的主機不開程序");

        public HostedProcess Attach(AgentProcessDetachState state) => throw new AgentHostUnavailableException("測試用的主機不接回程序");

        public void Discard(AgentProcessDetachState state)
        {
        }

        public void DiscardUnclaimed()
        {
        }
    }

    // ───────────────────────────── 送出的途中 ─────────────────────────────

    /// <summary>換到另一個 Claude 帳戶之後送出第一則，停在等對話紀錄的副本那一步（程序還沒開）</summary>
    private static (string Id, TaskCompletionSource<bool> Copy) SendingWhileCopying(HubHarness h)
    {
        var (id, s) = h.StartConversation(h.Main, h.Claude, "查登入的 bug");
        h.Raise(s, new AgentTextCompletedEvent("b1", "找到了：逾時太短"));
        s.Transcript = h.Temp.WriteFile($"a\\{h.Conversation(id)!.SessionId}.jsonl", "{\"type\":\"user\"}\n");
        h.CompleteTurn(s);
        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id });
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Ui.Invoke(() => h.Hub.SetForkSourceCopyForTest(id, copy.Task));
        h.Send(h.Main, id, "改成 60 秒");
        h.Sessions.Should().ContainSingle("副本還沒好：程序還沒開");
        h.IsRunning(id).Should().BeTrue();
        return (id, copy);
    }

    [Fact]
    public async Task 等對話紀錄複製時按停止_不會照樣開始()
    {
        using var h = new HubHarness();
        var (id, copy) = SendingWhileCopying(h);

        h.Command(h.Main, "stop", new { conversationId = id });
        copy.SetResult(true);

        await h.WaitUntilAsync(() => !h.Hub.IsRunning(id), "停下來了");
        h.Sessions.Skip(1).SelectMany(s => s.Sent.All).Should().BeEmpty("按了停止就不送");
        h.Items(id).Should().Contain(i => i.Kind == AgentItemKind.Notice && i.Text.Contains("已停止"));
    }

    [Fact]
    public async Task 等對話紀錄複製時又立即換帳戶_訊息先送到_再換過去接著做()
    {
        using var h = new HubHarness();
        var (id, copy) = SendingWhileCopying(h);

        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude.Id, when = "now" });
        h.IsRunning(id).Should().BeTrue();
        copy.SetResult(true);

        await h.WaitUntilAsync(() => h.Sessions.Count == 2 && h.Sessions[1].Sent.Count == 1, "訊息先送到");
        h.Sessions[1].Sent.All[0].Input.Text.Should().Contain("改成 60 秒");
        h.CompleteTurn(h.Sessions[1]);
        await h.WaitUntilAsync(() => h.Hub.GetConversation(id)!.AccountId == h.Claude.Id, "這一輪之後換過去");
    }
}
