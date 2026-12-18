using Myriagent.Sync;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Protocol.Sync;

/// <summary>
/// 電腦狀態面板的資料流（docs/sync-protocol.md 14.8 的「資料流」）：伺服器把量到的位元組換成每秒的量（門檻、在線、排序、上限）、
/// 裝置收 StatsUpdate 時的檢查、線上 JSON 與網頁的 FlowsView
/// </summary>
public sealed class DeviceFlowRulesTests
{
    private static readonly string A = "d_" + new string('A', 26);
    private static readonly string B = "d_" + new string('B', 26);
    private static readonly string C = "d_" + new string('C', 26);

    private static KeyValuePair<string, (long Up, long Down)> Link(string id, long up, long down) => new(id, (up, down));

    [Fact]
    public void 位元組換成每秒的量_不到門檻的方向記0_兩個方向都不到就不列()
    {
        var flows = DeviceFlowRules.Build(
            [Link(B, 3_000, 100), Link(A, 40_000, 1_200_000), Link(C, 499, 499)],
            [],
            elapsedMs: 1_000,
            online: _ => true)!;

        flows.Links.Should().Equal(new LinkFlow(A, 40_000, 1_200_000), new LinkFlow(B, 3_000, 0));
        flows.Peers.Should().BeEmpty();
        DeviceFlowRules.Check(flows).Should().BeNull("伺服器自己算的要合格");

        // 隔了 2 秒：同樣的位元組是一半的速率
        DeviceFlowRules.Build([Link(A, 40_000, 1_200_000)], [], 2_000, _ => true)!.Links.Single().Should().Be(new LinkFlow(A, 20_000, 600_000));
        // 都不到門檻、沒有東西：null（沒有傳輸時不多發）
        DeviceFlowRules.Build([Link(A, 100, 100)], [], 1_000, _ => true).Should().BeNull();
        DeviceFlowRules.Build([], [], 1_000, _ => true).Should().BeNull();
        DeviceFlowRules.Build([Link(A, 9_000, 9_000)], [], 0, _ => true).Should().BeNull("沒有經過時間算不出速率");
    }

    [Fact]
    public void 扣過頭變成負的當0_離線與格式不對的電腦不列()
    {
        var flows = DeviceFlowRules.Build(
            [Link(A, -900, 5_000), Link(B, 9_000, 9_000), Link("not-a-device", 9_000, 9_000)],
            [],
            1_000,
            online: id => id != B)!;

        flows.Links.Should().Equal(new LinkFlow(A, 0, 5_000));
        DeviceFlowRules.Build([Link(A, -900, -5)], [], 1_000, _ => true).Should().BeNull();
    }

    [Fact]
    public void 電腦之間的轉送_同一組合併_依量排序_兩端都要在線()
    {
        var flows = DeviceFlowRules.Build(
            [],
            [
                (A, B, DeviceFlowRules.KindMedia, 600_000),
                (A, B, DeviceFlowRules.KindMedia, 400_000),
                (B, A, DeviceFlowRules.KindDesk, 2_000_000),
                (A, C, DeviceFlowRules.KindExec, 9_000),
                (A, A, DeviceFlowRules.KindMedia, 9_000),
                (A, B, "<bad kind>", 9_000),
                (A, B, DeviceFlowRules.KindExec, 300),
            ],
            1_000,
            online: id => id != C)!;

        flows.Peers.Should().Equal(new PeerFlow(B, A, 2_000_000, DeviceFlowRules.KindDesk), new PeerFlow(A, B, 1_000_000, DeviceFlowRules.KindMedia));
        DeviceFlowRules.Check(flows).Should().BeNull();

        // 很多組：只留量最大的 MaxPeers 筆
        var many = Enumerable.Range(0, DeviceFlowRules.MaxPeers + 10)
            .Select(i => (A, "d_" + i.ToString("D26"), DeviceFlowRules.KindMedia, 10_000L + i)).ToList();
        var capped = DeviceFlowRules.Build([], many, 1_000, _ => true)!;
        capped.Peers.Should().HaveCount(DeviceFlowRules.MaxPeers);
        capped.Peers[0].Rate.Should().Be(10_000 + DeviceFlowRules.MaxPeers + 9);
    }

