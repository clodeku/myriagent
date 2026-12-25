using System.Text;
using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Cli;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 留守的程序（AgentHub.Carried.cs；2026-12-06 使用者要求：換帳戶、換模型時原本的工作連背景工作都要繼續，不要被「還有背景工作在跑」擋住）：
/// 換帳戶時舊程序還有背景工作就不關、留著跑完，結果交給新帳戶的代理；它自己開的一輪馬上停下，要求核准一律回掉；
/// 留守的背景工作照樣算這個對話的背景工作（標頭、清單、running.json、app 與 CLI 的更新），可以看詳細、可以停止
/// </summary>
public class AgentHubCarriedSessionTests
{
    private static readonly AgentBackgroundTool Scan = new("執行指令", "bash", "dotnet test 擷取第一批", null, TaskId: "b1", StopId: "b1");
    private static readonly AgentBackgroundTool Dev = new("執行指令", "bash", "npm run dev", null, TaskId: "b2", StopId: "b2");
    private static readonly AgentBackgroundTool Sub = new("子代理", "agent", "整理競業清單", null, StopId: "a1");

    private const string ResultsHead = "（系統通知，不是使用者送的訊息：換帳戶之前由原本的代理在背景開始的工作結束了。";

    private static HubHarness Create(int retireMs = 20)
    {
        var h = new HubHarness();
        h.Ui.Invoke(() => h.Hub.CarriedRetireDelay = TimeSpan.FromMilliseconds(retireMs));
        return h;
    }

    private static AgentAccount Grok(HubHarness h, string id, string label)
        => new() { Id = id, Provider = AgentProvider.Grok, Label = label, Color = "#9CA3AF", ConfigDirectory = h.Temp.Combine("accounts", id, "grok") };

    private static void SeedMore(HubHarness h, params AgentAccount[] more)
        => h.Ui.Invoke(() => h.Accounts.Seed(new[] { h.Claude, h.Claude2, h.Codex }.Concat(more).ToArray(), AccountStatus.Ready));

    /// <summary>會話回報目前的背景工作（同真的會話：HasLiveBackgroundWork、LiveBackgroundTools 跟著）</summary>
    private static void SetBackground(HubHarness h, FakeSession s, IReadOnlyList<AgentBackgroundTool> tools, IReadOnlyList<string>? toolIds = null)
    {
        s.HasLiveBackgroundWork = tools.Count > 0;
        s.LiveBackgroundTools = tools;
        h.Raise(s, new AgentBackgroundWorkEvent(tools.Count, tools, toolIds));
    }

    /// <summary>開對話、開背景工作、這一輪結束：閒置、背景工作還在跑</summary>
    private static (string Id, FakeSession Session) IdleWithBackground(HubHarness h, AgentAccount account, params AgentBackgroundTool[] tools)
    {
        var (id, s) = h.StartConversation(h.Main, account, "擷取競業資料");
        SetBackground(h, s, tools.Length > 0 ? tools : [Scan]);
        h.CompleteTurn(s);
        return (id, s);
    }

    private static void Switch(HubHarness h, string id, AgentAccount to) => h.Command(h.Main, "setAccount", new { conversationId = id, accountId = to.Id });

    private static void Maintain(HubHarness h) => h.Ui.Invoke(() => h.Hub.RunMaintenance());

    /// <summary>Claude 的背景工作結束：先來結束通知（帶摘要與輸出檔），清單接著才更新</summary>
    private static void ClaudeTaskEnded(HubHarness h, FakeSession s, AgentBackgroundTool tool, IReadOnlyList<AgentBackgroundTool> left, string status = "completed",
        string? summary = null, string? outputFile = null, bool report = false)
    {
        h.Raise(s, new AgentTaskLifecycleEvent(tool.StopId!, Ended: true, report ? "local_agent" : "local_bash", null, "tu-" + tool.StopId, Backgrounded: true, status,
            summary ?? $"Background command \"{tool.Title}\" {status}", outputFile, report));
        SetBackground(h, s, left);
    }

    private static string MarkerPath(HubHarness h, string id) => RunningTurnStore.PathFor(h.Store.GetConversationDirectory(id));

    private static RunningTurnRecord? Marker(HubHarness h, string id) => RunningTurnStore.TryLoad(h.Store.GetConversationDirectory(id)).Record;

    // ───────────────────────────── 開始留守 ─────────────────────────────

