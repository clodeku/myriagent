using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Remote;
using Myriagent.Sync;
using Myriagent.Tests.Protocol.Remote;
using Myriagent.Tests.TestSupport;
using Myriagent.Update;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 臨時對話（AgentHub.QuickChat.cs；web-protocol 的 quickChat、quickChatEnd、quickChatHistory、quickChatDelete、speakItem）：開的是臨時的草稿
/// （標頭 ephemeral、標題「臨時對話」、不改新對話預設的帳戶），送出後不列在清單、localOnly；朗讀交給宿主念。
/// 2026-12-20 起留最近 10 則：關掉面板只是放開（草稿才丟掉），歷史清單列出留著的、可以開回面板接著問、刪掉一則或全部；
/// 超過的在新的一則建立、關掉面板、啟動時刪掉（不進回收區），面板上開著與還在執行的不刪
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubQuickChatTests
{
    private const string Dock = "quick:dock";

    private static readonly DateTime Base = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Local);

    private static JObject Open(HubHarness h, string? accountId = null, FakeView? view = null)
    {
        view ??= h.Main;
        var mark = view.Mark();
        h.Command(view, "quickChat", new { paneId = Dock, accountId });
        var conv = view.Messages("conversation", mark).Single();
        conv.Value<string>("paneId").Should().Be(Dock, "網頁以面板的記號認出要嵌進臨時對話的面板");
        return conv;
    }

    /// <summary>留著的臨時對話（送出過的）：第 <paramref name="minutes"/> 分鐘更新的</summary>
    private static AgentConversation Kept(string title, int minutes) => new()
    {
        AccountId = "acc-claude", Provider = AgentProvider.Claude, Title = title, SessionStarted = true,
        SessionId = Guid.NewGuid().ToString(), Ephemeral = true, SyncPolicy = ConversationSyncPolicies.LocalOnly,
        CreatedAt = Base.AddMinutes(minutes), UpdatedAt = Base.AddMinutes(minutes),
    };

    private static List<AgentConversation> KeptList(int count) => Enumerable.Range(1, count).Select(i => Kept($"第 {i} 則", i)).ToList();

    private static HubHarness Seeded(IEnumerable<AgentConversation> metas) => new(seedStore: store =>
    {
        foreach (var meta in metas)
            store.SaveConversation(meta);
    });

    private static JObject History(HubHarness h, FakeView? view = null)
    {
        view ??= h.Main;
        var mark = view.Mark();
        h.Command(view, "quickChatHistory");
        return view.Messages("quickChatHistory", mark).Single();
    }

    private static List<string> HistoryIds(HubHarness h) => ((JArray)History(h)["items"]!).Select(i => i.Value<string>("id")!).ToList();

    private static async Task<FakeSession> SendFirstAsync(HubHarness h, string id, string text, FakeView? view = null)
    {
        var before = h.Sessions.Count;
        h.Send(view ?? h.Main, id, text);
        await h.WaitUntilAsync(() => h.Sessions.Count == before + 1 && h.Sessions[^1].Sent.All.Count == 1, "送出");
        return h.Sessions[^1];
    }

    [Fact]
    public async Task 開的是臨時草稿_送出後不列在清單_localOnly_不改新對話預設的帳戶()
    {
        using var h = new HubHarness();
        h.Ui.Invoke(() => h.Settings.LastAccountId = h.Claude2.Id);
        var conv = Open(h, h.Claude.Id);
        var id = conv.Value<string>("conversationId")!;
        var header = (JObject)conv["header"]!;
        header.Value<bool>("isDraft").Should().BeTrue();
        header.Value<bool>("ephemeral").Should().BeTrue();
        header.Value<string>("title").Should().Be(QuickChatRules.Title);
        header.Value<string>("accountId").Should().Be(h.Claude.Id);
        h.Ui.Invoke(() => h.Settings.LastAccountId).Should().Be(h.Claude2.Id, "臨時對話不改一般新對話預設的帳戶");

        await SendFirstAsync(h, id, "今天適合穿什麼？");
        var meta = h.Conversation(id)!;
        meta.Ephemeral.Should().BeTrue();
        meta.SyncPolicy.Should().Be(ConversationSyncPolicies.LocalOnly, "桌面開的臨時對話不上伺服器");
        meta.WorkingDirectory.Should().BeNull("用對話自己的工作區，不選資料夾");
        meta.Title.Should().Be("今天適合穿什麼？", "標題取第一則問的話：歷史清單靠它認");
        await h.Ui.DrainAsync();
        var lists = h.Main.Messages("conversations");
        lists.Should().NotBeEmpty();
        ((JArray)lists[^1]["items"]!).Select(i => i.Value<string>("id")).Should().NotContain(id, "臨時對話不列在對話清單");
        var smark = h.Main.Mark();
        h.Command(h.Main, "searchConversations", new { requestId = "s1", query = "適合穿" });
        var found = await h.Main.WaitForAsync("conversationSearch", since: smark, timeoutMs: 5000);
        ((JArray)found["hits"]!).Select(x => x.Value<string>("conversationId")).Should().NotContain(id, "也不在搜尋裡");
    }

    [Fact]
    public async Task 朗讀交給宿主念這則的純文字()
    {
        using var h = new HubHarness();
        var id = Open(h).Value<string>("conversationId")!;
        await SendFirstAsync(h, id, "**粗體**的問題\n```js\nconsole.log(1)\n```\n看 https://example.com");
        var userItem = await h.Main.WaitForAsync("item", m => m["item"]?.Value<string>("kind") == "User", conversationId: id);
        var itemId = userItem["item"]!.Value<string>("id")!;

        h.Command(h.Main, "speakItem", new { conversationId = id, itemId });

        await h.WaitUntilAsync(() => h.Host.Spoken.All.Count == 1, "念出來");
        var spoken = h.Host.Spoken.All[0];
        spoken.Should().Contain("粗體的問題").And.Contain(QuickChatRules.CodeBlockSpoken).And.Contain("連結");
        spoken.Should().NotContain("console.log").And.NotContain("**").And.NotContain("https://");
        h.Host.SpeechStops.Should().Be(1, "先停下正在念的");
    }

    [Fact]
    public async Task 完成與失敗都不念語音通知_回覆由網頁自動朗讀()
    {
        using var h = new HubHarness();
        h.OnUi(() => h.Settings.VoiceNotifications).Should().BeTrue();
        var id = Open(h).Value<string>("conversationId")!;
        var s = await SendFirstAsync(h, id, "今天適合穿什麼？");

        h.Raise(s, new AgentTextCompletedEvent("b1", "今天 18 度，帶件薄外套。"));
        h.CompleteTurn(s);
        h.Host.Spoken.Count.Should().Be(0, "臨時對話的「完成」會和自動朗讀疊在一起");

        h.Send(h.Main, id, "那明天呢？");
        await h.WaitUntilAsync(() => s.Sent.All.Count == 2, "第二則");
        h.CompleteTurn(s, AgentTurnOutcome.Failed, "連線中斷");
        h.Host.Spoken.Count.Should().Be(0, "失敗也不念");
    }

    // ───── 留最近 10 則：關掉面板、歷史、開回、刪除 ─────

    [Fact]
    public async Task 關掉面板_已建立的留在歷史_開回面板接著問()
    {
        using var h = new HubHarness();
        var id = Open(h).Value<string>("conversationId")!;
        var s = await SendFirstAsync(h, id, "台北到高雄高鐵多久？");
        h.Raise(s, new AgentTextCompletedEvent("b1", "最快約一個半小時。"));
        h.CompleteTurn(s);
        var dir = h.Store.GetConversationDirectory(id);

        var mark = h.Main.Mark();
        h.Command(h.Main, "quickChatEnd", new { conversationId = id });

        h.Conversation(id).Should().NotBeNull("關掉面板只是放開，留在歷史裡");
        Directory.Exists(dir).Should().BeTrue();
        h.Main.Messages("conversationClosed", mark).Should().BeEmpty("不是刪掉");
        h.OnUi(() => h.Hub.ViewIdsForTest(id)).Should().BeEmpty("這個視窗不再看它");

        var history = History(h);
        history.Value<int>("keep").Should().Be(QuickChatRules.KeepRecent);
        var row = ((JArray)history["items"]!).Cast<JObject>().Single();
        row.Value<string>("id").Should().Be(id);
        row.Value<string>("title").Should().Be("台北到高雄高鐵多久？");
        row.Value<string>("accountId").Should().Be(h.Claude.Id);
        row.Value<string>("provider").Should().Be("Claude");
        row.Value<bool>("running").Should().BeFalse();
        row.Value<long>("updatedAt").Should().BeGreaterThan(0);

        // 開回面板：是同一個對話（不是草稿），前面的問答都在
        mark = h.Main.Mark();
        h.Command(h.Main, "quickChat", new { paneId = Dock, conversationId = id, accountId = (string?)null });
        var back = h.Main.Messages("conversation", mark).Single();
        back.Value<string>("conversationId").Should().Be(id);
        back.Value<string>("paneId").Should().Be(Dock);
        var header = (JObject)back["header"]!;
        header.Value<bool>("isDraft").Should().BeFalse();
        header.Value<bool>("ephemeral").Should().BeTrue();
        ((JArray)back["items"]!).Select(i => i.Value<string>("kind")).Should().Contain(["User", "Assistant"]);
        h.OnUi(() => h.Hub.ViewIdsForTest(id)).Should().Contain(h.Main.Id);

        // 接著問：同一個對話再多一則
        h.Send(h.Main, id, "那票價呢？");
        await h.WaitUntilAsync(() => h.Sessions.Sum(x => x.Sent.All.Count) == 2, "接著問的那一則送出");
        h.Items(id).Count(i => i.Kind == AgentItemKind.User).Should().Be(2);
    }

    [Fact]
    public void 還沒送出的草稿關掉就丟掉_不進歷史()
    {
        using var h = new HubHarness();
        var id = Open(h).Value<string>("conversationId")!;
        h.Command(h.Main, "quickChatEnd", new { conversationId = id });
        h.Conversation(id).Should().BeNull();
        Directory.Exists(h.Store.GetConversationDirectory(id)).Should().BeFalse("草稿沒有存過檔");
        HistoryIds(h).Should().BeEmpty();
    }

    [Fact]
    public void 歷史清單_新到舊_草稿與一般對話不列()
    {
        var kept = KeptList(3);
        var normal = new AgentConversation { AccountId = "acc-claude", Provider = AgentProvider.Claude, Title = "一般", SessionStarted = true, SessionId = Guid.NewGuid().ToString() };
        using var h = Seeded(kept.Append(normal));
        var draft = Open(h).Value<string>("conversationId")!;

        var ids = HistoryIds(h);

        ids.Should().Equal(kept[2].Id, kept[1].Id, kept[0].Id);
        ids.Should().NotContain(draft, "還沒送出的草稿不算留著的");
    }

    [Fact]
    public async Task 第11則建立時_刪掉最舊的_不進回收區()
    {
        var kept = KeptList(10);
        using var h = Seeded(kept);
        HistoryIds(h).Should().HaveCount(10, "十則都留著");
        var oldest = h.Store.GetConversationDirectory(kept[0].Id);
        Directory.Exists(oldest).Should().BeTrue();

        var id = Open(h).Value<string>("conversationId")!;
        HistoryIds(h).Should().HaveCount(10, "草稿不佔名額");
        await SendFirstAsync(h, id, "第十一個問題");
        await h.Ui.DrainAsync();

        h.Conversation(kept[0].Id).Should().BeNull("超過 10 則：最舊的那一則刪掉");
        await h.WaitUntilAsync(() => !Directory.Exists(oldest), "資料夾刪掉");
        Directory.Exists(Path.Combine(h.Store.RootDirectory, "..", "conversations-trash", kept[0].Id)).Should().BeFalse("不進回收區");
        var ids = HistoryIds(h);
        ids.Should().HaveCount(10);
        ids[0].Should().Be(id, "剛問的在最前面");
        ids.Should().NotContain(kept[0].Id).And.Contain(kept[1].Id);
    }

    [Fact]
    public async Task 面板上開著的與還在執行的_超過也不刪_放開之後才輪到()
    {
        var kept = KeptList(10);
        using var h = Seeded(kept);
        // 主視窗的面板開著最舊的那一則；另一個視窗再問一個新的
        h.Command(h.Main, "quickChat", new { paneId = Dock, conversationId = kept[0].Id });
        var other = h.AddView("win-2");
        var id = Open(h, view: other).Value<string>("conversationId")!;
        var s = await SendFirstAsync(h, id, "另一個視窗問的", other);
        await h.Ui.DrainAsync();

        h.Conversation(kept[0].Id).Should().NotBeNull("面板上開著的不刪");
        h.OnUi(() => h.Store.LoadConversations().Count(m => m.Ephemeral == true)).Should().Be(11);

        // 放開最舊的那一則：這時才刪
        h.Command(h.Main, "quickChatEnd", new { conversationId = kept[0].Id });
        h.Conversation(kept[0].Id).Should().BeNull("放開之後輪到它");

        // 還在執行的那一則放開了也留著（照常做完）
        h.Command(other, "quickChatEnd", new { conversationId = id });
        h.Conversation(id).Should().NotBeNull();
        h.IsRunning(id).Should().BeTrue("關掉面板不停下這一輪");
        h.CompleteTurn(s);
        ((JArray)History(h)["items"]!).Cast<JObject>().First().Value<string>("id").Should().Be(id);
    }

    [Fact]
    public async Task 刪掉歷史裡的一則_全部刪除_連面板上開著的()
    {
        var kept = KeptList(3);
        using var h = Seeded(kept);
        var dirs = kept.Select(m => h.Store.GetConversationDirectory(m.Id)).ToList();

        var mark = h.Main.Mark();
        h.Command(h.Main, "quickChatDelete", new { conversationId = kept[1].Id });

        h.Conversation(kept[1].Id).Should().BeNull();
        var after = h.Main.Messages("quickChatHistory", mark).Single();
        ((JArray)after["items"]!).Select(i => i.Value<string>("id")).Should().Equal(kept[2].Id, kept[0].Id);
        await h.WaitUntilAsync(() => !Directory.Exists(dirs[1]), "資料夾刪掉");
        Directory.Exists(Path.Combine(h.Store.RootDirectory, "..", "conversations-trash", kept[1].Id)).Should().BeFalse("不進回收區");

        // 面板上開著第 3 則：全部刪除時它也刪掉，面板收到 conversationClosed
        h.Command(h.Main, "quickChat", new { paneId = Dock, conversationId = kept[2].Id });
        mark = h.Main.Mark();
        h.Command(h.Main, "quickChatDelete", new { all = true });

        h.Conversation(kept[0].Id).Should().BeNull();
        h.Conversation(kept[2].Id).Should().BeNull();
        h.Main.Messages("conversationClosed", mark).Select(m => m.Value<string>("conversationId")).Should().Contain(kept[2].Id);
        ((JArray)h.Main.Messages("quickChatHistory", mark).Single()["items"]!).Should().BeEmpty();
        await h.WaitUntilAsync(() => !Directory.Exists(dirs[0]) && !Directory.Exists(dirs[2]), "資料夾都刪掉");
    }

    [Fact]
    public void 一般對話不收_放開_刪除_開回面板()
    {
        var normal = new AgentConversation { AccountId = "acc-claude", Provider = AgentProvider.Claude, Title = "一般", SessionStarted = true, SessionId = Guid.NewGuid().ToString() };
        using var h = Seeded([normal]);

        h.Command(h.Main, "quickChatEnd", new { conversationId = normal.Id });
        h.Command(h.Main, "quickChatDelete", new { conversationId = normal.Id });
        h.Conversation(normal.Id).Should().NotBeNull("一般對話不能經臨時對話的指令刪掉");

        var mark = h.Main.Mark();
        h.Command(h.Main, "quickChat", new { paneId = Dock, conversationId = normal.Id });
        h.Main.Messages("conversation", mark).Should().BeEmpty("一般對話不開進臨時對話的面板");
        h.Main.Messages("conversationClosed", mark).Select(m => m.Value<string>("conversationId")).Should().Equal(normal.Id);
        h.Conversation(normal.Id).Should().NotBeNull("回的 conversationClosed 只是告訴面板開不了");
    }

    [Fact]
    public void 開回已經不在的那一則_回conversationClosed_不另開草稿()
    {
        using var h = new HubHarness();
        var gone = Guid.NewGuid().ToString("N");
        var mark = h.Main.Mark();

        h.Command(h.Main, "quickChat", new { paneId = Dock, conversationId = gone });

        h.Main.Messages("conversationClosed", mark).Select(m => m.Value<string>("conversationId")).Should().Equal(gone);
        h.Main.Messages("conversation", mark).Should().BeEmpty("面板收到之後自己開新的");
    }

    [Fact]
    public async Task 瀏覽器版正看著的_超過也不刪()
    {
        var kept = KeptList(10);
        foreach (var meta in kept)
            meta.SyncPolicy = ConversationSyncPolicies.Full;
        using var h = Seeded(kept);
        // 瀏覽器版（彈出視窗）看著最舊的那一則：這台沒有視窗開著它
        h.Ui.Invoke(() => ((IConversationPublishSource)h.Hub).SetWatched(new HashSet<string> { kept[0].Id }));

        var id = Open(h).Value<string>("conversationId")!;
        var s = await SendFirstAsync(h, id, "第十一個問題");
        await h.Ui.DrainAsync();
        h.Conversation(kept[0].Id).Should().NotBeNull("正看著：刪了那個視窗會跳成空的新對話");

        h.Ui.Invoke(() => ((IConversationPublishSource)h.Hub).SetWatched(new HashSet<string>()));
        h.CompleteTurn(s);
        h.Command(h.Main, "quickChatEnd", new { conversationId = id });
        h.Conversation(kept[0].Id).Should().BeNull("沒有人看了，下一次修剪輪到它");
    }

    [Fact]
    public async Task 啟動時_換版前還在用的不刪()
    {
        var kept = KeptList(14);
        kept[2].AwaitsAnswer = true;
        using var h = new HubHarness();
        var store = new ConversationStore(h.Temp.Combine("conversations-2"));
        foreach (var meta in kept)
            store.SaveConversation(meta);
        RunningTurnStore.Save(store.GetConversationDirectory(kept[1].Id), new RunningTurnRecord());
        var resume = new AppResumeFile { Ui = new ResumeUi { QuickWindows = [new ResumeQuickWindow(kept[0].Id, null, true)] } };

        var hub = h.OnUi(() => new AgentHub(store, h.Host, h.Accounts, h.Cli, h.Settings, _ => throw new InvalidOperationException("不該開會話"), File.Exists,
            ResumeIntentRules.InUse(new StartupResume(resume, false))));

        try
        {
            h.OnUi(() => hub.GetConversation(kept[0].Id)).Should().NotBeNull("換版前開著獨立視窗");
            h.OnUi(() => hub.GetConversation(kept[1].Id)).Should().NotBeNull("上次結束時還在執行");
            h.OnUi(() => hub.GetConversation(kept[2].Id)).Should().NotBeNull("等你回答");
            h.OnUi(() => hub.GetConversation(kept[3].Id)).Should().BeNull("沒有在用的照舊刪掉");
            await h.WaitUntilAsync(() => !Directory.Exists(store.GetConversationDirectory(kept[3].Id)), "超過的刪掉");
            Directory.Exists(store.GetConversationDirectory(kept[0].Id)).Should().BeTrue();
        }
        finally
        {
            h.Ui.Invoke(hub.Dispose);
        }
    }

    [Fact]
    public async Task 啟動時只留最近10則_其餘不載入並刪掉_一般對話不動()
    {
        var kept = KeptList(12);
        var normal = new AgentConversation { AccountId = "acc-claude", Provider = AgentProvider.Claude, Title = "留著", SessionStarted = true, SessionId = Guid.NewGuid().ToString() };
        using var h = Seeded(kept.Append(normal));

        h.Conversation(kept[0].Id).Should().BeNull();
        h.Conversation(kept[1].Id).Should().BeNull();
        foreach (var meta in kept.Skip(2))
            h.Conversation(meta.Id).Should().NotBeNull($"{meta.Title} 在最近 10 則裡");
        h.Conversation(normal.Id).Should().NotBeNull();
        HistoryIds(h).Should().Equal(kept.Skip(2).Reverse().Select(m => m.Id));
        await h.WaitUntilAsync(() => !Directory.Exists(h.Store.GetConversationDirectory(kept[0].Id)) && !Directory.Exists(h.Store.GetConversationDirectory(kept[1].Id)), "啟動時刪掉超過的");
        Directory.Exists(h.Store.GetConversationDirectory(kept[2].Id)).Should().BeTrue();
    }

    [Fact]
    public async Task 留著的臨時對話重開app後還在_可以開回接著問()
    {
        using var h = new HubHarness();
        var id = Open(h).Value<string>("conversationId")!;
        var s = await SendFirstAsync(h, id, "問一下");
        h.Raise(s, new AgentTextCompletedEvent("b1", "答案。"));
        h.CompleteTurn(s);
        h.Command(h.Main, "quickChatEnd", new { conversationId = id });

        await h.RestartAsync();

        h.Conversation(id).Should().NotBeNull("以前啟動時一律刪掉");
        HistoryIds(h).Should().Equal(id);
        var mark = h.Main.Mark();
        h.Command(h.Main, "quickChat", new { paneId = Dock, conversationId = id });
        var back = h.Main.Messages("conversation", mark).Single();
        ((JArray)back["items"]!).Select(i => i.Value<string>("kind")).Should().Contain(["User", "Assistant"], "紀錄讀得回來");
    }

    [Fact]
    public async Task 面板關著時做完_標未讀_照常通知也念語音_點通知認得出是臨時對話()
    {
        using var h = new HubHarness();
        var id = Open(h).Value<string>("conversationId")!;
        var s = await SendFirstAsync(h, id, "慢慢想");
        h.Command(h.Main, "quickChatEnd", new { conversationId = id });
        var notified = h.Host.Notifications.Count;

        h.Raise(s, new AgentTextCompletedEvent("b1", "想好了。"));
        h.CompleteTurn(s);

        var row = ((JArray)History(h)["items"]!).Cast<JObject>().Single();
        row.Value<bool>("unread").Should().BeTrue("面板關著時做完的在歷史清單標出來");
        h.Host.Notifications.Count.Should().Be(notified + 1, "完成照常跳系統通知（點了開回面板）");
        h.Host.Notifications.All[^1].ConversationId.Should().Be(id);
        h.OnUi(() => h.Hub.IsQuickChat(id)).Should().BeTrue("宿主的 focusConversation 靠它帶 quick");
        h.Host.Spoken.All.Should().ContainSingle("面板關著沒有人朗讀回覆：照一般的對話念語音通知").Which.Should().Contain("想好了");
    }

    // ───── 瀏覽器版要這台建立、刪除的臨時對話 ─────

    private static JObject RemoteCreate(string text, string? title = "臨時對話")
    {
        var command = RemoteSamples.Command(RemoteCommandCatalog.ConversationCreate, ("accountId", "acc-claude"), ("permissionMode", "Ask"),
            ("ephemeral", true), ("text", text));
        if (title != null)
            command["title"] = title;
        return command;
    }

    private static async Task<string> RunRemoteCreateAsync(HubHarness h, JObject create)
    {
        var body = RemoteEntrySamples.Body(create);
        var outcome = await RemoteEntrySamples.RunAsync(h, body);
        outcome.State.Should().Be(RemoteResultStates.Done, outcome.Message);
        return RemoteConversationIdRules.FromCommandId(body.Cid)!;
    }

    [Fact]
    public async Task 瀏覽器版要這台建立的_標題取第一則文字_超過保留數刪掉最舊的_遠端刪除不進回收區()
    {
        var kept = KeptList(10);
        using var h = Seeded(kept);
        RemoteEntrySamples.AllowRemote(h);

        var id = await RunRemoteCreateAsync(h, RemoteCreate("明天會下雨嗎？"));
        await h.Ui.DrainAsync();

        var meta = h.Conversation(id)!;
        meta.Ephemeral.Should().BeTrue();
        meta.Title.Should().Be("明天會下雨嗎？", "伺服器草稿固定的標題「臨時對話」不用，取第一則的文字");
        h.Conversation(kept[0].Id).Should().BeNull("這台只留最近 10 則");
        HistoryIds(h).Should().HaveCount(10).And.Contain(id, "這台的歷史也看得到瀏覽器版開在這台的");

        var other = await RunRemoteCreateAsync(h, RemoteCreate("照給的標題", title: "自己取的"));
        h.Conversation(other)!.Title.Should().Be("自己取的");

        var dir = h.Store.GetConversationDirectory(id);
        var outcome = await RemoteEntrySamples.RunAsync(h, RemoteEntrySamples.Body(RemoteEntrySamples.Cmd("delete", id), tier: 2));
        outcome.State.Should().Be(RemoteResultStates.Done, outcome.Message);
        h.Conversation(id).Should().BeNull();
        await h.WaitUntilAsync(() => !Directory.Exists(dir), "資料夾刪掉");
        Directory.Exists(Path.Combine(h.Store.RootDirectory, "..", "conversations-trash", id)).Should().BeFalse("臨時對話不進回收區");
    }
}