    [Fact]
    public void 裝置收到的資料流_格式不合格回說明()
    {
        DeviceFlowRules.Check(null).Should().BeNull("沒有這一欄（舊版伺服器、沒有傳輸）");
        DeviceFlowRules.Check(new FlowStats([], [])).Should().BeNull();
        DeviceFlowRules.Check(new FlowStats([new LinkFlow(A, 1, 2)], [new PeerFlow(A, B, 3, "newkind")])).Should().BeNull("不認得的種類照收");

        DeviceFlowRules.Check(new FlowStats(null!, [])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([], null!)).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([new LinkFlow("x", 1, 2)], [])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([new LinkFlow(A, 1, 2), new LinkFlow(A, 3, 4)], [])).Should().NotBeNull("重複");
        DeviceFlowRules.Check(new FlowStats([new LinkFlow(A, -1, 2)], [])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([new LinkFlow(A, 1, DeviceStatsRules.MaxRate + 1)], [])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([], [new PeerFlow(A, A, 3, DeviceFlowRules.KindMedia)])).Should().NotBeNull("同一台");
        DeviceFlowRules.Check(new FlowStats([], [new PeerFlow(A, "x", 3, DeviceFlowRules.KindMedia)])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([], [new PeerFlow(A, B, -3, DeviceFlowRules.KindMedia)])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([], [new PeerFlow(A, B, 3, "")])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([], [new PeerFlow(A, B, 3, new string('k', DeviceFlowRules.MaxKindLength + 1))])).Should().NotBeNull();
        DeviceFlowRules.Check(new FlowStats([], Enumerable.Repeat(new PeerFlow(A, B, 3, DeviceFlowRules.KindMedia), DeviceFlowRules.MaxPeers + 1).ToList())).Should().NotBeNull();
    }

    [Fact]
    public void 線上的JSON是camelCase_舊版的StatsUpdate沒有flows照樣讀得進來()
    {
        var update = new StatsUpdate([], null, new FlowStats([new LinkFlow(A, 1_000, 2_000)], [new PeerFlow(A, B, 3_000, DeviceFlowRules.KindDesk)]));
        var json = JObject.Parse(SyncJson.Serialize(update));
        json["flows"]!["links"]![0]!.Value<string>("deviceId").Should().Be(A);
        json["flows"]!["links"]![0]!.Value<long>("up").Should().Be(1_000);
        json["flows"]!["peers"]![0]!.Value<string>("kind").Should().Be("desk");
        SyncJson.Deserialize<StatsUpdate>(json.ToString())!.Flows!.Peers.Single().Should().Be(new PeerFlow(A, B, 3_000, DeviceFlowRules.KindDesk));

        SyncJson.Deserialize<StatsUpdate>("""{"devices":[],"hub":null}""")!.Flows.Should().BeNull();
    }

    [Fact]
    public void 給網頁的FlowsView_沒有就是null()
    {
        DeviceFlowRules.WebView(null).Type.Should().Be(JTokenType.Null);
        DeviceFlowRules.WebView(new FlowStats([], [])).Type.Should().Be(JTokenType.Null);
        var view = (JObject)DeviceFlowRules.WebView(new FlowStats([new LinkFlow(A, 1_000, 0)], [new PeerFlow(B, A, 3_000, DeviceFlowRules.KindMedia)]));
        view.ToString(Newtonsoft.Json.Formatting.None).Should().Be(
            $$"""{"links":[{"id":"{{A}}","up":1000,"down":0}],"peers":[{"from":"{{B}}","to":"{{A}}","rate":3000,"kind":"media"}]}""");
    }
}
