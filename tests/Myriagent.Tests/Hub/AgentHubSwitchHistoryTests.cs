using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Hub;

/// <summary>
/// Claude 換到另一個 Claude 帳戶時帶著完整的對話紀錄（AgentHub.SwitchHistory.cs；2026-12-22 擁有者決定）：換帳戶當下複製逐字稿，
/// 新帳戶從副本 --fork-session 分支、不附前文節錄；換到別家、沒有逐字稿、副本不見了照舊附節錄
/// </summary>
public class AgentHubSwitchHistoryTests
{
    private const string Lines = "{\"type\":\"user\"}\n{\"type\":\"assistant\"}\n";

    /// <summary>做完一輪的 Claude 對話，逐字稿的最後一行寫到一半（副本截到最後一個換行）</summary>
    private static (string Id, FakeSession Session) Finished(HubHarness h, string text = "查登入的 bug")
    {
        var (id, s) = h.StartConversation(h.Main, h.Claude, text);
        h.Raise(s, new AgentSessionStartedEvent(h.Conversation(id)!.SessionId!, null, null));
        h.Raise(s, new AgentTextCompletedEvent("b1", "找到了：逾時太短"));
        h.Raise(s, new AgentContextUsageEvent(243_000, 1_000_000));
        s.Transcript = h.Temp.WriteFile($"a\\{h.Conversation(id)!.SessionId}.jsonl", Lines + "{\"type\":\"us");
        h.CompleteTurn(s);
        return (id, s);
    }

    private static void Switch(HubHarness h, string id, AgentAccount to) => h.Command(h.Main, "setAccount", new { conversationId = id, accountId = to.Id });

    /// <summary>送出並等第 <paramref name="index"/> 個會話收到這則（副本在背景複製，送出要等它）</summary>
    private static async Task<(FakeSession Session, AgentTurnInput Input, AgentSessionSettings Settings)> SendAsync(HubHarness h, string id, string text, int index)
    {
        h.Send(h.Main, id, text);
        await h.WaitUntilAsync(() => h.Sessions.Count > index && h.Sessions[index].Sent.Count > 0, "由新帳戶的會話送出");
        var sent = h.Sessions[index].Sent.All[0];
        return (h.Sessions[index], sent.Input, sent.Settings);
    }

    [Fact]
    public async Task 閒置時換到另一個Claude帳戶_從逐字稿的副本分支_不附節錄_分支好了刪掉副本()
    {
        using var h = new HubHarness();
        var (id, s1) = Finished(h);
        var oldSid = h.Conversation(id)!.SessionId;

        Switch(h, id, h.Claude2);

        var meta = h.Conversation(id)!;
        meta.AccountId.Should().Be(h.Claude2.Id);
        meta.SessionStarted.Should().BeTrue("CLI 那邊已有前文：從副本分支");
        meta.SessionId.Should().NotBe(oldSid);
        meta.HistoryFromOtherAccount.Should().BeTrue();
        var copy = Path.Combine(h.Store.GetConversationDirectory(id), ConversationForkRules.SourceFolderName, oldSid + ".jsonl");
        meta.ForkSourceTranscript.Should().Be(copy);
        s1.Disposed.Should().BeTrue("舊帳戶的程序關掉");
        var notice = h.Items(id)[^1].Text;
        notice.Should().Be("已從「Claude 主帳戶」改用「Claude 副帳戶」繼續；完整的對話紀錄會一起帶過去，下一則訊息要整份重新讀一次（約 24.3 萬 token）。");

        var (s2, input, settings) = await SendAsync(h, id, "改成 60 秒", 1);

        input.Text.Should().Be("改成 60 秒", "看得到完整的紀錄：不附節錄");
        settings.AccountKey.Should().StartWith(h.Claude2.Id + "|");
        settings.SessionStarted.Should().BeTrue();
        settings.ForkSource.Should().Be(copy);
        settings.HistoryFromOtherAccount.Should().BeTrue("CLI 不能因為工作階段是另一個帳戶的而停下");
        settings.HistoryRecap.Should().Contain("【使用者】查登入的 bug", "CLI 續接失敗時還是有節錄可以用");
        File.ReadAllText(copy).Should().Be(Lines, "截到最後一個換行");

        h.Raise(s2, new AgentSessionStartedEvent(meta.SessionId!, null, null));
        h.Conversation(id)!.ForkSourceTranscript.Should().BeNull("分支好了");
        await h.WaitUntilAsync(() => !File.Exists(copy), "副本刪掉");
        File.Exists(s1.Transcript).Should().BeTrue("舊帳戶的逐字稿不動");
        h.CompleteTurn(s2);
        var saved = h.Store.LoadConversations().Single(c => c.Id == id);
        saved.HistoryFromOtherAccount.Should().BeTrue("之後每次啟動都要帶");
        saved.ForkSourceTranscript.Should().BeNull();
    }

