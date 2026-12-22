using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Tests.Protocol.Remote;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 開分頁時在背景讀很大的紀錄（AgentHub.ItemsLoad.cs，2026-12-08，短時間卡頓：上百 MB 的紀錄在 UI 執行緒讀一次要一兩秒）：
/// 讀好才回覆 open、每一次 open 都回一則（分頁在等的期間關掉了也照送）、網頁重新載入與刪除的不回覆、同一個對話只讀一次、
/// 等的期間別處同步讀了就丟掉背景讀到的、讀不到時回覆照舊同步讀並提示；紀錄不大與沒開背景讀的照舊同步讀
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubBackgroundLoadTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>存好一個有內容的對話、重開中樞（紀錄還沒讀），打開背景讀（門檻調到 1 位元組：測試的紀錄很小）</summary>
    private static async Task<(HubHarness H, string Id, BackgroundFileWriter Loader)> StartAsync(bool enable = true, long minBytes = 1)
    {
        var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude, "第一則");
        h.Raise(s, new AgentTextDeltaEvent("b1", "背景讀到的回覆"));
        h.CompleteTurn(s);
        await h.RestartAsync();
        h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeFalse("重開之後紀錄還沒讀");
        h.Ui.Invoke(() =>
        {
            if (enable)
                h.Hub.EnableBackgroundLoads();
            h.Hub.BackgroundLoadMinBytes = minBytes;
        });
        var loader = h.OnUi(() => h.Hub.ItemsLoaderForTests);
        if (enable)
            loader.Should().NotBeNull();
        return (h, id, loader!);
    }

    /// <summary>讓讀檔的執行緒卡在別的工作：之後排的都排著；回傳放開它的開關（測試結束前一定要放開）</summary>
    private static ManualResetEventSlim Block(BackgroundFileWriter loader)
    {
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        loader.Enqueue("busy", null, () =>
        {
            started.Set();
            gate.Wait(Wait);
        }).Should().BeTrue();
        started.Wait(Wait).Should().BeTrue();
        return gate;
    }

    private static bool HasText(JObject conversation, string text)
        => ((JArray)conversation["items"]!).Any(i => (i.Value<string>("text") ?? "").Contains(text, StringComparison.Ordinal)
                                                     || (i.Value<string>("html") ?? "").Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task 大的紀錄在背景讀_讀好才回覆_UI執行緒不等()
    {
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            var gate = Block(loader);
            int mark;
            try
            {
                mark = h.Main.Mark();
                h.Command(h.Main, "open", new { conversationId = id });
                h.Main.Messages("conversation", mark, id).Should().BeEmpty("紀錄還在背景讀：open 先不回覆，UI 執行緒不等");
                h.OnUi(() => h.Hub.ItemsLoadPendingForTests(id)).Should().BeTrue();
                h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeFalse();
                h.OnUi(() => h.Hub.GetConversation(id)!.Title).Should().NotBeNull("等的期間 UI 執行緒照常處理別的事");
            }
            finally
            {
                gate.Set();
            }

            var reply = await h.Main.WaitForAsync("conversation", conversationId: id, since: mark, timeoutMs: 10_000);
            HasText(reply, "背景讀到的回覆").Should().BeTrue("讀好之後整份回覆");
            h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeTrue();
            h.OnUi(() => h.Hub.ItemsLoadPendingForTests(id)).Should().BeFalse();
            loader.Drain(Wait).Should().BeTrue();
            loader.Written.Should().Be(2, "卡住的那一份＋讀這個對話的一份");

            // 讀過之後再開（另一個分頁、另一個視窗）：馬上回覆
            var other = h.AddView("second");
            h.Command(other, "open", new { conversationId = id });
            other.Last("conversation", id).Should().NotBeNull("已經讀過了：同步回覆");
            loader.Written.Should().Be(2, "不再讀第二次");
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 等的期間同一個對話開了兩次_只讀一次_每一次都回覆()
    {
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            var other = h.AddView("second");
            var gate = Block(loader);
            var mark = h.Main.Mark();
            try
            {
                h.Command(h.Main, "open", new { conversationId = id });
                // 網頁的載入看門狗重送的 open（同一個視窗）、另一個視窗也開了同一個對話
                h.Command(h.Main, "open", new { conversationId = id });
                h.Command(other, "open", new { conversationId = id });
                h.Main.Messages("conversation", mark, id).Should().BeEmpty();
                other.Messages("conversation", 0, id).Should().BeEmpty();
            }
            finally
            {
                gate.Set();
            }

            await h.WaitUntilAsync(() => h.Main.Messages("conversation", mark, id).Count == 2 && other.Messages("conversation", 0, id).Count == 1,
                "每一次 open 都回一則（網頁以次數抵掉等著的回覆）");
            loader.Drain(Wait).Should().BeTrue();
            loader.Written.Should().Be(2, "同一個對話只讀一份");
            h.Items(id).Count(i => i.Text.Contains("背景讀到的回覆", StringComparison.Ordinal)).Should().Be(1);
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 遠端對沒載入的大對話送訊息_等背景讀好才進閘門_接著的停止排在後面()
    {
        // 2026-12-23 實機：手機對放掉了紀錄的對話送訊息，幾百 MB 的紀錄在 UI 執行緒讀，所有視窗跟著停住
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            h.Ui.Invoke(() => h.Settings.Sync.RemoteControlLevel = SyncSettings.LevelControl);
            Task<RemoteOutcome> Remote(object command)
                => h.Ui.Invoke(() => h.Hub.ExecuteRemoteAsync(
                    new RemoteViewContext("cmd-" + Guid.NewGuid().ToString("N"), RemoteSamples.DeviceId, id, 1, 1, false, 1_000, 2_000, false, "Chrome・Windows"),
                    JObject.FromObject(command), _ => { }));
            var gate = Block(loader);
            Task<RemoteOutcome> rename, send, stop;
            try
            {
                rename = Remote(new { cmd = "rename", conversationId = id, title = "不必等紀錄" });
                (await rename.WaitAsync(Wait)).State.Should().Be("done", "用不到項目的指令照舊馬上做");
                send = Remote(new { cmd = "send", conversationId = id, text = "手機送的" });
                stop = Remote(new { cmd = "stop", conversationId = id });
                h.OnUi(() => h.Hub.ItemsLoadPendingForTests(id)).Should().BeTrue();
                h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeFalse("UI 執行緒沒有自己讀");
                send.IsCompleted.Should().BeFalse();
                stop.IsCompleted.Should().BeFalse("排在送出後面：先送出、接著按停止，順序不能反過來");
            }
            finally
            {
                gate.Set();
            }

            (await send.WaitAsync(Wait)).State.Should().Be("done");
            (await stop.WaitAsync(Wait)).State.Should().Be("done");
            loader.Drain(Wait).Should().BeTrue();
            loader.Written.Should().Be(2, "卡住的那一份＋讀這個對話的一份：只讀一次");
            var texts = h.Items(id).Select(i => i.Text).ToList();
            texts.Should().Contain(t => t.Contains("背景讀到的回覆", StringComparison.Ordinal)).And.Contain("手機送的");
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 等的期間分頁關掉_回覆照送_之後的更新不送給它()
    {
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            var gate = Block(loader);
            var mark = h.Main.Mark();
            try
            {
                h.Command(h.Main, "open", new { conversationId = id });
                h.Command(h.Main, "close", new { conversationId = id });
            }
            finally
            {
                gate.Set();
            }

            await h.Main.WaitForAsync("conversation", conversationId: id, since: mark, timeoutMs: 10_000);
            await h.Ui.DrainAsync();
            h.Main.Messages("conversation", mark, id).Should().HaveCount(1, "網頁在分頁關掉時把等著的回覆記成過期的，要有這一則抵掉");

            // 分頁關了：之後這個對話的標頭更新不送給這個視窗（另一個開著它的視窗收得到，確定真的送了）
            var other = h.AddView("second");
            h.Command(other, "open", new { conversationId = id });
            var after = h.Main.Mark();
            var otherAfter = other.Mark();
            h.Command(other, "rename", new { conversationId = id, title = "改過的標題" });
            await other.WaitForAsync("header", m => m["header"]?.Value<string>("title") == "改過的標題", since: otherAfter, conversationId: id, timeoutMs: 5000);
            h.Main.Messages("header", after, id).Should().BeEmpty();
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 等的期間網頁重新載入_舊的open不回覆()
    {
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            var gate = Block(loader);
            var mark = h.Main.Mark();
            try
            {
                h.Command(h.Main, "open", new { conversationId = id });
                h.Command(h.Main, "ready");
            }
            finally
            {
                gate.Set();
            }

            loader.Drain(Wait).Should().BeTrue();
            await h.Ui.DrainAsync();
            h.Main.Messages("conversation", mark, id).Should().BeEmpty("重新載入的頁面沒有在等它：送了反而多開一個分頁");
            h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeTrue("讀到的照樣放進對話");

            h.Command(h.Main, "open", new { conversationId = id });
            HasText(h.Main.Last("conversation", id)!, "背景讀到的回覆").Should().BeTrue("新的頁面開它：已經讀過了，馬上回覆");
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 等的期間別處同步讀_背景讀到的丟掉_項目不重複()
    {
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            var gate = Block(loader);
            var mark = h.Main.Mark();
            int count;
            try
            {
                h.Command(h.Main, "open", new { conversationId = id });
                // 等的期間別處要用項目（送出、遠端指令、同步的快照…）：照舊同步讀
                count = h.Items(id).Count;
                count.Should().BeGreaterThan(0);
                h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeTrue();
            }
            finally
            {
                gate.Set();
            }

            var reply = await h.Main.WaitForAsync("conversation", conversationId: id, since: mark, timeoutMs: 10_000);
            HasText(reply, "背景讀到的回覆").Should().BeTrue();
            loader.Drain(Wait).Should().BeTrue();
            await h.Ui.DrainAsync();
            h.Items(id).Should().HaveCount(count, "背景讀到的丟掉：不會再接一份");
            h.Items(id).Select(i => i.Seq).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 等的期間刪除對話_不回覆_資料夾照樣刪掉()
    {
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            var dir = h.Store.GetConversationDirectory(id);
            var gate = Block(loader);
            var mark = h.Main.Mark();
            try
            {
                h.Command(h.Main, "open", new { conversationId = id });
                h.Command(h.Main, "delete", new { conversationId = id });
                h.Main.Messages("conversationClosed", mark, id).Should().NotBeEmpty();
            }
            finally
            {
                gate.Set();
            }

            await h.WaitUntilAsync(() => !Directory.Exists(dir), "資料夾照樣刪掉（還沒開始的背景讀作廢）");
            loader.Drain(Wait).Should().BeTrue();
            await h.Ui.DrainAsync();
            h.Main.Messages("conversation", mark, id).Should().BeEmpty("刪掉的對話不回覆（網頁已經收到 conversationClosed）");
            Directory.Exists(dir).Should().BeFalse("沒有被重建");
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 背景讀不到_回覆時照舊同步讀並提示_之後讀得到再開就好了()
    {
        var (h, id, loader) = await StartAsync();
        using (h)
        {
            var mark = h.Main.Mark();
            using (new FileStream(h.Store.GetItemsPath(id), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                h.Command(h.Main, "open", new { conversationId = id });
                var reply = await h.Main.WaitForAsync("conversation", conversationId: id, since: mark, timeoutMs: 10_000);
                HasText(reply, "背景讀到的回覆").Should().BeFalse("讀不到：回覆暫時的空清單");
                h.Main.Messages("toast", mark).Should().Contain(t => t.Value<string>("text")!.Contains("暫時讀不到", StringComparison.Ordinal),
                    "回覆時照舊同步讀一次，還是讀不到就照原本的提示");
                h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeFalse("讀不到不標記已載入：存檔時不會用空清單蓋掉原檔");
            }

            var again = h.Main.Mark();
            h.Command(h.Main, "open", new { conversationId = id });
            var loaded = await h.Main.WaitForAsync("conversation", conversationId: id, since: again, timeoutMs: 10_000);
            HasText(loaded, "背景讀到的回覆").Should().BeTrue();
            h.OnUi(() => h.Hub.ItemsLoadedForTests(id)).Should().BeTrue();
            h.Ui.Errors.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task 紀錄不大的照舊同步讀_馬上回覆()
    {
        var (h, id, loader) = await StartAsync(minBytes: 4L * 1024 * 1024);
        using (h)
        {
            var mark = h.Main.Mark();
            h.Command(h.Main, "open", new { conversationId = id });
            var reply = h.Main.Messages("conversation", mark, id).Should().ContainSingle("比門檻小：在 UI 執行緒讀完馬上回覆").Subject;
            HasText(reply, "背景讀到的回覆").Should().BeTrue();
            loader.Written.Should().Be(0, "沒有交給背景讀");
        }
    }

    [Fact]
    public async Task 沒開背景讀時照舊同步讀()
    {
        var (h, id, _) = await StartAsync(enable: false);
        using (h)
        {
            h.OnUi(() => h.Hub.ItemsLoaderForTests).Should().BeNull("中樞預設不開（只有 AppController 打開）");
            var mark = h.Main.Mark();
            h.Command(h.Main, "open", new { conversationId = id });
            var reply = h.Main.Messages("conversation", mark, id).Should().ContainSingle().Subject;
            HasText(reply, "背景讀到的回覆").Should().BeTrue();
        }
    }
}
