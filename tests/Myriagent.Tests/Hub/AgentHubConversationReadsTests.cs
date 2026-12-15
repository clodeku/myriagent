using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Sync;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 已讀（2026-12-15 使用者回報：在其他電腦看過的對話，這台還一直閃著未讀；sync-protocol 14.23）：使用者在這台碰了對話就告訴同步（localOnly 的不送）；
/// 別處看過的清掉未讀、要每個視窗停下閃爍，看過之後才完成的照閃
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubConversationReadsTests
{
    /// <summary>清單每 50 毫秒合併送一次：等到這個對話的未讀變成要的值（最多 5 秒）</summary>
    private static async Task<bool> UnreadBecomesAsync(HubHarness h, string id, bool value)
    {
        for (var waited = 0; waited < 5_000; waited += 20)
        {
            if (h.Main.Messages("conversations").Count > 0 && UnreadOf(h, id) == value)
                return true;
            await Task.Delay(20);
        }
        return false;
    }

    private static bool UnreadOf(HubHarness h, string id) => ((JArray)h.Main.Messages("conversations").Last()["items"]!)
        .Single(c => c.Value<string>("id") == id).Value<bool>("unread");

    [Fact]
    public async Task 別處看過_清未讀並要視窗停下閃爍_看過之後才完成的照閃()
    {
        using var h = new HubHarness();
        h.Host.IsForeground = false;
        var popout = h.AddView("popout");
        var (id, s) = h.StartConversation(h.Main, h.Claude);
        var wire = ConversationIds.ToWire(id)!;
        h.CompleteTurn(s);
        await h.Main.WaitForAsync("flash");
        (await UnreadBecomesAsync(h, id, true)).Should().BeTrue();
        var mark = h.Main.Mark();

        h.Ui.Invoke(() => h.Hub.ApplyConversationReads([new ConversationReadView(wire, 60_000), new ConversationReadView(new string('f', 32), 0)]));
        await h.Ui.DrainAsync();
        h.Main.Messages("conversationReads", mark).Should().BeEmpty("一分鐘前看過的，那時還沒完成");
        UnreadOf(h, id).Should().BeTrue();

        h.Ui.Invoke(() => h.Hub.ApplyConversationReads([new ConversationReadView(wire, 0)]));
        var read = await h.Main.WaitForAsync("conversationReads", since: mark);
        ((JArray)read["reads"]!).Single().Value<string>("conversationId").Should().Be(id, "網頁用這台的 id");
        popout.Messages("conversationReads").Should().ContainSingle("每個視窗都停");
        (await UnreadBecomesAsync(h, id, false)).Should().BeTrue("未讀的點也清掉");

        mark = h.Main.Mark();
        h.Ui.Invoke(() => h.Hub.ApplyConversationReads([new ConversationReadView(wire, 0)]));
        await h.Ui.DrainAsync();
        h.Main.Messages("conversationReads", mark).Should().BeEmpty("已經停下了，不重送");
    }

    [Fact]
    public async Task 在這台碰了對話_清未讀並告訴同步_只留這台的與不認得的不送()
    {
        AgentConversation Seeded(string? policy) => new()
        {
            AccountId = "acc-claude",
            Provider = AgentProvider.Claude,
            Title = "對話",
            SessionId = Guid.NewGuid().ToString(),
            SessionStarted = true,
            SyncPolicy = policy,
        };
        var full = Seeded(null);
        var metadata = Seeded(ConversationSyncPolicies.Metadata);
        var local = Seeded(ConversationSyncPolicies.LocalOnly);
        using var h = new HubHarness(seedStore: store =>
        {
            store.SaveConversation(full);
            store.SaveConversation(metadata);
            store.SaveConversation(local);
        });
        var bridge = new ReadBridge();
        var replica = new string('b', 32);
        h.Ui.Invoke(() =>
        {
            h.Hub.AttachSync(bridge);
            h.Hub.ShowReplicas = true;
            h.Hub.ApplyReplicaDelta(new ReplicaDelta(
                [new ReplicaMeta(replica, "d_" + new string('B', 26), new AgentConversation { Id = replica, Provider = AgentProvider.Claude, Title = "別台的", AccountId = string.Empty },
                    Running: false, Waiting: false, ItemsAvailable: false)], [], []));
        });
        var mark = h.Main.Mark();

        foreach (var id in new[] { full.Id, metadata.Id, local.Id, replica, new string('e', 32) })
            h.Command(h.Main, "conversationRead", new { conversationId = id });
        await h.Ui.DrainAsync();

        bridge.Read.Should().Equal(ConversationIds.ToWire(full.Id)!, ConversationIds.ToWire(metadata.Id)!, replica);
        h.Main.Messages("toast", mark).Should().BeEmpty("副本也不提示唯讀");
    }

    /// <summary>只記 OnConversationRead 的同步橋</summary>
    private sealed class ReadBridge : ISyncBridge
    {
        public List<string> Read { get; } = [];

        void ISyncBridge.OnConversationRead(string conversationId) => Read.Add(conversationId);

        public bool HandleCommand(IAgentView view, string type, JObject msg) => false;

        public void OnAccountUpdated(string accountId)
        {
        }

        public void OnAccountsReordered()
        {
        }

        public void OnRoamingSettingChanged(string key, JToken value)
        {
        }

        public JObject? InitRemote() => null;

        public bool IsStarting => false;

        public JObject? DevicesCli() => null;

        public void DecorateAccounts(JArray accounts)
        {
        }

        public CatalogAccountTemplate? ClaimCatalogAccount(string? logicalAccountId, out string failure)
        {
            failure = string.Empty;
            return null;
        }

        public string? ExpectedEmail(string localAccountId) => null;
    }
}
