using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;
using Myriagent.Usage;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 只有一個模型的額度用完（AgentHub.ModelLimit.cs，2026-12-22 使用者要求）：有 Fable 額度的帳戶照舊換過去；設定 modelLimitStay 開著就留在同一個帳戶
/// 改用 Opus；沒有帳戶可換時標頭給 modelLimit、按 modelLimitSwitch 才改用；那個帳戶對用別的模型的對話不算用完
/// </summary>
public class AgentHubModelLimitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));
    private static readonly DateTimeOffset Reset = Now.AddDays(2);

    private static readonly AgentModelOption[] Models =
    [
        new("default", "預設", null, []), new("opus", "Opus 5.6", null, []), new("fable", "Fable 5.2", null, []), new("sonnet", "Sonnet 5.6", null, []),
    ];

    private static HubHarness NewHarness()
    {
        var h = new HubHarness();
        h.Hub.AccountSwitchClock = () => Now;
        h.OnUi(() => h.Settings.AutoResumeAfterQuotaReset = false);
        return h;
    }

    /// <summary>用指定模型開始一輪（帳戶回報過模型清單）</summary>
    private static (string Id, FakeSession Session) Start(HubHarness h, AgentAccount account, string model = "fable")
    {
        var (id, s) = h.StartConversation(h.Main, account, "把建置修好");
        h.Raise(s, new AgentModelsEvent(Models));
        h.CompleteTurn(s);
        h.Command(h.Main, "setOption", new { conversationId = id, key = "model", value = model });
        h.Send(h.Main, id, "繼續做");
        return (id, h.Sessions[^1]);
    }

    private static void HitModelLimit(HubHarness h, FakeSession s, string model = "Fable")
    {
        h.Raise(s, new AgentQuotaExhaustedEvent(AgentProvider.Claude, Reset, model));
        h.CompleteTurn(s, AgentTurnOutcome.Failed, "這個帳戶的 Fable 額度已用完");
    }

    /// <summary>其他 Claude 帳戶都沒有額度</summary>
    private static void NoOtherAccount(HubHarness h)
        => h.Ui.Invoke(() => h.Accounts.SeedUsage(h.Claude2.Id, new UsageSnapshot(Now, "api",
            [new UsageWindow(UsageRules.WeeklyKey, "每週", 100, Now.AddDays(3), Locked: true)], null, null, null, false)));

    private static Task<JObject> HeaderAsync(HubHarness h, string id, Func<JObject, bool> match, int since = 0)
        => h.Main.WaitForAsync("header", m => m["header"] is JObject hd && match(hd), since, conversationId: id);

    [Fact]
    public void 別的帳戶還有那個模型的額度_照舊換過去_提示寫是哪個模型()
    {
        using var h = NewHarness();
        var (id, s1) = Start(h, h.Claude);

        HitModelLimit(h, s1);

        h.Conversation(id)!.AccountId.Should().Be(h.Claude2.Id);
        h.Conversation(id)!.Model.Should().Be("fable");
        h.Items(id)[^1].Text.Should().StartWith("「Claude 主帳戶」的 Fable 額度已用完");
        h.Sessions[^1].Sent.All.Should().ContainSingle().Which.Input.Text.Should().Contain("Fable");
    }

    [Fact]
    public async Task 設定留在同一個帳戶_馬上改用Opus接著做_不換帳戶不重開程序()
    {
        using var h = NewHarness();
        h.Command(h.Main, "setting", new { key = "modelLimitStay", value = true });
        h.Settings.StayOnModelLimit.Should().BeTrue();
        var (id, s1) = Start(h, h.Claude);
        int sent = s1.Sent.All.Count;

        HitModelLimit(h, s1);
        await h.WaitUntilAsync(() => s1.Sent.All.Count > sent, "接續訊息送給同一個程序");

        h.Conversation(id)!.AccountId.Should().Be(h.Claude.Id);
        h.Conversation(id)!.Model.Should().Be("opus");
        s1.Disposed.Should().BeFalse();
        s1.ModelChanges.All[^1].Model.Should().Be("opus");
        var input = s1.Sent.All[^1];
        input.Settings.Model.Should().Be("opus");
        input.Input.Text.Should().StartWith("（系統通知：這個帳戶的 Fable 額度剛才用完");
        h.IsRunning(id).Should().BeTrue();
        var notice = h.Items(id)[^1];
        notice.NoticeKind.Should().Be(AgentNoticeKind.AccountSwitch);
        notice.Text.Should().StartWith("「Claude 主帳戶」的 Fable 額度已用完").And.Contain("留在同一個帳戶改用 Opus 5.6");
        h.Items(id).Count(i => i.Kind == AgentItemKind.User).Should().Be(2, "接續訊息不顯示成使用者訊息");
    }

    [Fact]
    public async Task 沒有帳戶可換_標頭給按鈕_按了改用Opus()
    {
        using var h = NewHarness();
        NoOtherAccount(h);
        var (id, s1) = Start(h, h.Claude);
        int mark = h.Main.Mark(), sent = s1.Sent.All.Count;

        HitModelLimit(h, s1);

        var header = await HeaderAsync(h, id, hd => hd["modelLimit"] is JObject, mark);
        var limit = (JObject)header["header"]!["modelLimit"]!;
        limit.Value<string>("model").Should().Be("Fable");
        limit.Value<string>("to").Should().Be("Opus 5.6");
        limit.Value<long>("resetsAt").Should().Be(Reset.ToUnixTimeMilliseconds());
        h.IsRunning(id).Should().BeFalse("沒有開設定就等使用者按");
        h.Items(id)[^1].Text.Should().Contain("「改用 Opus 5.6 繼續」");

        mark = h.Main.Mark();
        h.Command(h.Main, "modelLimitSwitch", new { conversationId = id });
        await h.WaitUntilAsync(() => s1.Sent.All.Count > sent, "按了才接著做");
        s1.Sent.All[^1].Settings.Model.Should().Be("opus");
        h.Conversation(id)!.AccountId.Should().Be(h.Claude.Id);
        await HeaderAsync(h, id, hd => hd["modelLimit"] is not JObject && hd.Value<bool>("running"), mark);

        // 按第二次（畫面還沒收起來時連點）不重送
        int after = s1.Sent.All.Count;
        h.Command(h.Main, "modelLimitSwitch", new { conversationId = id });
        await h.Ui.DrainAsync();
        s1.Sent.All.Count.Should().Be(after);
    }

    [Fact]
    public async Task 換版的途中改用Opus_接續訊息照樣送得出去()
    {
        // 這一輪結束就處理換版（關掉閒置的程序）的話，接著要送的接續訊息會被丟掉、對話停在那裡
        using var h = NewHarness();
        var old = CliIdentities.Claude("2.1.295", fileId: 1);
        await h.SwitchCliAsync(AgentProvider.Claude, null, old);
        h.Command(h.Main, "setting", new { key = "modelLimitStay", value = true });
        var (id, s1) = Start(h, h.Claude);
        h.ProcessStarted(s1, "p1", old);
        h.Raise(s1, new AgentToolStartedEvent("t1", "執行指令", "bash", "dotnet build", "dotnet build"));
        s1.SafePoint = false;
        h.Raise(s1, new AgentSafePointChangedEvent(ToolRunning: true, WaitingForUser: false, HasLiveBackgroundWork: false));
        await h.SwitchCliAsync(AgentProvider.Claude, old, CliIdentities.Claude("2.1.297", fileId: 2));
        s1.SafePoint = null;
        int sent = h.Sessions.Sum(s => s.Sent.Count);

        HitModelLimit(h, s1);

        await h.WaitUntilAsync(() => h.Sessions.Sum(s => s.Sent.Count) > sent, "改用 Opus 接著做");
        h.Sessions.SelectMany(s => s.Sent.All).Last().Settings.Model.Should().Be("opus");
        h.IsRunning(id).Should().BeTrue();
    }

    [Theory]
    [InlineData("send")]
    [InlineData("model")]
    [InlineData("account")]
    public async Task 自己送出_換模型_換帳戶之後按鈕收掉(string how)
    {
        using var h = NewHarness();
        NoOtherAccount(h);
        var (id, s1) = Start(h, h.Claude);
        int mark = h.Main.Mark();
        HitModelLimit(h, s1);
        await HeaderAsync(h, id, hd => hd["modelLimit"] is JObject, mark);

        mark = h.Main.Mark();
        if (how == "send")
            h.Send(h.Main, id, "再試一次");
        else if (how == "model")
            h.Command(h.Main, "setOption", new { conversationId = id, key = "model", value = "sonnet" });
        else
            h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id });

        if (how == "account")
            (await h.Main.WaitForAsync("conversation", null, mark, conversationId: id))["header"]!["modelLimit"].Should().Match<JToken?>(t => t == null || t.Type == JTokenType.Null);
        else
            await HeaderAsync(h, id, hd => hd["modelLimit"] is not JObject, mark);
        int sent = h.Sessions.Sum(s => s.Sent.All.Count);
        h.Command(h.Main, "modelLimitSwitch", new { conversationId = id });
        await h.Ui.DrainAsync();
        h.Sessions.Sum(s => s.Sent.All.Count).Should().Be(sent, "收掉之後送來的指令不做事");
    }

    [Fact]
    public void 用完的只有Fable_用Opus的對話照樣可以換到那個帳戶()
    {
        using var h = NewHarness();
        // 副帳戶的 Fable 用完
        var (_, fable) = Start(h, h.Claude2);
        h.OnUi(() => h.Settings.AutoSwitchAccountOnLimit = false);
        HitModelLimit(h, fable);
        h.OnUi(() => h.Settings.AutoSwitchAccountOnLimit = true);

        // 主帳戶用 Opus 的對話整個帳戶用完：換到副帳戶
        var (opus, s2) = Start(h, h.Claude, "opus");
        h.Raise(s2, new AgentQuotaExhaustedEvent(AgentProvider.Claude, Now.AddHours(3)));
        h.CompleteTurn(s2, AgentTurnOutcome.Failed, "額度用完");
        h.Conversation(opus)!.AccountId.Should().Be(h.Claude2.Id);
    }

    [Fact]
    public void 用完的是Fable_用Fable的對話不會換到那個帳戶()
    {
        using var h = NewHarness();
        var (_, other) = Start(h, h.Claude2);
        h.OnUi(() => h.Settings.AutoSwitchAccountOnLimit = false);
        HitModelLimit(h, other);
        h.OnUi(() => h.Settings.AutoSwitchAccountOnLimit = true);

        var (id, s) = Start(h, h.Claude);
        HitModelLimit(h, s);
        h.Conversation(id)!.AccountId.Should().Be(h.Claude.Id);
        h.Items(id)[^1].Text.Should().StartWith("其他 Claude 帳戶也沒有可用的 Fable 額度");
    }
}
