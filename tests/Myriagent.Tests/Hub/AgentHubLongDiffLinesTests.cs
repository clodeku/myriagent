using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 以前存的修改檔案卡裡太長的一行（2026-12-05）：載入紀錄時照 DiffRules.CapLine 截短、存回 items.json、照項目變了的掛鉤發布出去；
/// 沒有太長的行的卡片不動
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubLongDiffLinesTests
{
    /// <summary>只記 OnItemChanged 的項目 id 的接收者</summary>
    private sealed class ChangedSink : IConversationChangeSink
    {
        public Recorder<string> Changed { get; } = new();

        public void OnItemChanged(ConversationHookInfo conversation, AgentChatItem item) => Changed.Add(item.Id);

        public void OnItemRemoved(ConversationHookInfo conversation, AgentChatItem item)
        {
        }

        public void OnConversationSaved(ConversationHookInfo conversation, bool itemsSaved)
        {
        }

        public void OnConversationDeleting(ConversationHookInfo conversation)
        {
        }

        public void OnHeaderChanged(ConversationHookInfo conversation)
        {
        }

        public void OnRunningCountsChanged()
        {
        }

        public void OnQueueChanged(ConversationHookInfo conversation)
        {
        }

        public void OnComposerChanged(ConversationHookInfo conversation)
        {
        }

        public void OnTurnStarted(ConversationHookInfo conversation, bool startedByCli)
        {
        }

        public void OnTurnCompleted(ConversationHookInfo conversation, AgentTurnOutcome outcome, AgentUsage? usage)
        {
        }

        public void OnAttention(ConversationHookInfo conversation, string? kind, string? itemId, VoiceLine speech)
        {
        }
    }

    [Fact]
    public void 載入紀錄時_超過上限的差異行截短_存回紀錄檔_發布出去_其他卡片不動()
    {
        var id = Guid.NewGuid().ToString("N");
        long originalSize = 0;
        using var h = new HubHarness(seedStore: store =>
        {
            store.SaveConversation(new AgentConversation { Id = id, AccountId = "acc-codex", Provider = AgentProvider.Codex, Title = "把圖片存成 b64 檔", SessionId = "s0" });
            store.SaveItems(id,
            [
                new AgentChatItem { Id = "u1", Kind = AgentItemKind.User, Status = AgentItemStatus.Done, Text = "把圖片存成 b64 檔" },
                new AgentChatItem { Id = "t1", Kind = AgentItemKind.Tool, Status = AgentItemStatus.Done, Title = "image.b64", Diff = [new("add", new string('A', 300_000)), new("add", "")] },
                new AgentChatItem { Id = "t2", Kind = AgentItemKind.Tool, Status = AgentItemStatus.Done, Title = "notes.md", Diff = [new("ctx", "前一行"), new("del", new string('中', 100_000))] },
                new AgentChatItem { Id = "t3", Kind = AgentItemKind.Tool, Status = AgentItemStatus.Done, Title = "ok.cs", Diff = [new("add", "沒事")] },
            ]);
            originalSize = new FileInfo(ItemsFile(store, id)).Length;
        });
        var sink = new ChangedSink();
        h.Ui.Invoke(() => h.Hub.AttachConversationSink(sink));

        var items = h.Items(id);

        Show(items, "t1").Should().Equal("add:…（這一行共 300,000 字，太長沒有保留）", "add:");
        Show(items, "t2").Should().Equal("ctx:前一行", "del:" + new string('中', 65_472) + "…（這一行共 100,000 字，只保留開頭 65,472 字）");
        Show(items, "t3").Should().Equal("add:沒事");
        sink.Changed.All.Should().BeEquivalentTo(["t1", "t2"], "截短的照項目變了的掛鉤發布出去（同步上傳截短後的那一份）；沒變的不發");

        // 存回去：重讀紀錄檔也是截短的，檔案變小
        h.OnUi(() => h.Hub.ItemsWriterForTests)?.Drain(TimeSpan.FromSeconds(10)).Should().BeTrue();
        var reloaded = h.Store.TryLoadItems(id).Items;
        Show(reloaded, "t1").Should().Equal(Show(items, "t1"));
        Show(reloaded, "t2").Should().Equal(Show(items, "t2"));
        new FileInfo(ItemsFile(h.Store, id)).Length.Should().BeLessThan(originalSize / 2);
    }

    private static string ItemsFile(ConversationStore store, string id) => Path.Combine(store.GetConversationDirectory(id), "items.json");

    private static List<string> Show(IEnumerable<AgentChatItem> items, string id) => items.Single(i => i.Id == id).Diff!.Select(l => $"{l.T}:{l.S}").ToList();
}
