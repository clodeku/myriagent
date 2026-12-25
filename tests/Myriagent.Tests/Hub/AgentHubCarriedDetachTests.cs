using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Cli;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;
using Myriagent.Update;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 留守的程序（換帳戶時還有背景工作的舊程序）撐得過 app 更新（AgentHub.CarriedDetach.cs；以前換帳戶之前開著的預覽伺服器
/// 會一直擋著更新）：放得開的不擋更新、排空的最後一步放開、新版（或放棄更新時就地）接回；
/// 接不回去、中間當掉、回滾到舊版時代理都會知道那些背景工作停了
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubCarriedDetachTests
{
    private static readonly CliBinaryIdentity ClaudeCli = CliIdentities.Claude("2.1.355", fileId: 1);

    private static readonly AgentBackgroundTool Dev = new("執行指令", "bash", "npm run dev", null, TaskId: "b2", StopId: "b2");

    private const string LostWhy = "Clode Myriagent 更新時，原本的程序跟著結束了";

    private sealed class RecordingHost : IAgentProcessHost
    {
        public Recorder<AgentProcessDetachState> Discarded { get; } = new();

        private int unclaimed;

        public int DiscardUnclaimedCalls => Volatile.Read(ref unclaimed);

        public HostedProcess Spawn(string fileName, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyList<KeyValuePair<string, string>> environment)
            => throw new AgentHostUnavailableException("測試用的主機不開程序");

        public HostedProcess Attach(AgentProcessDetachState state) => throw new AgentHostUnavailableException("測試用的主機不接回程序");

        public void Discard(AgentProcessDetachState state) => Discarded.Add(state);

        public void DiscardUnclaimed() => Interlocked.Increment(ref unclaimed);
    }

    private static void Configure(HubHarness h, RecordingHost host) => h.Ui.Invoke(() =>
    {
        h.Hub.BackgroundSettle = TimeSpan.Zero;
        h.Hub.HandoffPoll = TimeSpan.FromMilliseconds(15);
        h.Hub.DetachReadyWait = TimeSpan.FromMilliseconds(60);
        h.Hub.CarriedRetireDelay = TimeSpan.FromMilliseconds(20);
        h.Hub.AttachProcessHost(host);
    });

    private static async Task<(HubHarness H, RecordingHost Host)> NewHarnessAsync()
    {
        var h = new HubHarness();
        await h.SwitchCliAsync(AgentProvider.Claude, null, ClaudeCli);
        await h.SwitchCliAsync(AgentProvider.Codex, null, CliIdentities.Codex("0.177.3", fileId: 1));
        var host = new RecordingHost();
        Configure(h, host);
        return (h, host);
    }

    private static void SetBackground(HubHarness h, FakeSession s, params AgentBackgroundTool[] tools)
    {
        s.HasLiveBackgroundWork = tools.Length > 0;
        s.LiveBackgroundTools = tools;
        h.Raise(s, new AgentBackgroundWorkEvent(tools.Length, tools));
    }

    /// <summary>開了預覽伺服器、這一輪結束、換到副帳戶：舊程序留守（經代理主機開的），對話目前沒有程序</summary>
    private static (string Id, FakeSession Old) Carried(HubHarness h, bool detachable = true)
    {
        var (id, s) = h.StartConversation(h.Main, h.Claude, "開預覽伺服器");
        h.ProcessStarted(s, "old1", ClaudeCli);
        s.SucceedRestarts("a");
        s.Detachable = detachable;
        SetBackground(h, s, Dev);
        h.CompleteTurn(s);
        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id });
        s.Disposed.Should().BeFalse("留守");
        return (id, s);
    }

    private static Task<AppUpdatePreparation> Prepare(HubHarness h, bool stopsBackground = false)
        => h.OnUi(() => h.Hub.PrepareForAppUpdateAsync(CancellationToken.None, stopsBackground));

    private static RunningTurnRecord? Marker(HubHarness h, string id) => RunningTurnStore.TryLoad(h.Store.GetConversationDirectory(id)).Record;

    /// <summary>同真的檔：寫出去再讀回來</summary>
    private static AppResumeFile Resume(HubHarness h)
        => ResumeIntentRules.Normalize(JsonConvert.DeserializeObject<AppResumeFile>(
            JsonConvert.SerializeObject(h.OnUi(() => h.Hub.BuildAppResume("tok", "0.2.1-aaaaaa1", "0.2.2-bbbbbb2")), JsonFile.Settings), JsonFile.Settings)!);

    private static List<string> SentTexts(HubHarness h) => h.Sessions.SelectMany(s => s.Sent.All).Select(s => s.Input.Text).ToList();

    private static CarriedResult[]? SavedResults(HubHarness h, string id) => h.Conversation(id)!.CarriedResults;

    private static async Task<RecordingHost> RestartAsync(HubHarness h, AppResumeFile? file, Action<FakeSession>? configure = null)
    {
        await h.RestartAsync();
        var host = new RecordingHost();
        h.OnSessionCreated = configure;
        Configure(h, host);
        if (file != null)
            h.Ui.Invoke(() => h.Hub.ScheduleAppResume(new PendingAppResume(file, ResumeValidity.Ok, "0.2.2", RolledBack: false)));
        return host;
    }

    [Fact]
    public async Task 放得開的留守程序_不擋更新_最後放開_新版接回_背景工作沒有中斷_做完的結果照樣交給新帳戶()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var journal = new FakeJournal();
        h.Ui.Invoke(() => h.Hub.AttachBackgroundJournal(journal));
        var (id, old) = Carried(h);
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse("放得開：由新版接回");
        h.OnUi(() => h.Hub.BackgroundWorkBlockers()).Should().BeNull();

        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();

        old.Detaches.Should().Be(1);
        old.Closes.Should().Be(0);
        h.OnUi(() => h.Hub.DetachedProcessCount).Should().Be(1, "app 結束時要向主機交棒");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse("放開之後也不算擋著");
        var file = Resume(h);
        file.Attached.Should().BeEmpty("對話目前沒有程序");
        var entry = file.Carried.Should().ContainSingle().Subject;
        entry.Id.Should().Be(id);
        entry.AccountId.Should().Be(h.Claude.Id, "換走之前的帳戶");
        entry.Tools.Should().Equal(Dev);
        entry.State!.Value<string>("Instance").Should().Be("old1");
        // 沒有人接回時（當掉、回滾到舊版）代理照樣會知道：先記成被中斷；running.json 不重複說
        SavedResults(h, id).Should().ContainSingle().Which.Should().Be(new CarriedResult("執行指令：npm run dev", CarriedOutcome.Lost, Why: LostWhy, Handoff: entry.Key));
        Marker(h, id).Should().BeNull("它不會跟著 app 結束");
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        SentTexts(h).Should().ContainSingle("還沒有結果，不能先告訴代理它停了");
        journal.Of("carry.detached").Should().ContainSingle().Which.Value<bool>("ok").Should().BeTrue();

        var host = await RestartAsync(h, file);
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => host.DiscardUnclaimedCalls == 1, "接回都有結果之後才清掉沒人認領的");

        var resumed = h.Sessions[^1];
        var attach = resumed.Attaches.All.Should().ContainSingle().Subject;
        attach.State.Value<string>("Instance").Should().Be("old1");
        attach.Settings.AccountKey.Should().StartWith(h.Claude.Id + "|", "以換走之前的帳戶接回");
        attach.Settings.ProcessHost.Should().BeSameAs(host);
        host.Discarded.Count.Should().Be(0);
        SentTexts(h).Should().ContainSingle("背景工作沒有中斷：不必告訴代理");
        SavedResults(h, id).Should().BeNull("接回了：先記的拿掉");
        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id);
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        var header = h.OnUi(() => h.Hub.RenderHeaderForTest(id))!;
        header["background"]!.Value<int>("carriedCount").Should().Be(1);
        header["background"]!["tasks"]!.Single().Value<string>("carried").Should().Be("Claude 主帳戶");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse("下次更新照樣放得開");

        // 做完了：結果照常交給新帳戶的代理，程序收掉
        h.Raise(resumed, new AgentTaskLifecycleEvent("b2", Ended: true, "local_bash", null, "tu-b2", Backgrounded: true, "completed", "Background command \"npm run dev\" completed", null, false));
        SetBackground(h, resumed);
        await h.WaitUntilAsync(() => SentTexts(h).Count == 2, "結果交給新帳戶的代理");
        SentTexts(h).Last().Should().Contain("執行指令：npm run dev").And.NotContain(LostWhy);
        h.Sessions[^1].Should().NotBeSameAs(resumed, "送的是新帳戶的程序");
        await h.WaitUntilAsync(() => resumed.Disposed, "都結束了：收掉留守的程序");
    }

    [Fact]
    public async Task 新版接不回去_結束留在主機的程序_告訴使用者與代理_只說一次()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = Carried(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();

        var host = await RestartAsync(h, Resume(h), s => s.FailAttach = true);
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => SentTexts(h).Count == 2, "告訴新帳戶的代理");

        SentTexts(h).Last().Split("執行指令：npm run dev").Should().HaveCount(2, "只列一次");
        SentTexts(h).Last().Should().Contain("接不回原本的程序");
        host.Discarded.All.Should().ContainSingle().Which.InstanceId.Should().Be("old1");
        h.Items(id).Should().Contain(i => i.NoticeKind == AgentNoticeKind.BackgroundTask && i.Text!.Contains("接不回原本的程序"));
        SavedResults(h, id).Should().BeNull();
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse();
    }

    [Fact]
    public async Task 沒有resume可照的啟動_當掉或回滾_照先記下的告訴代理背景工作停了()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = Carried(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();

        await RestartAsync(h, file: null);
        // 主視窗還沒就緒（還不知道接不接得回去）：先不說
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        SentTexts(h).Should().ContainSingle();
        h.Command(h.Main, "ready");
        h.Ui.Invoke(() => h.Hub.RunMaintenance());

        await h.WaitUntilAsync(() => SentTexts(h).Count == 2, "沒有人會接回：告訴代理");
        SentTexts(h).Last().Should().Contain("執行指令：npm run dev").And.Contain(LostWhy);
        SavedResults(h, id).Should().BeNull();
    }

    [Fact]
    public async Task 接回還沒有結果時送出_不說背景工作停了_接回之後也不說()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = Carried(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await RestartAsync(h, Resume(h), s => s.AttachGate = gate);
        h.OnUi(() => h.Hub.RenderHeaderForTest(id));
        h.Command(h.Main, "ready");
        await h.Ui.DrainAsync();
        var resumed = h.Sessions.Single(s => s.Attaches.Count == 1);

        h.Send(h.Main, id, "接著做");
        await h.WaitUntilAsync(() => SentTexts(h).Count == 2, "對話目前的程序不受影響：照常送出");
        SentTexts(h).Last().Should().NotContain(LostWhy);
        resumed.Sent.Count.Should().Be(0);
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        resumed.Disposed.Should().BeFalse("會話還沒接上，不代表程序結束了");

        gate.SetResult();
        await h.WaitUntilAsync(() => SavedResults(h, id) == null, "接回了");
        h.CompleteTurn(h.Sessions[^1]);
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        SentTexts(h).Should().HaveCount(2);
    }

    [Fact]
    public async Task 放棄這次更新_就地接回_下次照樣放得開()
    {
        var (h, host) = await NewHarnessAsync();
        using var _h = h;
        var (id, old) = Carried(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();

        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("使用者取消"));
        await h.Ui.DrainAsync();

        old.Attaches.Count.Should().Be(1);
        old.HasLiveBackgroundWork.Should().BeTrue();
        host.Discarded.Count.Should().Be(0);
        h.OnUi(() => h.Hub.DetachedProcessCount).Should().Be(0);
        SentTexts(h).Should().ContainSingle();
        SavedResults(h, id).Should().BeNull();
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");

        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        old.Detaches.Should().Be(2);
    }

    [Fact]
    public async Task 放開途中放棄更新_有了結果馬上接回()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, old) = Carried(h);
        old.DetachGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepare = Prepare(h);
        await h.WaitUntilAsync(() => old.Detaches == 1, "正在放開");
        prepare.IsCompleted.Should().BeFalse("還沒有結果，不能交棒");

        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("使用者取消"));
        old.Attaches.Count.Should().Be(0);
        old.DetachGate.SetResult();

        await h.WaitUntilAsync(() => old.Attaches.Count == 1 && SavedResults(h, id) == null, "馬上接回");
        old.HasLiveProcess.Should().BeTrue();
    }

    [Fact]
    public async Task 放不開的_照舊擋著更新_說得出原因()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, old) = Carried(h, detachable: false);
        old.DetachBlockerText = "notHosted";

        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeTrue();
        var blocker = h.OnUi(() => h.Hub.BackgroundWorkBlockers())!.Should().ContainSingle().Subject;
        blocker.Value<string>("conv").Should().Be(id);
        blocker.Value<string>("why").Should().Be("carried:notHosted");
    }

    [Fact]
    public async Task 最後一步放開失敗_一般更新留著等_協調器看得到_強制更新與使用者開了新版時照舊跟著結束()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, old) = Carried(h);
        old.FailDetach = true;

        var prepare = Prepare(h);
        await h.WaitUntilAsync(() => h.OnUi(() => h.Hub.BackgroundWorkRunning), "放開失敗：背景工作又擋著更新，協調器據此放棄這次");
        await Task.Delay(60);
        prepare.IsCompleted.Should().BeFalse("不能就這樣交棒：背景工作會跟著沒了");
        old.Detaches.Should().Be(1, "不再試");
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        h.OnUi(() => h.Hub.BackgroundWorkBlockers())!.Single().Value<string>("why").Should().Be("carried:cannotDetach");
        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("測試"));
        (await prepare.WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeFalse();
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse("下次再試");

        (await Prepare(h, stopsBackground: true).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue("使用者自己開了新版");
        Resume(h).Carried.Should().BeEmpty();
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("測試"));

        var forced = Prepare(h);
        h.Ui.Invoke(() => h.Hub.ForceAppUpdate());
        (await forced.WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue("強制更新");
    }

    [Fact]
    public async Task 新帳戶的一輪也還在執行_兩個程序都放開_都接回_快照不把留守的列成被停掉()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, old) = Carried(h);
        h.Send(h.Main, id, "接著改版面");
        await h.Ui.DrainAsync();
        var now = h.Sessions[^1];
        now.Should().NotBeSameAs(old);
        h.ProcessStarted(now, "new1", ClaudeCli);
        now.SucceedRestarts("n");
        h.Raise(now, new AgentSessionStartedEvent(h.Conversation(id)!.SessionId ?? "s-new", null, null));
        now.Detachable = true;
        now.DetachableWhileRunning = true;
        h.Raise(now, new AgentSafePointChangedEvent(false, false, HasLiveBackgroundWork: false));
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");

        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();

        now.Detaches.Should().Be(1);
        old.Detaches.Should().Be(1);
        Marker(h, id)!.BackgroundTasks.Should().BeEmpty("這一輪接不回去時，不能把沒有停的說成停了");
        var file = Resume(h);
        file.Attached.Should().ContainSingle();
        file.Carried.Should().ContainSingle();
        h.OnUi(() => h.Hub.DetachedProcessCount).Should().Be(2);
        int sent = SentTexts(h).Count;

        var host = await RestartAsync(h, file);
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => host.DiscardUnclaimedCalls == 1, "都接回了");
        h.Sessions.SelectMany(s => s.Attaches.All).Select(a => a.State.Value<string>("Instance")).Should().BeEquivalentTo("new1", "old1");
        h.IsRunning(id).Should().BeTrue();
        SentTexts(h).Should().HaveCount(sent);
        SavedResults(h, id).Should().BeNull();
        host.Discarded.Count.Should().Be(0);
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");
    }

    [Fact]
    public async Task 放開之後app結束_不關那個程序_對話被刪的才結束它()
    {
        var (h, host) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = Carried(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();

        h.Command(h.Main, "delete", new { conversationId = id });
        await h.WaitUntilAsync(() => host.Discarded.Count == 1, "沒有人要了");
        Resume(h).Carried.Should().BeEmpty();
    }

    [Fact]
    public void resume_json的留守程序缺欄位_丟掉或補齊_不丟例外()
    {
        var raw = JsonConvert.DeserializeObject<AppResumeFile>(
            """{ "Token": "t", "Carried": [ null, { "Id": "c1" }, { "Id": "c2", "AccountId": "a", "State": {}, "Tools": null, "Starts": null, "Labels": null, "Reported": null, "Cards": null } ] }""",
            JsonFile.Settings)!;

        var entry = ResumeIntentRules.Normalize(raw).Carried.Should().ContainSingle().Subject;

        entry.Id.Should().Be("c2");
        entry.Tools.Should().BeEmpty();
        entry.Starts.Should().BeEmpty();
        entry.Labels.Should().BeEmpty();
        entry.Cards.Should().BeEmpty();
        ResumeIntentRules.Normalize(new AppResumeFile { Carried = null! }).Carried.Should().BeEmpty();
    }
}