    [Fact]
    public async Task 執行中換帳戶_停下後帶著完整紀錄接著做_接續訊息不說看不到工具結果()
    {
        using var h = new HubHarness();
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "把建置修好");
        h.Raise(s1, new AgentToolStartedEvent("t1", "執行指令", "bash", "dotnet build", "dotnet build"));
        s1.Transcript = h.Temp.WriteFile("a\\run.jsonl", Lines);
        h.Conversation(id)!.SessionStarted = true;

        Switch(h, id, h.Claude2);
        h.CompleteTurn(s1, AgentTurnOutcome.Interrupted);
        await h.WaitUntilAsync(() => h.Sessions.Count == 2 && h.Sessions[1].Sent.Count == 1, "由新帳戶接著做");

        var text = h.Sessions[1].Sent.All[0].Input.Text;
        text.Should().StartWith("（系統通知：使用者在這一輪執行中把帳戶換成另一個 Claude Code 帳戶");
        text.Should().Contain("先前的完整對話紀錄（含工具結果）都在上面。").And.NotContain("節錄").And.NotContain("已經做過的步驟");
        h.Items(id)[^1].Text.Should().Be(AccountSwitchRules.BuildUserSwitchNotice("Claude 主帳戶", "Claude 副帳戶", new SwitchHistory(true, null)))
            .And.EndWith("新帳戶帶著完整的對話紀錄，從中斷處接著做。");
    }

    [Fact]
    public async Task 換到別家代理_照舊附節錄_再換回來也是()
    {
        using var h = new HubHarness();
        var (id, _) = Finished(h);

        Switch(h, id, h.Codex);

        var meta = h.Conversation(id)!;
        meta.SessionStarted.Should().BeFalse();
        meta.ForkSourceTranscript.Should().BeNull();
        h.Items(id)[^1].Text.Should().EndWith("下一則訊息會附上先前對話的節錄，讓代理了解前情。");
        var (_, input, _) = await SendAsync(h, id, "接著做", 1);
        input.Text.Should().StartWith(AgentHubRules.HistoryRecapIntro).And.EndWith("接著做");
    }

    [Fact]
    public async Task 連換兩次還沒送出_沿用同一份副本_換到別家就刪掉()
    {
        using var h = new HubHarness();
        var third = new AgentAccount { Id = "acc-claude3", Provider = AgentProvider.Claude, Label = "第三帳戶", Color = "#111111", ConfigDirectory = h.Temp.Combine("accounts", "c3") };
        h.Ui.Invoke(() => h.Accounts.Seed([h.Claude, h.Claude2, third, h.Codex], AccountStatus.Ready));
        var (id, _) = Finished(h);
        Switch(h, id, h.Claude2);
        var copy = h.Conversation(id)!.ForkSourceTranscript!;
        var firstSid = h.Conversation(id)!.SessionId;

        Switch(h, id, third);

        h.Conversation(id)!.ForkSourceTranscript.Should().Be(copy);
        h.Conversation(id)!.SessionId.Should().NotBe(firstSid);
        await h.WaitUntilAsync(() => File.Exists(copy), "副本複製好");
        File.ReadAllText(copy).Should().Be(Lines);

        Switch(h, id, h.Codex);

        h.Conversation(id)!.ForkSourceTranscript.Should().BeNull();
        h.Conversation(id)!.HistoryFromOtherAccount.Should().BeNull();
        await h.WaitUntilAsync(() => !File.Exists(copy), "用不到的副本刪掉");
    }

    [Fact]
    public async Task 副本不見了_改開新的CLI對話附節錄()
    {
        using var h = new HubHarness();
        var (id, _) = Finished(h);
        Switch(h, id, h.Claude2);
        var copy = h.Conversation(id)!.ForkSourceTranscript!;
        await h.WaitUntilAsync(() => File.Exists(copy), "副本複製好");
        // app 重開過（複製的工作不在記憶體了）、檔案不在
        h.Ui.Invoke(() => h.Hub.ForgetForkSourceCopyForTest(id));
        File.Delete(copy);

        var (_, input, settings) = await SendAsync(h, id, "接著做", 1);

        input.Text.Should().StartWith(AgentHubRules.HistoryRecapIntro).And.EndWith("接著做");
        settings.SessionStarted.Should().BeFalse();
        settings.ForkSource.Should().BeNull();
        settings.HistoryFromOtherAccount.Should().BeFalse();
        h.IsRunning(id).Should().BeTrue();
    }

    [Fact]
    public void 沒有逐字稿_照舊附節錄()
    {
        using var h = new HubHarness();
        var (id, s1) = Finished(h);
        s1.Transcript = h.Temp.Combine("a", "不存在.jsonl");

        Switch(h, id, h.Claude2);

        h.Conversation(id)!.SessionStarted.Should().BeFalse();
        h.Conversation(id)!.ForkSourceTranscript.Should().BeNull();
        h.Items(id)[^1].Text.Should().Contain("節錄");
    }

    [Fact]
    public async Task 換過帳戶還沒送出就清除對話_不載入舊的紀錄()
    {
        using var h = new HubHarness();
        var (id, _) = Finished(h);
        Switch(h, id, h.Claude2);
        var copy = h.Conversation(id)!.ForkSourceTranscript!;

        h.Send(h.Main, id, "/clear");

        h.Sessions.Should().ContainSingle("中樞自己清，不必開程序");
        h.Conversation(id)!.SessionStarted.Should().BeFalse();
        h.Conversation(id)!.ForkSourceTranscript.Should().BeNull();
        h.Items(id)[^1].NoticeKind.Should().Be(AgentNoticeKind.Clear);
        await h.WaitUntilAsync(() => !File.Exists(copy), "副本刪掉");
        var (_, input, _) = await SendAsync(h, id, "新的題目", 1);
        input.Text.Should().Be("新的題目");
    }

    [Fact]
    public async Task 有留守的背景工作_說明CLI的沒跑完通知是誤會()
    {
        using var h = new HubHarness();
        var (id, s1) = h.StartConversation(h.Main, h.Claude, "擷取資料");
        h.Conversation(id)!.SessionStarted = true;
        s1.Transcript = h.Temp.WriteFile("a\\bg.jsonl", Lines);
        s1.HasLiveBackgroundWork = true;
        s1.LiveBackgroundTools = [new AgentBackgroundTool("執行指令", "bash", "dotnet test", null, TaskId: "b1", StopId: "b1")];
        h.Raise(s1, new AgentBackgroundWorkEvent(1, s1.LiveBackgroundTools));
        h.CompleteTurn(s1);

        Switch(h, id, h.Claude2);
        s1.Disposed.Should().BeFalse("留著把背景工作跑完");
        h.Items(id)[^1].Text.Should().EndWith("完整的對話紀錄會一起帶過去。");
        var (_, input, _) = await SendAsync(h, id, "先做別的", 1);

        input.Text.Should().StartWith("先做別的").And.Contain(CarriedWorkRules.ResumeNoticeNote);
    }

    [Fact]
    public void 提示的說法_沒有完整紀錄時和以前一樣()
    {
        default(SwitchHistory).TakesOver().Should().Be("新帳戶會收到先前對話的節錄，");
        default(SwitchHistory).NextMessage().Should().Be("下一則訊息會附上先前對話的節錄，讓代理了解前情。");
        new SwitchHistory(true, 240_000).TakesOver().Should().Be("新帳戶帶著完整的對話紀錄（約 24 萬 token，要重新讀一次），");
        new SwitchHistory(true, 9_999).TakesOver().Should().Be("新帳戶帶著完整的對話紀錄，");
        new SwitchHistory(true, null).NextMessage().Should().Be("完整的對話紀錄會一起帶過去。");
        var text = AccountSwitchRules.BuildContinuation(AgentProvider.Claude, ["執行指令：npm test"], backgroundWorkStopped: true, fullHistory: true);
        text.Should().Contain("完整對話紀錄").And.NotContain("〈執行指令：npm test〉").And.Contain("原本還在跑的背景工作已隨舊的程序停止");
        CarriedWorkRules.KeptBrief([], 1).Should().NotContain(CarriedWorkRules.ResumeNoticeNote);
    }
}
