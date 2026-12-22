using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 閒置對話的紀錄從記憶體放掉（AgentHub.ItemsUnload.cs，2026-12-17）：沒人看、停下夠久的對話放掉紀錄，要用時再讀；
/// 讀回來的建立順序和放掉之前一樣（開著的分頁還是那一份）、標頭的最近指令照舊、複製回覆照樣拿得到原文、顯示出來時先在背景讀回來；
/// 看得到、不知道看不看得到、程序還開著、最近有動靜、沒打開這個功能的都不放
/// </summary>
public sealed class AgentHubItemsUnloadTests
{
    /// <summary>維護的「現在」：閒置門檻（30 分鐘）過了</summary>
    private static DateTime Later => DateTime.Now.AddMinutes(31);

    /// <summary>開一個對話、做完一輪、程序關了、分頁藏在背景（視窗回報過自己顯示哪些對話），打開放掉紀錄（檔案大小不限）</summary>
    private static (HubHarness H, string Id, FakeSession Session) StartIdle(bool enable = true)
    {
        var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude, "第一則");
        h.Raise(s, new AgentTextDeltaEvent("b1", "第一則的回覆"));
        h.CompleteTurn(s);
        h.Send(h.Main, id, "第二則");
        h.Raise(s, new AgentTextDeltaEvent("b2", "第二則的回覆"));
        h.CompleteTurn(s);
        s.LiveProcess = false;
        Hide(h);
        h.Ui.Invoke(() =>
        {
            if (enable)
                h.Hub.EnableItemsUnload();
            h.Hub.ItemsUnloadMinBytes = 0;
        });
        Settle(h, id);
        return (h, id, s);
    }

    /// <summary>背景分頁的項目更新節流中（每 500 ms 才送一次）：等它送出去（實際上停下 30 分鐘時早就送了）</summary>
    private static void Settle(HubHarness h, string id)
        => h.WaitUntilAsync(() => !h.OnUi(() => h.Hub.ItemsFlushPendingForTests(id)), "背景分頁節流中的更新送出去")
            .GetAwaiter().GetResult();

    private static void Hide(HubHarness h) => h.Command(h.Main, "visible", new { conversationIds = Array.Empty<string>() });

    private static void Show(HubHarness h, string id) => h.Command(h.Main, "visible", new { conversationIds = new[] { id } });

    private static void Maintain(HubHarness h, DateTime now) => h.Ui.Invoke(() => h.Hub.RunMaintenance(now));

    private static bool Loaded(HubHarness h, string id) => h.OnUi(() => h.Hub.ItemsLoadedForTests(id));

    private static bool Unloaded(HubHarness h, string id) => h.OnUi(() => h.Hub.ItemsUnloadedForTests(id));

    private static List<(string Id, long Seq, string? Text, AgentItemKind Kind)> Snapshot(HubHarness h, string id)
        => h.Items(id).Select(i => (i.Id, i.Seq, i.Text, i.Kind)).ToList();

    [Fact]
    public void 閒置的背景對話_維護時放掉紀錄_讀回來的編號與內容不變_新項目接著編()
    {
        var (h, id, s) = StartIdle();
        using (h)
        {
            var before = Snapshot(h, id);
            before.Should().HaveCountGreaterThanOrEqualTo(4);

            Maintain(h, Later);
            Loaded(h, id).Should().BeFalse("沒人看、停下 30 分鐘：紀錄從記憶體放掉");
            Unloaded(h, id).Should().BeTrue();
            h.OnUi(() => h.Hub.ItemsUnloadedCount).Should().Be(1);

            Snapshot(h, id).Should().Equal(before, "讀回來的內容與建立順序都和放掉之前一樣（開著的分頁靠 Seq 分辨新舊）");
            Loaded(h, id).Should().BeTrue();
            Unloaded(h, id).Should().BeFalse();

            h.Send(h.Main, id, "第三則");
            var after = h.Items(id);
            after[^1].Seq.Should().BeGreaterThan(before.Max(i => i.Seq), "讀回來之後新加的項目接著編");
            after.Select(i => i.Seq).Should().OnlyHaveUniqueItems();
        }
    }

    [Fact]
    public void 沒打開這個功能_不放()
    {
        var (h, id, _) = StartIdle(enable: false);
        using (h)
        {
            Maintain(h, Later);
            Loaded(h, id).Should().BeTrue("中樞預設不放（只有 AppController 打開）");
        }
    }

    [Fact]
    public void 看得到_不知道看不看得到_程序還開著_最近有動靜的不放()
    {
        var (h, id, s) = StartIdle();
        using (h)
        {
            Show(h, id);
            h.OnUi(() => h.Hub.ItemsUnloadBlockerForTests(id, Later)).Should().Be("visible");
            Maintain(h, Later);
            Loaded(h, id).Should().BeTrue("顯示在畫面上");

            Hide(h);
            var other = h.AddView("w2");
            h.Command(other, "open", new { conversationId = id });
            h.OnUi(() => h.Hub.ItemsUnloadBlockerForTests(id, Later)).Should().Be("unknownView", "開著它的視窗沒回報過自己顯示哪些對話：當成看得到");
            h.Command(other, "visible", new { conversationIds = Array.Empty<string>() });

            s.LiveProcess = true;
            h.OnUi(() => h.Hub.ItemsUnloadBlockerForTests(id, Later)).Should().Be("process", "CLI 程序還開著：事件隨時會來");
            Maintain(h, Later);
            Loaded(h, id).Should().BeTrue();
            s.LiveProcess = false;

            // 其他條件都沒了，剩下的就是時間
            Settle(h, id);
            var soon = DateTime.Now.AddMinutes(11);
            Maintain(h, soon);
            h.OnUi(() => h.Hub.ItemsUnloadBlockerForTests(id, soon)).Should().Be("recent", "剛顯示過：不到 30 分鐘");
            Loaded(h, id).Should().BeTrue();

            // 顯示在畫面上的那次維護把「最後看到」記成那次維護的時間（Later）
            Maintain(h, Later.AddMinutes(31));
            Loaded(h, id).Should().BeFalse("條件都沒了、又停下夠久之後才放");
        }
    }

    [Fact]
    public void 存檔快取跟著紀錄一起放_等你回應的卡片_不放()
    {
        var (h, id, s) = StartIdle();
        using (h)
        {
            h.OnUi(() => h.Hub.SaveCacheForTests(id)).Should().NotBeNull();
            h.OnUi(() => h.Hub.ItemsUnloadBlockerForTests(id, Later)).Should().BeNull("存檔快取不擋：磁碟上已經是最新的");
            Maintain(h, Later);
            Loaded(h, id).Should().BeFalse();
            h.OnUi(() => h.Hub.SaveCacheForTests(id)).Should().BeNull("快照和紀錄一起放開，不然記憶體沒有真的放掉");

            // 以訊息回答的提問（Codex 的非同步提問）：這一輪結束之後卡片還在等
            h.Send(h.Main, id, "第三則");
            h.Raise(s, new AgentQuestionEvent("q1", new[] { new AgentQuestion { Id = "a", Text = "哪個？" } }, AnswerAsMessage: true));
            h.CompleteTurn(s);
            Settle(h, id);
            Maintain(h, DateTime.Now.AddMinutes(11));
            h.OnUi(() => h.Hub.ItemsUnloadBlockerForTests(id, Later)).Should().Be("waiting");
            Maintain(h, Later);
            Loaded(h, id).Should().BeTrue("等你回應的卡片：回答要找得到同一個項目");
        }
    }

    [Fact]
    public void 放掉的期間_標頭的最近指令照放掉時的送()
    {
        var (h, id, _) = StartIdle();
        using (h)
        {
            Maintain(h, Later);
            Loaded(h, id).Should().BeFalse();

            var mark = h.Main.Mark();
            h.Command(h.Main, "rename", new { conversationId = id, title = "改個名字" });
            var header = h.Main.WaitForAsync("header", m => m["header"]?.Value<string>("title") == "改個名字", since: mark, conversationId: id, timeoutMs: 5000)
                .GetAwaiter().GetResult();
            Loaded(h, id).Should().BeFalse("改名不必讀回紀錄");
            header["header"]!["lastPrompt"].Should().NotBeNull("放掉的期間照放掉時記下的送，開著的分頁不會少了這一列");
            header["header"]!["lastPrompt"]!.Value<string>("text").Should().Contain("第二則");
        }
    }

    [Fact]
    public void 放掉之後複製回覆_讀回來拿得到原文()
    {
        var (h, id, _) = StartIdle();
        using (h)
        {
            var reply = h.Items(id).Last(i => i.Kind == AgentItemKind.Assistant);
            Maintain(h, Later);
            Loaded(h, id).Should().BeFalse();

            h.Command(h.Main, "copyItem", new { conversationId = id, itemId = reply.Id });
            h.Host.Copied.All.Should().Contain("第二則的回覆");
        }
    }

    [Fact]
    public void 放掉的分頁顯示出來_先在背景讀回來()
    {
        var (h, id, _) = StartIdle();
        using (h)
        {
            var before = Snapshot(h, id);
            h.Ui.Invoke(() =>
            {
                h.Hub.EnableBackgroundLoads();
                h.Hub.BackgroundLoadMinBytes = 1;
            });
            Maintain(h, Later);
            Loaded(h, id).Should().BeFalse();

            Show(h, id);
            h.WaitUntilAsync(() => Loaded(h, id), "顯示出來之後在背景讀回來").GetAwaiter().GetResult();
            Snapshot(h, id).Should().Equal(before);
        }
    }

    [Fact]
    public void 放掉的期間_同步要快照交給引擎讀檔()
    {
        var (h, id, _) = StartIdle();
        using (h)
        {
            Maintain(h, Later);
            h.OnUi(() => ((IConversationPublishSource)h.Hub).SnapshotItems(id, 0, 500, null)).Should().BeNull("沒載入的不在 UI 執行緒讀檔：引擎自己唯讀讀檔（D10）");
            Loaded(h, id).Should().BeFalse();
        }
    }

    [Fact]
    public void 檔案太小_不放()
    {
        var (h, id, _) = StartIdle();
        using (h)
        {
            h.Ui.Invoke(() => h.Hub.ItemsUnloadMinBytes = 1L << 40);
            Maintain(h, Later);
            Loaded(h, id).Should().BeTrue();
        }
    }
}
