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
/// app 更新時不關還在等背景工作的對話的程序（代理主機 H1，AgentHub.Detach.cs；設計 docs/plans/2026-11-26-agent-host.md）：
/// 排空碰到「閒置、背景工作在跑、放得開」的對話就放開程序（不等、不停），resume.json 的 Attached 讓新版接回；
/// 放棄更新時就地接回；放不開、接不回去都退回原本的做法（等背景工作／照 running.json 請代理確認）
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubDetachTests
{
    private static readonly CliBinaryIdentity ClaudeCli = CliIdentities.Claude("2.1.295", fileId: 1);

    private static readonly AgentBackgroundTool DevServer = new("執行指令", "bash", "npm run dev", null, StopId: "b1");

    /// <summary>記下中樞要主機結束哪些沒人接回的程序（假會話不經主機開程序，Spawn／Attach 用不到）</summary>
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

    private static async Task<(HubHarness H, RecordingHost Host)> NewHarnessAsync()
    {
        var h = new HubHarness();
        await h.SwitchCliAsync(AgentProvider.Claude, null, ClaudeCli);
        await h.SwitchCliAsync(AgentProvider.Codex, null, CliIdentities.Codex("0.160.1", fileId: 1));
        var host = new RecordingHost();
        h.Ui.Invoke(() =>
        {
            h.Hub.BackgroundSettle = TimeSpan.Zero;
            h.Hub.HandoffPoll = TimeSpan.FromMilliseconds(15);
            h.Hub.AttachProcessHost(host);
        });
        return (h, host);
    }

    /// <summary>一個回覆完、還在等背景工作（npm run dev）的 Claude 對話；detachable＝它的程序是經代理主機開的</summary>
    private static (string Id, FakeSession Session) WaitingBackground(HubHarness h, bool detachable = true, string instance = "a1")
    {
        var (id, s) = h.StartConversation(h.Main, h.Claude, "開開發伺服器");
        h.ProcessStarted(s, instance, ClaudeCli);
        s.SucceedRestarts("a");
        s.Detachable = detachable;
        s.HasLiveBackgroundWork = true;
        s.LiveBackgroundTools = [DevServer];
        h.Raise(s, new AgentBackgroundWorkEvent(1, [DevServer]));
        h.Raise(s, new AgentSafePointChangedEvent(false, false, HasLiveBackgroundWork: true));
        h.CompleteTurn(s);
        s.IsRunning = false;
        return (id, s);
    }

    private static Task<AppUpdatePreparation> Prepare(HubHarness h) => h.OnUi(() => h.Hub.PrepareForAppUpdateAsync(CancellationToken.None));

    private static RunningTurnRecord? Marker(HubHarness h, string id) => RunningTurnStore.TryLoad(h.Store.GetConversationDirectory(id)).Record;

    private static string? State(HubHarness h, string id) => h.OnUi(() => h.Hub.RenderHeaderRestartForTest(id)) is JObject o ? o.Value<string>("state") : null;

    private static AppResumeFile Resume(HubHarness h) => h.OnUi(() => h.Hub.BuildAppResume("tok", "0.2.1-aaaaaa1", "0.2.2-bbbbbb2"));

    private static List<string> SentTexts(HubHarness h) => h.Sessions.SelectMany(s => s.Sent.All).Select(s => s.Input.Text).ToList();

    /// <summary>新的 app：重建中樞（同一個資料夾）、接上主機、排定 resume.json 的接續，新建的會話先照 configure 設定</summary>
    private static async Task<RecordingHost> RestartWithResumeAsync(HubHarness h, AppResumeFile? file, Action<FakeSession>? configure = null)
    {
        await h.RestartAsync();
        var host = new RecordingHost();
        h.OnSessionCreated = configure;
        h.Ui.Invoke(() =>
        {
            h.Hub.AttachProcessHost(host);
            if (file != null)
                h.Hub.ScheduleAppResume(new PendingAppResume(file, ResumeValidity.Ok, "0.2.2", RolledBack: false));
        });
        return host;
    }

    [Fact]
    public async Task 背景工作擋著更新的對話_列出是哪個與為什麼放不開_放得開的不列()
    {
        // 2026-12-04：一台電腦的更新被「背景工作還在跑」擋了一整晚，日誌裡看不出是哪個對話、為什麼放不開
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var journal = new FakeJournal();
        h.Ui.Invoke(() => h.Hub.AttachBackgroundJournal(journal));
        var (free, _) = WaitingBackground(h, detachable: true, "c1");
        var (stuck, s) = WaitingBackground(h, detachable: true, "c2");
        h.OnUi(() => h.Hub.BackgroundWorkBlockers()).Should().BeNull("兩個都放得開：不擋更新");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse();

        s.DetachBlocked = true;
        s.DetachBlockerText = "noCheckpoint";

        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeTrue();
        var blocker = h.OnUi(() => h.Hub.BackgroundWorkBlockers())!.Should().ContainSingle("放得開的那個不列").Subject;
        blocker.Value<string>("conv").Should().Be(stuck).And.NotBe(free);
        blocker.Value<string>("why").Should().Be("noCheckpoint");
        blocker.Value<bool>("running").Should().BeFalse();
        blocker.Value<int>("bgCount").Should().Be(1);

        // 平常的快照也帶：每 10 分鐘一筆，看得出什麼時候開始擋、原因有沒有變
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        var rows = journal.Of("bg.snapshot").Should().ContainSingle().Subject["conversations"]!.OfType<JObject>().ToList();
        rows.Single(r => r.Value<string>("conv") == stuck).Value<string>("blocksUpdate").Should().Be("noCheckpoint");
        rows.Single(r => r.Value<string>("conv") == free).Value<string>("blocksUpdate").Should().BeNull();
    }

    /// <summary>背景指令跑完、CLI 自己開了一輪，那一輪停下來等使用者回答（會話照舊回報有背景工作，放不開）</summary>
    private static (string Id, FakeSession Session) OwnTurnAsking(HubHarness h, bool ownTurnOnly)
    {
        var (id, s) = WaitingBackground(h, detachable: true);
        if (ownTurnOnly)
        {
            s.LiveBackgroundTools = [];
            h.Raise(s, new AgentBackgroundWorkEvent(0, []));
        }
        s.IsRunning = true;
        s.BackgroundIsOwnTurnOnly = ownTurnOnly;
        h.Raise(s, new AgentIdleTurnStartedEvent(AfterBackgroundTask: true));
        s.DetachBlocked = true;
        s.DetachBlockerText = "waitingUser";
        h.Raise(s, new AgentApprovalEvent("r1", "執行指令", "bash", "git status", null, "t1", CanAllowForSession: true));
        h.Raise(s, new AgentSafePointChangedEvent(false, WaitingForUser: true, HasLiveBackgroundWork: true));
        return (id, s);
    }

    [Fact]
    public async Task 代理自己開的一輪停下來等使用者_沒有背景工作_不擋更新_排空時照一般等回應的停下()
    {
        // 2026-12-23 實機：背景指令跑完、Claude 自己開了一輪之後問了問題，橫幅一直說「背景工作還在跑」，更新等到有人回答才開始
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, s) = OwnTurnAsking(h, ownTurnOnly: true);

        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse("沒有背景工作，和一般等你回應的一輪一樣");
        h.OnUi(() => h.Hub.BackgroundWorkBlockers()).Should().BeNull();
        h.OnUi(() => h.Hub.BackgroundWorkBlockerTitles()).Should().BeEmpty();

        var preparation = await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5));

        preparation.Ready.Should().BeTrue();
        s.Detaches.Should().Be(0, "回覆要寫回這個程序：不放開");
        var request = s.Restarts.All.Should().ContainSingle().Subject;
        request.Mode.Should().Be(AgentRestartMode.Immediate);
        request.ContinuationText.Should().Contain("你正在等使用者回應").And.NotContain("背景工作", "沒有背景工作被停掉");
        var entry = Resume(h).Conversations.Should().ContainSingle().Subject;
        entry.Id.Should().Be(id);
        entry.Mode.Should().Be(ResumeMode.Continue);
        entry.BackgroundWorkStopped.Should().BeFalse();
        entry.PendingRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task 代理自己開的一輪停下來等使用者_還有別的背景工作在跑_照舊擋著更新()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = OwnTurnAsking(h, ownTurnOnly: false);

        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeTrue("重啟會停掉那個背景工作");
        h.OnUi(() => h.Hub.BackgroundWorkBlockers())!.Should().ContainSingle().Which.Value<string>("conv").Should().Be(id);
    }

    [Fact]
    public async Task 代理自己開的一輪還在做事而放不開_照舊等它做完()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (_, s) = WaitingBackground(h, detachable: false);
        s.IsRunning = true;
        s.BackgroundIsOwnTurnOnly = true;
        h.Raise(s, new AgentIdleTurnStartedEvent(AfterBackgroundTask: true));

        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeTrue("沒有在等使用者：很快就會做完");
    }

    [Fact]
    public async Task 放得開的等背景工作的對話_不擋更新_排空時放開程序_不等也不停_resume列出要接回的()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var journal = new FakeJournal();
        h.Ui.Invoke(() => h.Hub.AttachBackgroundJournal(journal));
        var (id, s) = WaitingBackground(h);
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse("放得開：背景工作撐得過更新，不必為它擋住更新");
        Marker(h, id)!.ClosedByApp.Should().BeFalse();

        var preparation = await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5));

        preparation.Ready.Should().BeTrue("不必等背景工作");
        s.Detaches.Should().Be(1);
        s.Restarts.Count.Should().Be(0, "沒有停下它");
        s.Closes.Should().Be(0, "也沒有關掉它");
        h.OnUi(() => h.Hub.DetachedProcessCount).Should().Be(1);
        var attached = Resume(h).Attached.Should().ContainSingle().Subject;
        attached.Id.Should().Be(id);
        attached.State!.Value<string>("Instance").Should().Be("a1", "會話給的狀態原樣寫進去");
        Resume(h).Conversations.Should().BeEmpty("沒有停下待接續的一輪");
        // 接不回去時新版要照這份快照請代理確認：記成 app 停掉的、列著背景工作；之後不被沒有程序時的快照蓋掉
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        var marker = Marker(h, id)!;
        marker.ClosedByApp.Should().BeTrue();
        marker.WaitingBackground.Should().BeTrue();
        marker.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        journal.Of("restart.detach").Should().ContainSingle().Which.Value<string>("conv").Should().Be(id);
        journal.Of("restart.detached").Should().ContainSingle().Which.Value<bool>("ok").Should().BeTrue();
        journal.Of("restart.call").Should().BeEmpty();
    }

    [Fact]
    public async Task 放不開的_照舊等背景工作_擋住更新()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        // 放開失敗的：排空的最後一步試一次，放不開就照原本的規則等背景工作
        var (failId, fail) = WaitingBackground(h, instance: "f1");
        fail.FailDetach = true;

        var prepare = Prepare(h);
        await h.WaitUntilAsync(() => fail.Detaches == 1 && State(h, failId) == "waitingBackground", "試過一次，放不開就照舊等背景工作");

        prepare.IsCompleted.Should().BeFalse();
        fail.HasLiveProcess.Should().BeTrue();
        Marker(h, failId)!.ClosedByApp.Should().BeFalse("沒有放開：快照改回平常的等背景工作");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeTrue("這次排空放不開：照舊為它的背景工作擋住更新");
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        await Task.Delay(60);
        fail.Detaches.Should().Be(1, "不再試");
        h.OnUi(() => h.Hub.DetachedProcessCount).Should().Be(0);
        Resume(h).Attached.Should().BeEmpty();
        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("測試"));
        (await prepare.WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeFalse();

        // 直接開的程序：根本不試
        fail.HasLiveBackgroundWork = false;
        fail.LiveBackgroundTools = [];
        h.Raise(fail, new AgentBackgroundWorkEvent(0, []));
        var (directId, direct) = WaitingBackground(h, detachable: false, instance: "d1");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeTrue("直接開的程序留不住：照舊等背景工作");
        var second = Prepare(h);
        await h.Ui.DrainAsync();
        await Task.Delay(60);
        second.IsCompleted.Should().BeFalse();
        direct.Detaches.Should().Be(0);
        State(h, directId).Should().Be("waitingBackground");
        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("測試"));
    }

    [Fact]
    public async Task 新版啟動_接回程序_背景工作沒有中斷_不送接續訊息_之後照常等背景工作()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = WaitingBackground(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        var file = Resume(h);
        var sentBefore = SentTexts(h).Count;

        var host = await RestartWithResumeAsync(h, file);
        Marker(h, id)!.ClosedByApp.Should().BeTrue("結束時沒有被沒有程序的快照蓋掉");
        Marker(h, id)!.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => host.DiscardUnclaimedCalls == 1, "接回都有結果之後清掉主機上沒人認領的程序");

        var resumed = h.Sessions[^1];
        var attach = resumed.Attaches.All.Should().ContainSingle().Subject;
        attach.State.Value<string>("Instance").Should().Be("a1");
        attach.Settings.ProcessHost.Should().BeSameAs(host, "接回的程序是主機的：設定帶著主機");
        resumed.HasLiveProcess.Should().BeTrue();
        SentTexts(h).Should().HaveCount(sentBefore, "背景工作沒有中斷：不必請代理確認");
        h.IsRunning(id).Should().BeFalse();
        host.Discarded.Count.Should().Be(0);
        var marker = Marker(h, id)!;
        marker.ClosedByApp.Should().BeFalse("接回了：改回平常的等背景工作");
        marker.WaitingBackground.Should().BeTrue();
        marker.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse("還是放得開");

        // 背景工作跑完，CLI 自己開一輪回報：照常
        resumed.HasLiveBackgroundWork = false;
        resumed.LiveBackgroundTools = [];
        h.Raise(resumed, new AgentBackgroundWorkEvent(0, []));
        h.Raise(resumed, new AgentIdleTurnStartedEvent(AfterBackgroundTask: true));
        h.IsRunning(id).Should().BeTrue();
        h.CompleteTurn(resumed);
        RunningTurnStore.TryLoad(h.Store.GetConversationDirectory(id)).Record.Should().BeNull("這一輪結束、沒有背景工作了");

        // 網頁重新載入：不再接回、不再清
        h.Command(h.Main, "ready");
        await h.Ui.DrainAsync();
        resumed.Attaches.Count.Should().Be(1);
        host.DiscardUnclaimedCalls.Should().Be(1);
    }

    [Fact]
    public async Task 新版接回之後_背景子代理做完_結論寫回換版之前的卡片()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, s) = h.StartConversation(h.Main, h.Claude, "找出所有呼叫點");
        h.ProcessStarted(s, "a1", ClaudeCli);
        s.SucceedRestarts("a");
        s.Detachable = true;
        h.Raise(s, new AgentToolStartedEvent("toolu_A", "子代理", "agent", "找呼叫點", "{}"));
        h.Raise(s, new AgentToolCompletedEvent("toolu_A", AgentItemStatus.Done, ClaudeSubagentReportRules.LaunchedText, [], AwaitingReport: true));
        s.HasLiveBackgroundWork = true;
        s.LiveBackgroundTools = [DevServer];
        h.Raise(s, new AgentBackgroundWorkEvent(1, [DevServer]));
        h.Raise(s, new AgentSafePointChangedEvent(false, false, HasLiveBackgroundWork: true));
        h.CompleteTurn(s);
        s.IsRunning = false;
        var card = h.Items(id).Single(i => i.Kind == AgentItemKind.Tool).Id;
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        // 同真的檔：寫出去再讀回來
        var file = JsonConvert.DeserializeObject<AppResumeFile>(JsonConvert.SerializeObject(Resume(h), JsonFile.Settings), JsonFile.Settings)!;
        file.Attached!.Single().Subagents.Should().Equal(new Dictionary<string, string> { ["toolu_A"] = card });

        var host = await RestartWithResumeAsync(h, file);
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => host.DiscardUnclaimedCalls == 1, "接回有了結果");
        h.Raise(h.Sessions[^1], new AgentSubagentReportEvent("toolu_A", AgentItemStatus.Done, "三處", Again: false));

        var item = h.Items(id).Single(i => i.Id == card);
        item.Output.Should().Be("三處");
        item.Status.Should().Be(AgentItemStatus.Done);
    }

    [Fact]
    public async Task 新版啟動_接不回去_結束留在主機的程序_照running請代理確認背景工作()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = WaitingBackground(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        var file = Resume(h);
        var sentBefore = SentTexts(h).Count;

        var host = await RestartWithResumeAsync(h, file, s => s.FailAttach = true);
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => SentTexts(h).Count == sentBefore + 1, "接不回去：照上次結束時停掉了背景工作接續");

        var text = SentTexts(h).Last();
        text.Should().StartWith("（系統通知：Clode Myriagent 上次結束時停掉了 Claude Code 還在跑的背景工作");
        text.Should().Contain("正在等背景工作〈執行指令：npm run dev〉回報");
        h.IsRunning(id).Should().BeTrue();
        await h.WaitUntilAsync(() => host.Discarded.Count == 1, "留在主機的那個程序沒有人要了");
        host.Discarded.All.Single().Should().Be(new AgentProcessDetachState(7, 4242, 10, 0, "a1", 0));
        await h.WaitUntilAsync(() => host.DiscardUnclaimedCalls == 1, "最後清掉沒人認領的");
    }

    [Fact]
    public async Task 接回途中的送出_先排隊_接回之後用接回的程序送()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = WaitingBackground(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        var file = Resume(h);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await RestartWithResumeAsync(h, file, s => s.AttachGate = gate);
        h.Command(h.Main, "ready");
        await h.Ui.DrainAsync();
        var resumed = h.Sessions[^1];
        resumed.Attaches.Count.Should().Be(1);

        h.Send(h.Main, id, "接回途中送出");
        await h.Ui.DrainAsync();
        resumed.Sent.Count.Should().Be(0, "會話這時沒有程序：送出會另開一個，和主機那邊的舊程序搶同一個對話");
        h.Queue(id).Should().Equal("接回途中送出");

        gate.SetResult();
        await h.WaitUntilAsync(() => resumed.Sent.Count == 1, "接回之後照常送出");
        resumed.Sent.All.Single().Input.Text.Should().Be("接回途中送出");
        h.Sessions.Count(s => s.Attaches.Count > 0).Should().Be(1, "沒有另開會話");
        h.Queue(id).Should().BeEmpty();
    }

    [Fact]
    public async Task 放棄這次更新_就地接回_背景工作照跑_不送接續訊息()
    {
        var (h, host) = await NewHarnessAsync();
        using var _h = h;
        var (id, s) = WaitingBackground(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        s.HasLiveProcess.Should().BeFalse();
        var sentBefore = SentTexts(h).Count;

        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("使用者取消"));
        await h.Ui.DrainAsync();

        s.Attaches.All.Should().ContainSingle().Which.State.Value<string>("Instance").Should().Be("a1");
        s.HasLiveProcess.Should().BeTrue();
        s.HasLiveBackgroundWork.Should().BeTrue();
        SentTexts(h).Should().HaveCount(sentBefore, "背景工作沒有中斷");
        h.IsRunning(id).Should().BeFalse();
        h.OnUi(() => h.Hub.DetachedProcessCount).Should().Be(0);
        host.Discarded.Count.Should().Be(0);
        host.DiscardUnclaimedCalls.Should().Be(0, "放棄更新不清主機：只有新的 app 啟動時清");
        var marker = Marker(h, id)!;
        marker.ClosedByApp.Should().BeFalse();
        marker.BackgroundTasks.Should().Equal("執行指令：npm run dev");
        State(h, id).Should().BeNull("沒有排定的換版了");

        // 下一次更新照樣放得開
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        s.Detaches.Should().Be(2);
    }

    [Fact]
    public async Task 放棄這次更新_就地接不回去_請代理確認被停掉的背景工作()
    {
        var (h, host) = await NewHarnessAsync();
        using var _h = h;
        var (id, s) = WaitingBackground(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        s.FailAttach = true;
        var sentBefore = SentTexts(h).Count;

        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("使用者取消"));
        await h.WaitUntilAsync(() => SentTexts(h).Count == sentBefore + 1, "接不回去：就地請代理確認背景工作");

        var text = SentTexts(h).Last();
        text.Should().StartWith("（系統通知：Clode Myriagent 為了套用自身的更新而停下了 Claude Code，現在重新啟動了它");
        text.Should().Contain("正在等背景工作〈執行指令：npm run dev〉回報");
        h.IsRunning(id).Should().BeTrue();
        await h.WaitUntilAsync(() => host.Discarded.Count == 1, "留在主機的那個程序結束掉");
    }

    [Fact]
    public async Task 放開途中放棄更新_放開有結果後馬上接回()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, s) = WaitingBackground(h);
        s.DetachGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var prepare = Prepare(h);
        await h.Ui.DrainAsync();
        prepare.IsCompleted.Should().BeFalse("還在放開");
        h.Ui.Invoke(() => h.Hub.AbortAppUpdate("使用者取消"));
        await h.Ui.DrainAsync();
        s.Attaches.Count.Should().Be(0);

        s.DetachGate.SetResult();
        await h.WaitUntilAsync(() => s.Attaches.Count == 1, "放開有了結果、更新已經放棄：馬上接回");
        await h.Ui.DrainAsync();
        s.HasLiveProcess.Should().BeTrue();
        h.OnUi(() => h.Hub.DetachedProcessCount).Should().Be(0);
        Marker(h, id)!.ClosedByApp.Should().BeFalse();
        SentTexts(h).Should().ContainSingle("只有一開始那一則：沒有送接續訊息");
    }

    /// <summary>一個回覆完、背景指令（npm test，工具卡 bg1）還在跑的 Codex 對話</summary>
    private static (string Id, FakeSession Session) CodexWaitingBackground(HubHarness h)
    {
        var tool = new AgentBackgroundTool("執行指令", "bash", "npm test", "npm test", StopId: "bg1");
        var (id, s) = h.StartConversation(h.Main, h.Codex, "跑測試");
        h.ProcessStarted(s, "c1", CliIdentities.Codex("0.160.1", fileId: 1));
        s.SucceedRestarts("c");
        s.Detachable = true;
        h.Raise(s, new AgentToolStartedEvent("bg1", "執行指令", "bash", "npm test", "npm test"));
        s.HasLiveBackgroundWork = true;
        s.LiveBackgroundTools = [tool];
        s.LiveBackgroundToolIds = ["bg1"];
        h.Raise(s, new AgentBackgroundWorkEvent(1, [tool], ["bg1"]));
        h.Raise(s, new AgentSafePointChangedEvent(false, false, HasLiveBackgroundWork: true));
        h.CompleteTurn(s);
        s.IsRunning = false;
        return (id, s);
    }

    private static AgentChatItem Card(HubHarness h, string id) => h.Items(id).Single(i => i.Kind == AgentItemKind.Tool && i.Title == "npm test");

    [Fact]
    public async Task Codex的背景指令_卡片跨版留在執行中_放開期間跑完的結果補進卡片_請代理接著處理()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = CodexWaitingBackground(h);
        Card(h, id).Status.Should().Be(AgentItemStatus.Running, "背景指令的卡片留在執行中");
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        var file = Resume(h);
        var cardId = Card(h, id).Id;
        file.Attached.Should().ContainSingle().Which.Cards.Should().Equal(new Dictionary<string, string> { ["bg1"] = cardId });
        var sentBefore = SentTexts(h).Count;

        // 新版接上時，放開期間跑完的 item/completed 馬上補送進來
        var host = await RestartWithResumeAsync(h, file, s => s.AfterAttach = attached =>
        {
            attached.HasLiveBackgroundWork = false;
            attached.LiveBackgroundTools = [];
            attached.Raise(new AgentToolCompletedEvent("bg1", AgentItemStatus.Done, "all passed", Array.Empty<string>()));
            attached.Raise(new AgentBackgroundWorkEvent(0, [], []));
            attached.Raise(new AgentBackgroundCommandFinishedEvent("bg1", "npm test", AgentItemStatus.Done, 0, TimeSpan.FromSeconds(4)));
        });
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => SentTexts(h).Count == sentBefore + 1, "背景指令跑完：請代理接著處理");

        var card = Card(h, id);
        card.Id.Should().Be(cardId);
        card.Status.Should().Be(AgentItemStatus.Done, "不是「被中斷、結果未知」：結果寫進了原本那張卡");
        card.Output.Should().Be("all passed");
        SentTexts(h).Last().Should().Contain("npm test");
        h.Sessions[^1].Attaches.Count.Should().Be(1);
        host.Discarded.Count.Should().Be(0);
    }

    [Fact]
    public async Task Codex的背景指令_接回後還在跑_卡片是執行中_接不回去的照舊算被中斷()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var (id, _) = CodexWaitingBackground(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        var file = Resume(h);

        var host = await RestartWithResumeAsync(h, file);
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => host.DiscardUnclaimedCalls == 1, "接回有了結果");
        Card(h, id).Status.Should().Be(AgentItemStatus.Running, "背景指令還在跑");
        var resumed = h.Sessions[^1];

        // 之後跑完：照常結束那張卡
        resumed.HasLiveBackgroundWork = false;
        resumed.LiveBackgroundTools = [];
        h.Raise(resumed, new AgentToolCompletedEvent("bg1", AgentItemStatus.Failed, "1 failed", Array.Empty<string>()));
        h.Raise(resumed, new AgentBackgroundWorkEvent(0, [], []));
        Card(h, id).Status.Should().Be(AgentItemStatus.Failed);
        RunningTurnStore.TryLoad(h.Store.GetConversationDirectory(id)).Record.Should().BeNull("背景指令都結束了：不留等背景工作的標記");

        // 另一個對話：接不回去
        var (lostId, _) = CodexWaitingBackground(h);
        (await Prepare(h).WaitAsync(TimeSpan.FromSeconds(5))).Ready.Should().BeTrue();
        var second = Resume(h);
        second.Attached.Select(a => a.Id).Should().Equal(lostId);
        await RestartWithResumeAsync(h, second, s => s.FailAttach = true);
        var sentBefore = SentTexts(h).Count;
        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => SentTexts(h).Count == sentBefore + 1, "接不回去：請代理確認背景工作");
        Card(h, lostId).Status.Should().Be(AgentItemStatus.Cancelled, "那個指令跟著程序沒了");
    }

    [Fact]
    public async Task 沒有要接回的_新的app啟動時清掉主機上沒人認領的程序_只做一次()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var host = await RestartWithResumeAsync(h, file: null);

        h.Command(h.Main, "ready");
        await h.WaitUntilAsync(() => host.DiscardUnclaimedCalls == 1, "一般啟動：上一個 app 留下的主機手上的程序都沒人要");
        h.Command(h.Main, "ready");
        await h.Ui.DrainAsync();
        await Task.Delay(100);
        host.DiscardUnclaimedCalls.Should().Be(1);
    }

    [Fact]
    public async Task resume列的對話不在了_那個程序結束掉()
    {
        var (h, _) = await NewHarnessAsync();
        using var _h = h;
        var file = new AppResumeFile
        {
            Token = "tok", From = "0.2.1-aaaaaa1", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Attached =
            {
                new ResumeAttached
                {
                    Id = "gone",
                    State = new JObject { ["Process"] = JObject.FromObject(new AgentProcessDetachState(3, 99, 0, 0, "x1", 0)) },
                },
                new ResumeAttached { Id = "broken", State = null },
            },
        };
        var host = await RestartWithResumeAsync(h, file);

        h.Command(h.Main, "ready");

        await h.WaitUntilAsync(() => host.Discarded.Count == 1 && host.DiscardUnclaimedCalls == 1, "對話已刪除：留在主機的程序沒有人要");
        host.Discarded.All.Single().ProcessId.Should().Be(99);
    }
}