    [Fact]
    public async Task 閒置時有背景工作_換帳戶_直接換不必問_舊程序留著_標頭與清單照樣算背景工作()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude, Scan, Sub);
        var mark = h.Main.Mark();

        Switch(h, id, h.Claude2);

        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id, "不必等背景工作結束");
        h.Conversation(id)!.DeferredAccount.Should().BeNull();
        s1.Disposed.Should().BeFalse("背景工作跟著程序：留著跑完");
        s1.Interrupts.Should().Be(0);
        s1.StopRequests.Count.Should().Be(0, "沒有停掉任何背景工作");
        h.Sessions.Should().ContainSingle("只換帳戶，還沒有送東西給新帳戶");
        h.IsRunning(id).Should().BeFalse();
        var notice = h.Items(id)[^1];
        notice.Text.Should().Be(CarriedWorkRules.SwitchedNotice("Claude 主帳戶", "Claude 副帳戶", 2));
        notice.NoticeKind.Should().Be(AgentNoticeKind.AccountSwitch);
        s1.WatchedChanges.All.Should().NotBeEmpty().And.HaveElementAt(s1.WatchedChanges.Count - 1, false, "沒有人在看舊程序的串流");

        var conversation = h.Main.Messages("conversation", mark, id).Last();
        var header = (JObject)conversation["header"]!;
        header.Value<string>("accountId").Should().Be(h.Claude2.Id);
        var background = (JObject)header["background"]!;
        background.Value<int>("count").Should().Be(2);
        background.Value<int>("carriedCount").Should().Be(2);
        background["tasks"]!.Select(t => t.Value<string>("carried")).Should().Equal("Claude 主帳戶", "Claude 主帳戶");
        header["switchStopsBackground"]!.Type.Should().Be(JTokenType.Null, "再換一次也不會停掉它們（已經不在目前的程序裡）");
        var list = await h.Main.WaitForAsync("conversations", m => m["items"]!.Any(c => c.Value<string>("id") == id && c.Value<bool?>("background") == true), since: mark);
        list.Should().NotBeNull("清單照樣標「等背景工作回報」");
    }

    [Fact]
    public void 換帳戶後_留守的程序裡的子代理做完了_結論寫回它的卡片_新程序說沒做完的不算()
    {
        using var h = Create();
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "整理競業清單");
        h.Raise(s1, new AgentToolStartedEvent("toolu_A", "子代理", "agent", "整理競業清單", "{}"));
        h.Raise(s1, new AgentToolCompletedEvent("toolu_A", AgentItemStatus.Done, ClaudeSubagentReportRules.LaunchedText, [], AwaitingReport: true));
        SetBackground(h, s1, [Sub]);
        h.CompleteTurn(s1);
        Switch(h, id, h.Claude2);
        s1.Disposed.Should().BeFalse();
        AgentChatItem Card() => h.Items(id).Single(i => i.Kind == AgentItemKind.Tool);

        // 新帳戶帶著完整的紀錄開程序：CLI 一開始就說那個子代理「上一個程序結束時還沒做完」——其實還在留守的程序裡跑
        h.Send(h.Main, id, "先做別的");
        h.Raise(h.Sessions[^1], new AgentSubagentReportEvent("toolu_A", AgentItemStatus.Cancelled, "沒做完", Again: false, Unfinished: true));
        Card().Output.Should().Be(ClaudeSubagentReportRules.LaunchedText);

        h.Raise(s1, new AgentSubagentReportEvent("toolu_A", AgentItemStatus.Done, "共 12 家", Again: false));
        Card().Output.Should().Be("共 12 家");
        Card().Status.Should().Be(AgentItemStatus.Done);
    }

    [Fact]
    public async Task 換帳戶之前_標頭不帶switchStopsBackground_留不住時才帶()
    {
        using var h = Create();
        var (id, _) = IdleWithBackground(h, h.Claude);
        var header = await h.Main.WaitForAsync("header", m => m["header"]?["background"] is JObject, conversationId: id);
        header["header"]!["switchStopsBackground"]!.Type.Should().Be(JTokenType.Null, "留得住：網頁不必問「現在換還是等背景工作結束」");

        var mark = h.Main.Mark();
        h.Ui.Invoke(() =>
        {
            h.Hub.CarryOnAccountSwitch = false;
            h.Hub.HandleCommand(h.Main, HubHarness.MakeCommand("open", new { conversationId = id, paneId = "p1" }), null);
        });
        var reopened = h.Main.Messages("conversation", mark, id).Last();
        reopened["header"]!.Value<bool>("switchStopsBackground").Should().BeTrue("留不住：換帳戶會停掉背景工作，網頁先問");
    }

    [Fact]
    public void 明確選了背景工作結束後再換_照舊等_不留守()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);

        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id, when = AccountSwitchRules.WhenTurnEnd });

        h.Conversation(id)!.AccountId.Should().Be(h.Claude.Id);
        h.Conversation(id)!.DeferredAccount!.AccountId.Should().Be(h.Claude2.Id);
        s1.Disposed.Should().BeFalse();
    }

    [Fact]
    public void 這一輪結束後再換_結束時還有背景工作_直接換_舊程序留著()
    {
        using var h = Create();
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "擷取競業資料");
        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id, when = AccountSwitchRules.WhenTurnEnd });
        SetBackground(h, s1, [Scan]);

        h.CompleteTurn(s1);

        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id, "以前要等背景工作都結束、代理處理完結果才換");
        h.Conversation(id)!.DeferredAccount.Should().BeNull();
        s1.Disposed.Should().BeFalse();
        h.Items(id)[^1].Text.Should().Be(CarriedWorkRules.SwitchedNotice("Claude 主帳戶", "Claude 副帳戶", 1));
    }

    [Fact]
    public void 執行中立即換_停下後換過去_背景工作留著_接續訊息說明它們還在跑()
    {
        using var h = Create();
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "擷取競業資料");
        SetBackground(h, s1, [Scan]);

        Switch(h, id, h.Claude2);
        s1.Interrupts.Should().Be(1, "先停下這一輪");
        h.CompleteTurn(s1, AgentTurnOutcome.Interrupted);

        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id);
        s1.Disposed.Should().BeFalse("背景工作留在舊程序跑完");
        var sent = h.Sessions[1].Sent.All.Should().ContainSingle().Subject;
        sent.Settings.AccountKey.Should().StartWith(h.Claude2.Id + "|");
        sent.Input.Text.Should().Contain("（系統通知：使用者在這一輪執行中把帳戶換成另一個 Claude Code 帳戶");
        sent.Input.Text.Should().NotContain("已隨舊的程序停止", "背景工作沒有停");
        sent.Input.Text.Should().EndWith(CarriedWorkRules.KeptBrief([Scan], 1));
        h.Items(id).Last(i => i.NoticeKind == AgentNoticeKind.AccountSwitch).Text.Should()
            .EndWith(CarriedWorkRules.KeptSentence("Claude 主帳戶", "Claude 副帳戶", 1));
        h.IsRunning(id).Should().BeTrue("接續的一輪在新帳戶執行");
    }

    [Fact]
    public void 額度用完自動換帳戶_背景工作留著_不說它們被停掉()
    {
        using var h = Create();
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "擷取競業資料");
        SetBackground(h, s1, [Scan]);
        h.Raise(s1, new AgentQuotaExhaustedEvent(AgentProvider.Claude, DateTime.Now.AddHours(3)));

        h.CompleteTurn(s1, AgentTurnOutcome.Failed, "usage limit");

        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id);
        s1.Disposed.Should().BeFalse();
        var sent = h.Sessions[1].Sent.All.Should().ContainSingle().Subject;
        sent.Input.Text.Should().NotContain("已隨舊的程序停止").And.EndWith(CarriedWorkRules.KeptBrief([Scan], 1));
        h.Items(id).Last(i => i.NoticeKind == AgentNoticeKind.AccountSwitch).Text.Should()
            .EndWith(CarriedWorkRules.KeptSentence("Claude 主帳戶", "Claude 副帳戶", 1));
    }

    [Fact]
    public void 換過去之後第一則訊息_附上還有背景工作在原本的程序裡跑_只說一次()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude, Scan, Dev);
        Switch(h, id, h.Claude2);

        h.Send(h.Main, id, "先看一下 README");

        s1.Sent.All.Should().ContainSingle("新的訊息不給舊帳戶");
        var s2 = h.Sessions[1];
        var first = s2.Sent.All.Should().ContainSingle().Subject;
        first.Input.Text.Should().StartWith("（系統說明：原本的對話紀錄已無法續接", "附前文節錄");
        first.Input.Text.Should().EndWith("先看一下 README" + CarriedWorkRules.KeptBrief([Scan, Dev], 2));
        h.Items(id).Last(i => i.Kind == AgentItemKind.User).Text.Should().Be("先看一下 README", "畫面上的訊息不含系統說明");

        h.Raise(s2, new AgentSessionStartedEvent("sid-2", null, null));
        h.CompleteTurn(s2);
        h.Send(h.Main, id, "再看 CHANGELOG");
        s2.Sent.All[^1].Input.Text.Should().Be("再看 CHANGELOG", "已經告訴過接手的代理");
    }

    // ───────────────────────────── 結果交給現在的代理 ─────────────────────────────

    [Fact]
    public async Task Claude_背景工作結束_結果隱藏送出給新帳戶_自己開的一輪停下_都結束後關掉舊程序()
    {
        // 清單空了之後還要收到 CLI 自己開的那一輪：收掉舊程序的延遲要比測試執行緒送下一個事件的時間長（機器忙的時候 20 ms 不夠）
        using var h = Create(retireMs: 1500);
        var journal = new FakeJournal();
        h.Ui.Invoke(() =>
        {
            h.Hub.AttachBackgroundJournal(journal);
            h.Hub.CarriedOutputReader = (path, max) => path == @"C:\tmp\tasks\b1.output" ? (Encoding.UTF8.GetBytes("Passed!  - Failed: 0, Passed: 12\r\n"), false) : null;
        });
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);

        ClaudeTaskEnded(h, s1, Scan, [], summary: "Background command \"dotnet test\" completed (exit code 0)", outputFile: @"C:\tmp\tasks\b1.output");
        // CLI 接著自己開一輪要告訴原本的模型：不讓它做
        h.Raise(s1, new AgentIdleTurnStartedEvent(AfterBackgroundTask: true));

        s1.Interrupts.Should().Be(1, "原帳戶的模型不再接手：一開始就停下");
        s1.Sent.All.Should().ContainSingle("結果不給舊帳戶");
        var s2 = h.Sessions[1];
        var sent = s2.Sent.All.Should().ContainSingle().Subject;
        sent.Settings.AccountKey.Should().StartWith(h.Claude2.Id + "|");
        sent.Input.Text.Should().StartWith("（系統說明：原本的對話紀錄已無法續接", "新帳戶的第一則：附前文節錄");
        sent.Input.Text.Should().Contain(ResultsHead);
        sent.Input.Text.Should().Contain("1. 執行指令：dotnet test 擷取第一批——已完成\n   摘要：Background command \"dotnet test\" completed (exit code 0)\n   輸出（尾端）：\n```\nPassed!  - Failed: 0, Passed: 12\n```\n   完整輸出檔：C:\\tmp\\tasks\\b1.output");
        sent.Input.Text.Should().NotContain("還在原本的程序裡執行").And.NotContain("沒有停，還在原本的程序裡執行", "剛結束的不能再說它還在跑");
        h.IsRunning(id).Should().BeTrue("新帳戶的代理接著處理");
        var items = h.Items(id);
        items[^1].Text.Should().Be("背景工作已結束：執行指令：dotnet test 擷取第一批（已完成），代理接著處理。");
        items[^1].NoticeKind.Should().Be(AgentNoticeKind.BackgroundTask);
        items.Count(i => i.Kind == AgentItemKind.User).Should().Be(1, "結果不顯示成使用者訊息");

        await h.WaitUntilAsync(() => s1.Disposed, "背景工作都結束了：關掉舊程序");
        journal.Events("carry.").Should().ContainInOrder("carry.start", "carry.result", "carry.continue", "carry.work", "carry.interrupt", "carry.end");
        journal.Of("carry.end").Single().Value<string>("how").Should().Be("done");
        h.Items(id).Should().NotContain(i => i.Text.Contains("跟著停了"), "正常結束不是被停掉");
    }

    [Fact]
    public void Claude_子代理自己開的背景指令結束_不當成結果_不叫起代理_子代理的回報照樣交給它()
    {
        using var h = Create();
        var journal = new FakeJournal();
        h.Ui.Invoke(() => h.Hub.AttachBackgroundJournal(journal));
        var (id, s1) = IdleWithBackground(h, h.Claude, Sub);
        // 清單的數量含子代理自己開的指令，工具只列得出主對話的
        s1.LiveBackgroundTools = [Sub];
        h.Raise(s1, new AgentBackgroundWorkEvent(2, [Sub], null));
        Switch(h, id, h.Claude2);
        int before = h.Items(id).Count;

        h.Raise(s1, new AgentTaskLifecycleEvent("inner", Ended: true, "local_bash", null, "tu-inner", Backgrounded: true, "completed",
            "Background command \"npm test\" completed (exit code 0)", FromSubagent: true));
        h.Raise(s1, new AgentBackgroundWorkEvent(1, [Sub], null));

        h.Sessions.Should().ContainSingle("結果是子代理在等的，不必叫起主對話的代理");
        h.Items(id).Count.Should().Be(before);
        journal.Of("carry.result").Should().BeEmpty();
        journal.Of("carry.subagentTask").Single().Value<string>("taskId").Should().Be("inner");

        ClaudeTaskEnded(h, s1, Sub, [], summary: "子代理完成：共三家", report: true);
        h.Sessions[1].Sent.All.Should().ContainSingle().Subject.Input.Text.Should().Contain("子代理完成：共三家").And.NotContain("npm test");
    }

    [Fact]
    public async Task Claude_背景子代理的回報_還有別的在跑_結果裡說明_之後的那一個再通知一次()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude, Sub, Dev);
        Switch(h, id, h.Claude2);

        ClaudeTaskEnded(h, s1, Sub, [Dev], summary: "子代理完成：\n共三家，清單在 out/list.md", report: true);

        var s2 = h.Sessions[1];
        var first = s2.Sent.All.Should().ContainSingle().Subject.Input.Text;
        first.Should().Contain("1. 子代理：整理競業清單——已完成\n   它的回報：\n```\n子代理完成：\n共三家，清單在 out/list.md\n```");
        first.Should().Contain("還在原本的程序裡執行：`執行指令：npm run dev`（結束時會再通知你，不必等、不要重新執行）。");
        first.Should().NotContain("沒有停，還在原本的程序裡執行", "還在跑的已經寫在結果裡，不另外再說明一次");
        s1.Disposed.Should().BeFalse("還有一個在跑");

        // 新帳戶這一輪進行中，另一個也結束了：等這一輪結束才交給它
        h.Raise(s2, new AgentSessionStartedEvent("sid-2", null, null));
        ClaudeTaskEnded(h, s1, Dev, [], status: "failed", summary: "Background command \"npm run dev\" failed with exit code 1");
        s2.Sent.All.Should().ContainSingle("這一輪還在執行：先留著");
        h.CompleteTurn(s2);

        var second = s2.Sent.All.Should().HaveCount(2).And.Subject.Last().Input.Text;
        second.Should().StartWith(ResultsHead).And.Contain("1. 執行指令：npm run dev——失敗");
        await h.WaitUntilAsync(() => s1.Disposed, "都結束了：關掉舊程序");
    }

    [Fact]
    public async Task Codex_背景指令結束_結束碼與輸出交給新帳戶_卡片照常結束()
    {
        using var h = Create(retireMs: 200);
        var (id, s1) = h.StartConversation(h.Main, h.Codex, "跑整合測試");
        h.Raise(s1, new AgentToolStartedEvent("call-1", "執行指令", "bash", "npm run e2e", "npm run e2e"));
        var e2e = new AgentBackgroundTool("執行指令", "bash", "npm run e2e", null, StopId: "call-1");
        SetBackground(h, s1, [e2e], ["call-1"]);
        h.CompleteTurn(s1);
        h.Items(id).Single(i => i.Kind == AgentItemKind.Tool).Status.Should().Be(AgentItemStatus.Running, "背景指令的卡片留在執行中");

        Switch(h, id, h.Claude2);
        s1.Disposed.Should().BeFalse();

        // Codex 的順序：工具卡結束（帶輸出）→ 清單 → 結束事件
        h.Ui.Invoke(() =>
        {
            s1.HasLiveBackgroundWork = false;
            s1.LiveBackgroundTools = [];
            s1.Raise(new AgentToolCompletedEvent("call-1", AgentItemStatus.Failed, "2 passed\n1 failed: login.spec.ts", []));
            s1.Raise(new AgentBackgroundWorkEvent(0, []));
            s1.Raise(new AgentBackgroundCommandFinishedEvent("call-1", "npm run e2e", AgentItemStatus.Failed, 1, TimeSpan.FromSeconds(95)));
        });

        var card = h.Items(id).Single(i => i.Kind == AgentItemKind.Tool);
        card.Status.Should().Be(AgentItemStatus.Failed);
        card.Output.Should().Contain("1 failed: login.spec.ts");
        var sent = h.Sessions[1].Sent.All.Should().ContainSingle().Subject;
        sent.Settings.AccountKey.Should().StartWith(h.Claude2.Id + "|");
        sent.Input.Text.Should().Contain("1. 執行指令：npm run e2e——失敗");
        sent.Input.Text.Should().Contain("結束碼 1");
        sent.Input.Text.Should().Contain("   輸出（尾端）：\n```\n2 passed\n1 failed: login.spec.ts\n```");
        h.Conversation(id)!.Provider.Should().Be(AgentProvider.Claude, "換到另一家：新的一方開新對話");
        await h.WaitUntilAsync(() => s1.Disposed, "都結束了：關掉舊程序");
    }

    [Fact]
    public async Task Grok_沒有結束事件_清單少了就回報已結束_沒有結果內容()
    {
        using var h = Create();
        var grok1 = Grok(h, "acc-grok1", "Grok 主帳戶");
        SeedMore(h, grok1);
        var task = new AgentBackgroundTool("背景工作", "task", "sleep 30 && make report", null);
        var (id, s1) = IdleWithBackground(h, grok1, task, Dev);
        Switch(h, id, h.Claude);

        SetBackground(h, s1, [Dev]);

        var sent = h.Sessions[1].Sent.All.Should().ContainSingle().Subject.Input.Text;
        sent.Should().Contain("1. 背景工作：sleep 30 && make report——已完成\n   摘要：原本的程序只回報它結束了，沒有附結果；需要結果時請自己確認它產生的檔案或狀態。");
        sent.Should().Contain("還在原本的程序裡執行：`執行指令：npm run dev`");
        s1.Disposed.Should().BeFalse();

        h.Raise(h.Sessions[1], new AgentSessionStartedEvent("sid-2", null, null));
        h.CompleteTurn(h.Sessions[1]);
        SetBackground(h, s1, []);
        h.Sessions[1].Sent.All.Should().HaveCount(2);
        await h.WaitUntilAsync(() => s1.Disposed, "都結束了：關掉舊程序");
    }

    /// <summary>
    /// 自動接續的上限看的是一小時內的次數（BackgroundWorkRules.CanAutoContinue）：留守的結果先留著、說明一次，
    /// 過了這段時間維護時照常交給代理，不必等使用者送訊息
    /// </summary>
    [Fact]
    public void 一小時內自動接續太多次_留守的結果先不交給代理_加提示_過了這段時間維護時交給代理()
    {
        using var h = Create(retireMs: 200);
        var now = new DateTime(2026, 12, 19, 3, 34, 0, DateTimeKind.Utc);
        h.Ui.Invoke(() => h.Hub.BackgroundContinueClock = () => now);
        var (id, s1) = h.StartConversation(h.Main, h.Codex, "跑整合測試");
        h.Raise(s1, new AgentToolStartedEvent("call-1", "執行指令", "bash", "npm run e2e", "npm run e2e"));
        var e2e = new AgentBackgroundTool("執行指令", "bash", "npm run e2e", null, StopId: "call-1");
        SetBackground(h, s1, [e2e], ["call-1"]);
        h.CompleteTurn(s1);
        // 這一小時的次數先用完：別的背景指令一個接一個跑完、每次都自動接續
        for (int i = 0; i < BackgroundWorkRules.MaxAutoContinues; i++)
        {
            h.Raise(s1, new AgentBackgroundCommandFinishedEvent("x" + i, "npm test", AgentItemStatus.Done, 0, null));
            h.IsRunning(id).Should().BeTrue();
            h.CompleteTurn(s1);
        }

        Switch(h, id, h.Claude2);
        s1.Disposed.Should().BeFalse();
        h.Ui.Invoke(() =>
        {
            s1.HasLiveBackgroundWork = false;
            s1.LiveBackgroundTools = [];
            s1.Raise(new AgentToolCompletedEvent("call-1", AgentItemStatus.Done, "3 passed", []));
            s1.Raise(new AgentBackgroundWorkEvent(0, []));
            s1.Raise(new AgentBackgroundCommandFinishedEvent("call-1", "npm run e2e", AgentItemStatus.Done, 0, TimeSpan.FromSeconds(95)));
        });

        h.Sessions.Skip(1).SelectMany(s => s.Sent.All).Should().BeEmpty("一小時內已經自動接續 10 次：這次不自動交給代理");
        h.Items(id)[^1].Text.Should().Contain("代理在 1 小時內已經自動接著處理 10 次").And.EndWith("結果會附在你的下一則訊息交給代理。");
        Maintain(h);
        h.Sessions.Skip(1).SelectMany(s => s.Sent.All).Should().BeEmpty("還在這一小時裡");
        h.Items(id).Count(i => i.Text != null && i.Text.Contains("這次沒有自動接續")).Should().Be(1, "同一批結果只說明一次");

        now = now.AddMinutes(61);
        Maintain(h);
        var sent = h.Sessions.Skip(1).SelectMany(s => s.Sent.All).Should().ContainSingle("過了這段時間：照常交給代理").Subject;
        sent.Settings.AccountKey.Should().StartWith(h.Claude2.Id + "|");
        sent.Input.Text.Should().Contain("1. 執行指令：npm run e2e——已完成");
    }

    [Fact]
    public void 排隊的訊息暫停中_不自動叫代理_加提示_結果附在下一則送出的訊息()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);
        h.Send(h.Main, id, "先看 README");
        var s2 = h.Sessions[1];
        h.Raise(s2, new AgentSessionStartedEvent("sid-2", null, null));
        h.Send(h.Main, id, "排隊的那則");
        h.CompleteTurn(s2, AgentTurnOutcome.Failed, "網路錯誤");
        h.Queue(id).Should().ContainSingle("失敗：排隊的訊息暫停");

        ClaudeTaskEnded(h, s1, Scan, []);

        s2.Sent.All.Should().ContainSingle("排隊暫停中：不自動送");
        h.Items(id)[^1].Text.Should().Be(CarriedWorkRules.NotContinuedNotice([new CarriedResult("執行指令：dotnet test 擷取第一批", CarriedOutcome.Completed)], queuePaused: true));
        Maintain(h);
        h.Items(id).Count(i => i.Text.StartsWith("背景工作已結束：")).Should().Be(1, "同一批結果只說明一次");

        // 使用者按送出繼續：排隊的那則送出，結果附在後面
        h.Send(h.Main, id, "");
        var resumed = s2.Sent.All.Should().HaveCount(2).And.Subject.Last().Input.Text;
        resumed.Should().StartWith("排隊的那則\n\n（系統通知，不是使用者說的：換帳戶之前由原本的代理在背景開始的工作結束了。");
        resumed.Should().Contain("1. 執行指令：dotnet test 擷取第一批——已完成");
        h.Items(id).Should().Contain(i => i.Text == "背景工作已結束：執行指令：dotnet test 擷取第一批（已完成），結果已附在這則訊息交給代理。");
    }

    [Fact]
    public async Task 使用者停掉留守的背景工作_找到它所在的舊程序_不為它叫代理_下一則訊息順便告訴代理()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude, Scan, Dev);
        Switch(h, id, h.Claude2);

        h.Command(h.Main, "taskStop", new { conversationId = id, stopId = "b2" });
        await h.WaitUntilAsync(() => h.Items(id).Any(i => i.NoticeKind == AgentNoticeKind.BackgroundTask), "停止的提示");

        s1.StopRequests.All.Should().Equal("b2");
        ClaudeTaskEnded(h, s1, Dev, [Scan], status: "killed");
        h.Sessions.Should().ContainSingle("使用者自己停的：不必叫代理接著處理");

        h.Send(h.Main, id, "接著做第二批");
        var sent = h.Sessions[1].Sent.All.Should().ContainSingle().Subject.Input.Text;
        sent.Should().Contain("1. 執行指令：npm run dev——已停止（使用者按了停止）");
        sent.Should().Contain("還在原本的程序裡執行：`執行指令：dotnet test 擷取第一批`");

        // 全部停止：連留守的一起
        h.Command(h.Main, "taskStop", new { conversationId = id });
        await h.WaitUntilAsync(() => s1.StopRequests.Count == 2, "全部停止送到舊程序");
        s1.StopRequests.All.Should().Equal("b2", "*");
    }

    [Fact]
    public async Task 留守的背景工作_詳細問的是它所在的舊程序()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);
        s1.TaskOutput = new AgentTaskOutput("第 3 批擷取中", 15, false, null);

        h.Command(h.Main, "taskDetail", new { conversationId = id, key = BackgroundTaskDetailRules.Key(Scan), requestId = "td1" });

        var reply = await h.Main.WaitForAsync("taskDetail", m => m.Value<string>("requestId") == "td1");
        reply.Value<string>("error").Should().BeNull();
        reply.Value<string>("output").Should().Be("第 3 批擷取中");
        reply.Value<string>("carried").Should().Be("Claude 主帳戶");
        s1.TaskOutputRequests.All.Should().Equal("b1");
    }

    // ───────────────────────────── 留守的程序自己的事 ─────────────────────────────

    [Fact]
    public void 留守的程序的回覆與狀態_不畫進對話_用量記在原帳戶()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);
        var items = h.Items(id).Count;
        long before = h.OnUi(() => h.Hub.RenderTokens()["accounts"]![h.Claude.Id]!["today"]!.Value<long>("output"));

        h.Raise(s1, new AgentTextCompletedEvent("blk-1", "背景工作做完了，我接著……"));
        h.Raise(s1, new AgentTokenUsageEvent(new AgentUsage(1000, 50, 0, null), "claude-haiku"));
        h.Raise(s1, new AgentTurnCompletedEvent(AgentTurnOutcome.Interrupted, null, null));

        h.Items(id).Should().HaveCount(items, "舊帳戶的模型說的話不進這個對話");
        h.IsRunning(id).Should().BeFalse();
        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id);
        var tokens = h.OnUi(() => h.Hub.RenderTokens()["accounts"]!);
        tokens[h.Claude.Id]!["today"]!.Value<long>("output").Should().Be(before + 50, "背景的子代理繼續用原帳戶的額度");
        tokens[h.Claude2.Id]!["today"]!.Value<long>("output").Should().Be(0);
    }

    [Fact]
    public void 留守的程序要求核准_自動拒絕並提示_完全自動的對話自動允許_提問一律略過()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);

        h.Raise(s1, new AgentApprovalEvent("req-1", "Bash", "bash", "rm -rf build", null, "t9", CanAllowForSession: false, IsPlan: false));
        h.Raise(s1, new AgentQuestionEvent("q-1", [new AgentQuestion { Id = "q", Text = "要用哪個資料庫？" }], AnswerAsMessage: false));

        s1.Approvals.All.Should().ContainSingle().Which.Should().Be(("req-1", AgentApprovalChoice.Deny, CarriedWorkRules.DeclinedFeedback));
        s1.Declined.All.Should().Equal("q-1");
        var notices = h.Items(id).Where(i => i.Text.StartsWith("原本的程序裡的背景工作要求")).ToList();
        notices.Should().HaveCount(2);
        notices[0].Text.Should().Be(CarriedWorkRules.DeclinedRequestNotice("Bash：rm -rf build"));
        h.Items(id).Should().NotContain(i => i.Kind == AgentItemKind.Approval || i.Kind == AgentItemKind.Question, "不畫成等你回應的卡片");

        // 完全自動的對話：換走之後舊程序的核准照樣自動允許
        var (id2, t1) = h.StartConversation(h.Main, h.Claude, "另一個對話");
        h.Command(h.Main, "setOption", new { conversationId = id2, key = "permission", value = AgentPermissionMode.FullAccess.ToString() });
        SetBackground(h, t1, [Dev]);
        h.CompleteTurn(t1);
        Switch(h, id2, h.Claude2);
        h.Raise(t1, new AgentApprovalEvent("req-2", "Bash", "bash", "npm publish", null, "t10", CanAllowForSession: false, IsPlan: false));
        t1.Approvals.All.Should().ContainSingle().Which.Should().Be(("req-2", AgentApprovalChoice.Allow, null));
    }

    [Fact]
    public void 換帳戶時還在等回應的卡片_是舊程序問的_替它回掉()
    {
        using var h = Create();
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "擷取競業資料");
        SetBackground(h, s1, [Scan]);
        h.Raise(s1, new AgentApprovalEvent("req-1", "Bash", "bash", "git push", null, "t9", CanAllowForSession: false, IsPlan: false));
        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id, when = AccountSwitchRules.WhenTurnEnd });

        h.CompleteTurn(s1);

        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id);
        h.Items(id).Where(i => i.Kind == AgentItemKind.Approval).Should().OnlyContain(i => i.Status != AgentItemStatus.Waiting);
    }

    [Fact]
    public void 舊程序一直自己開新的一輪_清單沒變_超過上限就收掉_背景工作當成被停掉並告訴代理()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);

        for (int i = 0; i < CarriedWorkRules.MaxInterrupts; i++)
            h.Raise(s1, new AgentIdleTurnStartedEvent(AfterBackgroundTask: false));
        s1.Interrupts.Should().Be(CarriedWorkRules.MaxInterrupts);
        s1.Disposed.Should().BeFalse();

        h.Raise(s1, new AgentIdleTurnStartedEvent(AfterBackgroundTask: false));

        s1.Disposed.Should().BeTrue("一直開新的一輪：收掉");
        h.Items(id).Should().Contain(i => i.Text == "原本的程序一直自己開新的一輪，已結束它，背景工作跟著停了：執行指令：dotnet test 擷取第一批。");
        var sent = h.Sessions[1].Sent.All.Should().ContainSingle().Subject.Input.Text;
        sent.Should().Contain("1. 執行指令：dotnet test 擷取第一批——被中斷（原本的程序一直自己開新的一輪，已結束它）\n   結果不明：");
    }

    [Fact]
    public void 舊程序意外結束_背景工作跟著沒了_加提示並告訴代理_維護也會發現()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);

        h.Raise(s1, new AgentProcessExitedEvent(1, "boom", Expected: false));

        s1.Disposed.Should().BeTrue();
        h.Items(id).Should().Contain(i => i.Text == "原本的程序意外結束，背景工作跟著停了：執行指令：dotnet test 擷取第一批。");
        h.Sessions[1].Sent.All.Should().ContainSingle().Which.Input.Text.Should().Contain("——被中斷（原本的程序意外結束）");
        h.IsRunning(id).Should().BeTrue();

        // 沒收到事件的（程序已經不在）：維護時收掉
        var (id2, t1) = IdleWithBackground(h, h.Claude);
        Switch(h, id2, h.Claude2);
        t1.LiveProcess = false;
        Maintain(h);
        t1.Disposed.Should().BeTrue();
        h.Items(id2).Should().Contain(i => i.Text.StartsWith("原本的程序意外結束，背景工作跟著停了"));
    }

    // ───────────────────────────── 對話、帳戶、app 與 CLI ─────────────────────────────

    [Fact]
    public async Task 刪除對話_帳戶被移除_留守的程序一起關掉()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);
        h.Command(h.Main, "delete", new { conversationId = id });
        await h.WaitUntilAsync(() => s1.Disposed, "刪除對話：留守的程序關掉");

        var (id2, t1) = IdleWithBackground(h, h.Claude2);
        Switch(h, id2, h.Codex);
        h.Command(h.Main, "accountRemove", new { accountId = h.Claude2.Id, deleteData = false });
        await h.WaitUntilAsync(() => t1.Disposed, "帳戶被移除：它留守的程序關掉（登入資料要刪了）");
        h.Items(id2).Should().Contain(i => i.Text == "帳戶「Claude 副帳戶」已移除，背景工作跟著停了：執行指令：dotnet test 擷取第一批。");
    }

    [Fact]
    public void 留守中閒置_running_json記著背景工作_app更新照等背景工作的規則擋著_都結束後放行()
    {
        using var h = Create(retireMs: 0);
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Marker(h, id).Should().NotBeNull("等背景工作的快照");

        Switch(h, id, h.Claude2);

        var marker = Marker(h, id);
        marker.Should().NotBeNull("背景工作在留守的程序裡：app 結束一樣會停掉它們，要記著");
        marker!.BackgroundTasks.Should().Equal("執行指令：dotnet test 擷取第一批");
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeTrue("直接開的程序放不開，照放不開的背景工作一直等");

        ClaudeTaskEnded(h, s1, Scan, []);
        h.OnUi(() => h.Hub.BackgroundWorkRunning).Should().BeFalse();
    }

    [Fact]
    public async Task 最多留守三個_滿了照舊等背景工作結束()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        var accounts = new[] { h.Claude2, h.Codex, h.Claude };
        var old = new List<FakeSession> { s1 };
        foreach (var to in accounts)
        {
            Switch(h, id, to);
            h.Conversation(id)!.AccountId.Should().Be(to.Id);
            h.Send(h.Main, id, "接著做");
            var s = h.Sessions[^1];
            h.Raise(s, new AgentSessionStartedEvent("sid-" + h.Sessions.Count, null, null));
            SetBackground(h, s, [Dev]);
            h.CompleteTurn(s);
            old.Add(s);
        }
        old.Take(CarriedWorkRules.MaxCarried).Should().OnlyContain(s => !s.Disposed);
        var mark = h.Main.Mark();

        Switch(h, id, h.Claude2);

        h.Conversation(id)!.AccountId.Should().Be(h.Claude.Id, "已經留了三個：這次不留，照舊等背景工作結束才換");
        h.Conversation(id)!.DeferredAccount!.AccountId.Should().Be(h.Claude2.Id);
        var header = await h.Main.WaitForAsync("header", m => m["header"]?["pendingAccount"] is JObject, since: mark, conversationId: id);
        header["header"]!.Value<bool>("switchStopsBackground").Should().BeTrue();
    }

    [Fact]
    public async Task CLI更新_自動更新不打擾留守的程序_立即套用就收掉並告訴代理()
    {
        using var h = Create();
        var (id, s1) = IdleWithBackground(h, h.Claude);
        Switch(h, id, h.Claude2);
        var participant = h.Cli.UpdateParticipant!;

        var background = await Task.Run(() => participant.PrepareForUpdateAsync(AgentProvider.Claude, CliUpdateUrgency.Background, CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(5));
        background.Ready.Should().BeFalse("留守的程序還在跑背景工作：自動更新先不做");
        s1.Disposed.Should().BeFalse();

        var immediate = await Task.Run(() => participant.PrepareForUpdateAsync(AgentProvider.Claude, CliUpdateUrgency.Immediate, CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(5));
        immediate.Ready.Should().BeTrue();
        await h.Ui.DrainAsync();
        s1.Disposed.Should().BeTrue("CLI 要換檔：舊程序收掉");
        h.Items(id).Should().Contain(i => i.Text == "Claude 的 CLI 要更新，原本的程序已結束，背景工作跟著停了：執行指令：dotnet test 擷取第一批。");
    }
}
