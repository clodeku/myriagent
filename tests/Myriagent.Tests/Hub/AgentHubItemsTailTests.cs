using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 中樞的尾段存檔（AgentHub.EnableItemsTail，2026-12-09：很大的對話執行中每次維護整檔重寫 items.json）：開了之後維護與一輪結束只寫尾段檔、
/// 主檔不動，讀回來（主檔接尾段）和整份序列化相同；對話停下很久只丟快取、尾段檔留著（讀的一方都認得）；沒開（預設）照舊每次整檔寫；
/// 重新開 app 讀到的含尾段的項目
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubItemsTailTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static string Merged(string path)
    {
        using var stream = ItemsJsonTail.OpenRead(path);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static (string Id, FakeSession Session, string Path) StartLong(HubHarness h)
    {
        var (id, s) = h.StartConversation(h.Main, h.Claude, "跑測試");
        for (var i = 0; i < 30; i++)
        {
            h.Raise(s, new AgentTextDeltaEvent("b" + i, "第 " + i + " 段"));
            h.Raise(s, new AgentTextCompletedEvent("b" + i, "第 " + i + " 段"));
        }
        h.Raise(s, new AgentTextDeltaEvent("last", "正在改"));
        return (id, s, h.Store.GetItemsPath(id));
    }

    [Fact]
    public async Task 開了之後維護與一輪結束只寫尾段_主檔不動_停下很久只丟快取不重寫主檔()
    {
        using var h = new HubHarness();
        h.Ui.Invoke(() => h.Hub.EnableItemsTail(new ItemsTailOptions(MinBaseBytes: 1)));
        var (id, s, path) = StartLong(h);
        var tailPath = ItemsJsonTail.PathOf(path);

        // 一輪開始時已經整檔寫過一次（只有使用者那一則）：第一次維護就是尾段
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        var writer = h.OnUi(() => h.Hub.ItemsWriterForTests)!;
        writer.Drain(Wait).Should().BeTrue();
        var layout = h.OnUi(() => h.Hub.SaveCacheForTests(id))!.Layout;
        Merged(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));

        // 要求整檔寫一次：主檔是完整的、沒有尾段檔
        layout.RequestFullWrite();
        h.Raise(s, new AgentTextDeltaEvent("last", "…"));
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        writer.Drain(Wait).Should().BeTrue();
        File.ReadAllText(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));
        File.Exists(tailPath).Should().BeFalse();
        var main = File.ReadAllBytes(path);

        // 之後的維護：只寫尾段，主檔不動
        h.Raise(s, new AgentTextDeltaEvent("last", "，改好了"));
        h.Raise(s, new AgentTextDeltaEvent("more", "再一段"));
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        writer.Drain(Wait).Should().BeTrue();
        lock (layout.Gate)
            layout.LastWriteWasTail.Should().BeTrue();
        File.Exists(tailPath).Should().BeTrue();
        File.ReadAllBytes(path).Should().Equal(main, "主檔沒動");
        Merged(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));

        // 一輪結束的存檔也是
        h.CompleteTurn(s);
        await Task.Delay(100);
        writer.Drain(Wait).Should().BeTrue();
        lock (layout.Gate)
            layout.LastWriteWasTail.Should().BeTrue();
        File.ReadAllBytes(path).Should().Equal(main);
        Merged(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));

        // 這時重新開 app（另一個存放區）讀到的含尾段的項目
        new ConversationStore(h.Store.RootDirectory).TryLoadItems(id).Items.Select(i => i.Id).Should().Equal(h.Items(id).Select(i => i.Id));

        // 停下很久：只丟快取，主檔與尾段檔都不動（以前停下 10 分鐘就整檔寫一次併回主檔）
        var tail = File.ReadAllBytes(tailPath);
        h.Ui.Invoke(() => h.Hub.RunMaintenance(DateTime.Now + ItemsSaveCache.IdleLimit - TimeSpan.FromMinutes(1)));
        h.OnUi(() => h.Hub.SaveCacheForTests(id)).Should().NotBeNull("還沒到期");
        h.Ui.Invoke(() => h.Hub.RunMaintenance(DateTime.Now + ItemsSaveCache.IdleLimit + TimeSpan.FromSeconds(1)));
        writer.Drain(Wait).Should().BeTrue();
        h.OnUi(() => h.Hub.SaveCacheForTests(id)).Should().BeNull();
        File.ReadAllBytes(path).Should().Equal(main);
        File.ReadAllBytes(tailPath).Should().Equal(tail);
    }

    /// <summary>
    /// 重新開 app、閒置放掉之後讀回來：讀的時候就準備好存檔快取，第一次存檔只寫尾段（以前每次載入之後第一次存檔都要在 UI 執行緒
    /// 複製全部項目、整檔重寫）
    /// </summary>
    [Fact]
    public async Task 重開之後第一次存檔_接著磁碟上那一份只寫尾段_主檔不動()
    {
        using var h = new HubHarness();
        h.Ui.Invoke(() => h.Hub.EnableItemsTail(new ItemsTailOptions(MinBaseBytes: 1)));
        var (id, s, path) = StartLong(h);
        // 主檔夠大（尾段寫過的量不超過主檔才只寫尾段），而且一輪結束時整檔寫過一次
        h.Raise(s, new AgentTextDeltaEvent("big", "很長"));
        h.Raise(s, new AgentTextCompletedEvent("big", new string('長', 100_000)));
        h.OnUi(() => h.Hub.SaveCacheForTests(id))!.Layout.RequestFullWrite();
        h.CompleteTurn(s);
        for (var round = 0; round < 3; round++)
        {
            await h.RestartAsync();
            h.Ui.Invoke(() =>
            {
                h.Hub.EnableItemsTail(new ItemsTailOptions(MinBaseBytes: 1));
                h.Hub.SaveCacheFromLoadMinBytes = 1;
            });
            var main = File.ReadAllBytes(path);
            h.Items(id).Should().NotBeEmpty();
            var cache = h.OnUi(() => h.Hub.SaveCacheForTests(id));
            cache.Should().NotBeNull("載入時就準備好");

            h.Send(h.Main, id, "第 " + round + " 輪");
            var session = h.Sessions[^1];
            h.Raise(session, new AgentTextDeltaEvent("r" + round, "回覆"));
            h.Ui.Invoke(() => h.Hub.RunMaintenance());
            var writer = h.OnUi(() => h.Hub.ItemsWriterForTests)!;
            writer.Drain(Wait).Should().BeTrue();
            lock (cache!.Layout.Gate)
            {
                cache.Layout.LastWriteWasTail.Should().BeTrue("第一次存檔就只寫尾段");
                cache.Layout.LastWrite.Fallback.Should().BeFalse();
            }
            File.ReadAllBytes(path).Should().Equal(main, "主檔沒動");
            Merged(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));
            h.CompleteTurn(session);
        }
    }

    /// <summary>維護時取快照只佔一小段時間，其他的對話排到後面一個一個存</summary>
    [Fact]
    public async Task 維護_超過一小段的對話排到後面存_結束了的略過()
    {
        using var h = new HubHarness();
        var started = Enumerable.Range(0, 4).Select(_ => StartLong(h)).ToList();
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        h.OnUi(() => h.Hub.ItemsWriterForTests)!.Drain(Wait).Should().BeTrue();
        foreach (var (_, s, _) in started)
            h.Raise(s, new AgentTextDeltaEvent("last", "，改好了"));

        h.Ui.Invoke(() =>
        {
            h.Hub.MaintenanceSaveSlice = TimeSpan.Zero;
            h.Hub.RunMaintenance();
            started.Count(x => h.Hub.ItemsUnsavedForTests(x.Id)).Should().Be(4, "一段都不給：全部排到後面");
        });
        await h.WaitUntilAsync(() => h.OnUi(() => started.All(x => !h.Hub.ItemsUnsavedForTests(x.Id))), "排到後面的一個一個存完");
        h.OnUi(() => h.Hub.ItemsWriterForTests)!.Drain(Wait).Should().BeTrue();
        foreach (var (id, _, path) in started)
            Merged(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));
    }

    [Fact]
    public void 沒開_預設_每次整檔寫_沒有尾段檔()
    {
        using var h = new HubHarness();
        var (id, s, path) = StartLong(h);
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        var writer = h.OnUi(() => h.Hub.ItemsWriterForTests)!;
        writer.Drain(Wait).Should().BeTrue();
        h.Raise(s, new AgentTextDeltaEvent("last", "，改好了"));
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        writer.Drain(Wait).Should().BeTrue();
        File.Exists(ItemsJsonTail.PathOf(path)).Should().BeFalse();
        File.ReadAllText(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));
    }

    [Fact]
    public void 主檔不到門檻_照舊整檔寫()
    {
        using var h = new HubHarness();
        h.Ui.Invoke(() => h.Hub.EnableItemsTail());
        var (id, s, path) = StartLong(h);
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        var writer = h.OnUi(() => h.Hub.ItemsWriterForTests)!;
        writer.Drain(Wait).Should().BeTrue();
        h.Raise(s, new AgentTextDeltaEvent("last", "，改好了"));
        h.Ui.Invoke(() => h.Hub.RunMaintenance());
        writer.Drain(Wait).Should().BeTrue();
        File.Exists(ItemsJsonTail.PathOf(path)).Should().BeFalse("4 MB 以下的紀錄整檔寫本來就便宜");
        File.ReadAllText(path).Should().Be(JsonConvert.SerializeObject(h.Items(id), JsonFile.Settings));
    }
}
