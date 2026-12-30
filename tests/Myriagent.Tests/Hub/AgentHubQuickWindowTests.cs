using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Sync;
using Myriagent.Tests.TestSupport;
using Myriagent.Update;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 同時開好幾個臨時對話、獨立於主視窗之外（AgentHub.QuickChat.cs；2026-12-30 使用者要求；web-protocol 的 quickChatWindow、quickChatPin、
/// init 的 quickWindow）：獨立視窗照 init 接著用移過來的那一則，草稿在搬移途中不會被丟掉；關掉視窗等於關掉面板；
/// 自動朗讀不互相打斷；app 換版後照樣開回來。宿主是假的（不開真的視窗）
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubQuickWindowTests
{
    private const string Dock = "quick:dock";

    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            H.Ui.Invoke(() => H.Hub.AttachWindows(Windows));
            Main = new FakeWindowView("wa", WindowRules.PrimaryKey, primary: true);
            H.Ui.Invoke(() => H.Hub.AttachView(Main));
        }

        public HubHarness H { get; } = new();

        public FakeWindowHost Windows { get; } = new();

        /// <summary>主視窗</summary>
        public FakeWindowView Main { get; }

        /// <summary>最近開的獨立視窗的網頁就緒：回它的 init</summary>
        public (FakeQuickView View, JObject Init) Ready(bool topMost = false)
        {
            var view = new FakeQuickView(Windows.QuickOpened[^1].ViewId) { TopMost = topMost };
            H.Ui.Invoke(() => H.Hub.AttachView(view));
            H.Command(view, "ready");
            return (view, view.Messages("init").Last());
        }

        public string OpenQuick(FakeView view, string? conversationId = null, string paneId = Dock)
        {
            var mark = view.Mark();
            H.Command(view, "quickChat", new { paneId, conversationId });
            return view.Messages("conversation", mark).Single().Value<string>("conversationId")!;
        }

        public async Task<FakeSession> SendAsync(FakeView view, string id, string text)
        {
            var before = H.Sessions.Count;
            H.Send(view, id, text);
            await H.WaitUntilAsync(() => H.Sessions.Count == before + 1 && H.Sessions[^1].Sent.All.Count == 1, "送出");
            return H.Sessions[^1];
        }

        public void Dispose() => H.Dispose();
    }

    [Fact]
    public async Task 同一個視窗可以同時開好幾個_各自問各自的()
    {
        using var r = new Rig();
        var a = r.OpenQuick(r.Main);
        var b = r.OpenQuick(r.Main, paneId: "quick:dock:2");
        a.Should().NotBe(b);
        var sa = await r.SendAsync(r.Main, a, "第一個問題");
        var sb = await r.SendAsync(r.Main, b, "第二個問題");
        sa.Should().NotBeSameAs(sb);
        r.H.IsRunning(a).Should().BeTrue();
        r.H.IsRunning(b).Should().BeTrue("兩個同時在執行");

        r.H.Command(r.Main, "quickChatEnd", new { conversationId = a });
        r.H.IsRunning(a).Should().BeTrue("關掉其中一個面板，那一則照常做完");
        r.H.OnUi(() => r.H.Hub.ViewIdsForTest(b)).Should().Contain(r.Main.Id, "另一個面板不受影響");
    }

    [Fact]
    public void 把還沒送出的草稿移到獨立視窗_面板放開也不會丟掉_字跟著過去()
    {
        using var r = new Rig();
        var id = r.OpenQuick(r.Main);

        // 網頁的順序：先開視窗，面板再放開
        r.H.Command(r.Main, "quickChatWindow", new { conversationId = id, text = "打到一半的字" });
        r.H.Command(r.Main, "quickChatEnd", new { conversationId = id });

        var opened = r.Windows.QuickOpened.Should().ContainSingle().Subject;
        opened.Source.Should().Be(r.Main.Id);
        opened.Activate.Should().BeTrue();
        opened.TopMost.Should().BeNull("照上次選的");
        r.H.Conversation(id).Should().NotBeNull("新的視窗已經算看著它，草稿不丟");

        var (view, init) = r.Ready(topMost: true);
        init.Value<string>("mode").Should().Be("popout");
        init.Value<string>("popoutConversationId").Should().BeNull("不是固定顯示一個對話的彈出視窗");
        init["quickWindow"]!.Value<string>("conversationId").Should().Be(id);
        init["quickWindow"]!.Value<bool>("topMost").Should().BeTrue();

        var mark = view.Mark();
        r.OpenQuick(view, id).Should().Be(id);
        var conv = view.Messages("conversation", mark).Single();
        conv.Value<string>("draft").Should().Be("打到一半的字");
        conv.Value<string>("paneId").Should().Be(Dock);
        conv["header"]!.Value<bool>("isDraft").Should().BeTrue("同一個草稿，不是另開的");

        // 主視窗關掉、重新載入都和它無關
        r.H.Ui.Invoke(() => r.H.Hub.DetachView(r.Main.Id));
        r.H.Conversation(id).Should().NotBeNull();
    }

    [Fact]
    public async Task 執行中的移過去照常做完_重新載入後還是同一則()
    {
        using var r = new Rig();
        var id = r.OpenQuick(r.Main);
        var s = await r.SendAsync(r.Main, id, "慢慢想");
        r.H.Command(r.Main, "quickChatWindow", new { conversationId = id, text = "" });
        r.H.Command(r.Main, "quickChatEnd", new { conversationId = id });
        var (view, _) = r.Ready();
        r.OpenQuick(view, id);

        r.H.Raise(s, new AgentTextCompletedEvent("b1", "想好了。"));
        r.H.CompleteTurn(s);
        await view.WaitForAsync("item", m => m["item"]?.Value<string>("kind") == "Assistant", conversationId: id);

        // 網頁重新載入（顯示程序當掉、F5）：照樣接著同一則
        r.H.Command(view, "ready");
        view.Messages("init").Last()["quickWindow"]!.Value<string>("conversationId").Should().Be(id);
    }

    [Fact]
    public void 開新的獨立視窗_沒有指定對話就從空的開始()
    {
        using var r = new Rig();
        r.H.Command(r.Main, "quickChatWindow", new { conversationId = (string?)null });
        var (view, init) = r.Ready();
        init["quickWindow"]!.Value<string>("conversationId").Should().BeNull();
        var id = r.OpenQuick(view);

        // 從獨立視窗再開一個
        r.H.Command(view, "quickChatWindow", new { });
        r.Windows.QuickOpened.Should().HaveCount(2);
        r.Windows.QuickOpened[1].Source.Should().Be(view.Id, "排在這一個旁邊");

        // 還沒送出就關掉視窗：草稿丟掉
        r.H.Ui.Invoke(() => r.H.Hub.DetachView(view.Id));
        r.H.Conversation(id).Should().BeNull();
    }

    [Fact]
    public async Task 關掉獨立視窗_留在歷史_執行中的照常做完_停下它的朗讀()
    {
        using var r = new Rig();
        r.H.Command(r.Main, "quickChatWindow", new { });
        var (view, _) = r.Ready();
        var id = r.OpenQuick(view);
        var s = await r.SendAsync(view, id, "問一下");
        var stops = r.H.Host.SpeechStopOwners.Count;

        r.H.Ui.Invoke(() => r.H.Hub.DetachView(view.Id));

        r.H.IsRunning(id).Should().BeTrue();
        r.H.Host.SpeechStopOwners.All.Skip(stops).Should().Equal(id);
        r.H.CompleteTurn(s);
        var mark = r.Main.Mark();
        r.H.Command(r.Main, "quickChatHistory");
        ((JArray)r.Main.Messages("quickChatHistory", mark).Single()["items"]!).Select(i => i.Value<string>("id")).Should().Contain(id);
        r.H.Host.Notifications.All[^1].ConversationId.Should().Be(id, "視窗關掉後做完的照常通知");
    }

    [Fact]
    public void 移到獨立視窗只收臨時對話_開不了就什麼都不變()
    {
        using var r = new Rig();
        var normal = r.H.NewConversation(r.Main, r.H.Claude);
        r.H.Command(r.Main, "quickChatWindow", new { conversationId = normal, text = "x" });
        r.H.Command(r.Main, "quickChatWindow", new { conversationId = "gone" });
        r.Windows.QuickOpened.Should().BeEmpty("一般對話、已經不在的不開");

        var id = r.OpenQuick(r.Main);
        r.Windows.OpenResult = false;
        r.H.Command(r.Main, "quickChatWindow", new { conversationId = id, text = "x" });
        r.H.OnUi(() => r.H.Hub.ViewIdsForTest(id)).Should().Equal(r.Main.Id);
    }

    [Fact]
    public void 釘在最上層_只收獨立視窗自己送的()
    {
        using var r = new Rig();
        r.H.Command(r.Main, "quickChatWindow", new { });
        var (view, _) = r.Ready();
        r.H.Command(view, "quickChatPin", new { on = true });
        r.H.Command(view, "quickChatPin", new { on = false });
        r.H.Command(r.Main, "quickChatPin", new { on = true });
        r.Windows.Pinned.Should().Equal((view.Id, true), (view.Id, false));
    }

    [Fact]
    public async Task 自動朗讀排在別的臨時對話後面_同一則開在兩個視窗只念一次_按朗讀的馬上念()
    {
        using var r = new Rig();
        var a = r.OpenQuick(r.Main);
        var b = r.OpenQuick(r.Main, paneId: "quick:dock:2");
        await r.SendAsync(r.Main, a, "第一個問題");
        await r.SendAsync(r.Main, b, "第二個問題");
        var ia = r.H.Items(a).First(i => i.Kind == AgentItemKind.User).Id;
        var ib = r.H.Items(b).First(i => i.Kind == AgentItemKind.User).Id;
        var stops = r.H.Host.SpeechStopOwners.Count;

        r.H.Command(r.Main, "speakItem", new { conversationId = a, itemId = ia, auto = true });
        r.H.Command(r.Main, "speakItem", new { conversationId = b, itemId = ib, auto = true });
        r.H.Command(r.Main, "speakItem", new { conversationId = b, itemId = ib, auto = true });

        r.H.Host.SpokenOwner.All.Should().Equal(a, b);
        r.H.Host.SpeechStopOwners.All.Skip(stops).Should().Equal(a, b);

        r.H.Command(r.Main, "speakItem", new { conversationId = b, itemId = ib });
        r.H.Host.SpeechStopOwners.All[^1].Should().BeNull("自己按「朗讀」：正在念的全部停下，馬上念這一則");
        r.H.Host.SpokenOwner.Count.Should().Be(3);

        r.H.Command(r.Main, "speakStop", new { conversationId = b });
        r.H.Host.SpeechStopOwners.All[^1].Should().Be(b);
        r.H.Command(r.Main, "speakStop", new { });
        r.H.Host.SpeechStopOwners.All[^1].Should().BeNull();
    }

    [Fact]
    public async Task 換版後開回獨立視窗_正式的接著用_草稿連字帶回來_不放進主視窗()
    {
        using var r = new Rig();
        var h = r.H;
        // 一個送出過的、一個只打了字的草稿，各在一個獨立視窗
        h.Command(r.Main, "quickChatWindow", new { });
        var (first, _) = r.Ready();
        var kept = r.OpenQuick(first);
        h.CompleteTurn(await r.SendAsync(first, kept, "問過的"));
        h.Command(r.Main, "quickChatWindow", new { });
        var (second, _) = r.Ready();
        var draft = r.OpenQuick(second);
        h.OnUi(() => h.Hub.QuickConversationIdOf(first.Id)).Should().Be(kept);
        h.OnUi(() => h.Hub.QuickConversationIdOf(second.Id)).Should().Be(draft);

        var ui = h.OnUi(() => h.Hub.BuildResumeUi([new ResumeDraft(draft, "打到一半")]));
        ui.QuickWindows.AddRange([new(kept, [10, 20, 460, 680], true), new(draft, [500, 20, 460, 680], false), new(null, null, false)]);
        var file = new AppResumeFile { Token = "tok", From = "0.2.1-aaaaaa1", CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Ui = ui };
        await h.RestartAsync(keepDrafts: new HashSet<string> { draft });

        var windows = new FakeWindowHost();
        h.Ui.Invoke(() =>
        {
            h.Hub.AttachWindows(windows);
            h.Hub.ScheduleAppResume(new PendingAppResume(file, ResumeValidity.Ok, "0.2.2", RolledBack: false));
            h.Hub.MainViewReady += () => h.Hub.RestoreQuickWindows(file.Ui.QuickWindows);
        });
        var mark = h.Main.Mark();
        h.Command(h.Main, "ready");

        ((JArray)h.Main.Messages("init", mark).Single()["restoredDrafts"]!).Should().BeEmpty("獨立視窗的草稿不放進主視窗");
        h.Main.Messages("conversation", mark).Should().BeEmpty();
        windows.QuickOpened.Should().HaveCount(3);
        windows.QuickOpened.Should().OnlyContain(w => !w.Activate, "換版不搶焦點");
        windows.QuickOpened[0].TopMost.Should().BeTrue();
        windows.QuickOpened[0].Placement!.X.Should().Be(10);
        windows.QuickOpened[2].Placement.Should().BeNull();
        h.OnUi(() => h.Hub.ViewIdsForTest(draft)).Should().Equal(["quick-2"], "暫時記在主視窗名下的已經換成獨立視窗");

        var view = new FakeQuickView("quick-2");
        h.Ui.Invoke(() => h.Hub.AttachView(view));
        h.Command(view, "ready");
        view.Messages("init").Single()["quickWindow"]!.Value<string>("conversationId").Should().Be(draft);
        h.Command(view, "quickChat", new { paneId = Dock, conversationId = draft });
        var conv = view.Messages("conversation").Single();
        conv.Value<string>("draft").Should().Be("打到一半");
        conv["header"]!.Value<bool>("ephemeral").Should().BeTrue("還是臨時對話，不變成一般的新對話");
        h.Conversation(draft)!.SyncPolicy.Should().Be(ConversationSyncPolicies.LocalOnly);

        var keptView = new FakeQuickView("quick-1");
        h.Ui.Invoke(() => h.Hub.AttachView(keptView));
        h.Command(keptView, "ready");
        keptView.Messages("init").Single()["quickWindow"]!.Value<string>("conversationId").Should().Be(kept);
    }
}
