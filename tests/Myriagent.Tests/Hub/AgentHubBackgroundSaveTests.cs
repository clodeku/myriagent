using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Remote;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 背景存檔（AgentHub.EnableBackgroundSaves，2026-12-08，短時間卡頓：一輪開始、結束與維護時的落盤都在 UI 執行緒等，
/// 磁碟忙的時候一次卡住所有視窗好幾秒）：一輪結束的紀錄與 meta.json、running.json 交給背景寫（內容和同步寫的逐位元組相同），
/// 第一次存的 meta.json 與新對話第一輪的 running.json 同步寫（資料夾與「存過的對話」靠它們），結束 app（含 Windows 詢問能不能登出）同步寫完，
/// 刪除對話時排著的作廢、資料夾不被重建，搬進回收區時帶著最新的內容
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubBackgroundSaveTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>開了背景存檔的中樞（同 AppController）與它的背景存檔器</summary>
    private static (HubHarness H, ItemsFileWriter Writer) Start()
    {
        var h = new HubHarness();
        h.Ui.Invoke(() => h.Hub.EnableBackgroundSaves());
        var writer = h.OnUi(() => h.Hub.ItemsWriterForTests);
        writer.Should().NotBeNull("開了背景存檔就建好背景存檔器");
        return (h, writer!);
    }

    /// <summary>讓背景執行緒卡在別的檔（磁碟很忙）：之後排的都排著；回傳放開它的開關（測試結束前一定要放開）</summary>
    private static ManualResetEventSlim Block(BackgroundFileWriter writer)
    {
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        writer.Enqueue("busy-disk", null, () =>
        {
            started.Set();
            gate.Wait(Wait);
        }).Should().BeTrue();
        started.Wait(Wait).Should().BeTrue();
        return gate;
    }

    private static string MarkerPath(HubHarness h, string id) => RunningTurnStore.PathFor(h.Store.GetConversationDirectory(id));

    private static string ReadOrEmpty(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    [Fact]
    public void 一輪結束的存檔交給背景_UI執行緒不等_寫出來和同步寫的逐位元組相同()
    {
        var (h, writer) = Start();
        using (h)
        {
            var (id, s) = h.StartConversation(h.Main, h.Claude, "跑測試");
            var meta = h.Store.GetMetaPath(id);
            File.Exists(meta).Should().BeTrue("第一次存的 meta.json 同步寫（「存過的對話」看它在不在）");
            File.Exists(MarkerPath(h, id)).Should().BeTrue("新對話第一輪的 running.json 同步寫（資料夾可能還不在，交給背景會被略過）");
            h.Raise(s, new AgentTextDeltaEvent("b1", "改好了"));
            var items = h.Store.GetItemsPath(id);

            var gate = Block(writer);
            try
            {
                h.CompleteTurn(s);
                writer.IsKeyPending(items).Should().BeTrue("紀錄交給背景，UI 執行緒不等落盤");
                writer.IsKeyPending(meta).Should().BeTrue("meta.json 也交給背景");
                writer.IsKeyPending(MarkerPath(h, id)).Should().BeTrue("刪 running.json 也交給背景");
                ReadOrEmpty(items).Should().NotContain("改好了", "還沒寫");
                File.Exists(MarkerPath(h, id)).Should().BeTrue("還沒刪");
            }
            finally
            {
                gate.Set();
            }
            writer.Drain(Wait).Should().BeTrue();

            File.ReadAllBytes(items).Should().Equal(h.OnUi(() => JsonFile.SerializeToBytes(h.Hub.GetItems(id))), "和整份同步序列化逐位元組相同");
            File.ReadAllBytes(meta).Should().Equal(h.OnUi(() => JsonFile.SerializeToBytes(h.Hub.GetConversation(id))));
            File.Exists(MarkerPath(h, id)).Should().BeFalse("一輪正常結束：拿掉 running.json");
            File.Exists(items + ".tmp").Should().BeFalse();
            File.Exists(meta + ".tmp").Should().BeFalse();
        }
    }

    [Fact]
    public void running_json交給背景寫與刪_同一個檔只留最後一筆()
    {
        var (h, writer) = Start();
        using (h)
        {
            var (id, s) = h.StartConversation(h.Main, h.Claude, "第一輪");
            h.CompleteTurn(s);
            writer.Drain(Wait).Should().BeTrue();
            var marker = MarkerPath(h, id);
            File.Exists(marker).Should().BeFalse();

            var gate = Block(writer);
            try
            {
                h.Send(h.Main, id, "第二輪");
                h.IsRunning(id).Should().BeTrue();
                writer.IsKeyPending(marker).Should().BeTrue("資料夾已經在：一輪開始的 running.json 交給背景");
                File.Exists(marker).Should().BeFalse("還沒寫");
                h.CompleteTurn(s);
                writer.IsKeyPending(marker).Should().BeTrue("一輪結束的刪除換掉還沒寫的那份");
            }
            finally
            {
                gate.Set();
            }
            writer.Drain(Wait).Should().BeTrue();
            File.Exists(marker).Should().BeFalse("最後一筆是刪除：寫的那份不會晚到");

            h.Send(h.Main, id, "第三輪");
            writer.Drain(Wait).Should().BeTrue();
            RunningTurnStore.TryLoad(h.Store.GetConversationDirectory(id)).Record.Should().NotBeNull("背景寫出來的 running.json 讀得回來");
            h.CompleteTurn(s);
            writer.Drain(Wait).Should().BeTrue();
            File.Exists(marker).Should().BeFalse();
        }
    }

    [Fact]
    public async Task 結束app時背景排著的先寫完_執行中的對話同步存最後一份()
    {
        var (h, writer) = Start();
        using (h)
        {
            var (id, s) = h.StartConversation(h.Main, h.Claude, "跑很久的工作");
            h.Raise(s, new AgentTextDeltaEvent("b1", "做到一半"));
            var items = h.Store.GetItemsPath(id);
            var gate = Block(writer);
            try
            {
                h.Ui.Invoke(() => h.Hub.RunMaintenance());
                writer.IsKeyPending(items).Should().BeTrue("維護排了一份（背景卡住，還沒寫）");
                h.Raise(s, new AgentTextDeltaEvent("b1", "，快好了"));
                // 磁碟忙一下才放開：結束 app 等背景寫完，再同步存最後一份（不會被排著的較舊那份蓋掉）
                _ = Task.Delay(300).ContinueWith(_ => gate.Set(), TaskScheduler.Default);
                await h.Ui.Invoke(() => h.Hub.ShutdownAsync(null));
            }
            finally
            {
                gate.Set();
            }

            File.ReadAllText(items).Should().Contain("做到一半，快好了", "結束時同步存了最後一份");
            File.Exists(MarkerPath(h, id)).Should().BeTrue("執行中的一輪：下次啟動接續");
            await Task.Delay(100);
            File.ReadAllText(items).Should().Contain("做到一半，快好了", "背景之後也沒有寫較舊的那份");
        }
    }

    [Fact]
    public void Windows詢問能不能登出時同步寫完_取消登出之後照常交給背景()
    {
        var (h, writer) = Start();
        using (h)
        {
            var (id, s) = h.StartConversation(h.Main, h.Claude, "跑很久的工作");
            h.Raise(s, new AgentTextDeltaEvent("b1", "做到一半"));
            var items = h.Store.GetItemsPath(id);

            h.Ui.Invoke(() => h.Hub.SaveRunningConversations());
            File.ReadAllText(items).Should().Contain("做到一半", "接著可能就被結束：同步寫");
            File.Exists(MarkerPath(h, id)).Should().BeTrue();

            // 使用者取消了登出：之後的存檔照常交給背景
            var gate = Block(writer);
            try
            {
                h.Raise(s, new AgentTextDeltaEvent("b1", "，繼續做"));
                h.CompleteTurn(s);
                writer.IsKeyPending(items).Should().BeTrue();
            }
            finally
            {
                gate.Set();
            }
            writer.Drain(Wait).Should().BeTrue();
            File.ReadAllText(items).Should().Contain("做到一半，繼續做");
        }
    }

    [Fact]
    public async Task 刪除對話_背景排著的作廢_資料夾刪掉之後不被重建()
    {
        var (h, writer) = Start();
        using (h)
        {
            var (id, s) = h.StartConversation(h.Main, h.Claude, "要刪的對話");
            var dir = h.Store.GetConversationDirectory(id);
            var gate = Block(writer);
            try
            {
                h.Raise(s, new AgentTextDeltaEvent("b1", "回覆"));
                h.CompleteTurn(s);
                writer.IsPending(id).Should().BeTrue("一輪結束的存檔排著");
                h.Command(h.Main, "delete", new { conversationId = id });
                writer.IsPending(id).Should().BeFalse("刪除時排著的作廢");
                await h.WaitUntilAsync(() => !Directory.Exists(dir), "資料夾在背景刪掉");
            }
            finally
            {
                gate.Set();
            }
            writer.Drain(Wait).Should().BeTrue();
            Directory.Exists(dir).Should().BeFalse("背景之後沒有把資料夾寫回來（下次啟動不會還原刪掉的對話）");
        }
    }

    [Fact]
    public async Task 遠端刪除搬進回收區_帶著背景還沒寫的最新內容()
    {
        var (h, writer) = Start();
        using (h)
        {
            RemoteEntrySamples.AllowRemote(h);
            var (id, s) = h.StartConversation(h.Main, h.Claude, "要從手機刪的對話");
            var gate = Block(writer);
            try
            {
                h.Raise(s, new AgentTextDeltaEvent("b1", "最後的回覆"));
                h.CompleteTurn(s);
                writer.IsKeyPending(h.Store.GetItemsPath(id)).Should().BeTrue("背景卡在別的檔：紀錄還排著");

                var outcome = await RemoteEntrySamples.RunAsync(h, RemoteEntrySamples.Body(RemoteEntrySamples.Cmd("delete", id), tier: 2));
                outcome.State.Should().Be(RemoteResultStates.Done, outcome.Message);
                var trash = h.OnUi(() => h.Hub.Trash);
                await h.WaitUntilAsync(() => trash.Contains(id), "資料夾在背景搬進回收區");

                var trashed = Path.Combine(trash.RootDirectory, id);
                File.ReadAllText(Path.Combine(trashed, "items.json")).Should().Contain("最後的回覆", "搬之前先寫完排著的（不是丟掉）");
                File.Exists(Path.Combine(trashed, RunningTurnStore.FileName)).Should().BeFalse("回收區的資料夾不帶 running.json");
                Directory.Exists(h.Store.GetConversationDirectory(id)).Should().BeFalse();
            }
            finally
            {
                gate.Set();
            }
            writer.Drain(Wait).Should().BeTrue();
            Directory.Exists(h.Store.GetConversationDirectory(id)).Should().BeFalse("沒有被寫回原處");
        }
    }

    [Fact]
    public void 沒開背景存檔時照舊同步寫()
    {
        using var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude, "預設的中樞");
        h.Raise(s, new AgentTextDeltaEvent("b1", "回覆"));
        h.CompleteTurn(s);
        File.ReadAllText(h.Store.GetItemsPath(id)).Should().Contain("回覆", "中樞測試預設不開：存完就讀得到");
        h.OnUi(() => h.Hub.ItemsWriterForTests).Should().BeNull("一輪結束的存檔沒用到背景存檔器");
    }
}
