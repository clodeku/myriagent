using Myriagent.Remote;
using Myriagent.Sync;
using MyriagentHub.Desk;
using MyriagentHub.Realtime;
using MyriagentHub.Sync;
using MyriagentHub.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace MyriagentHub.Tests.Sync;

/// <summary>
/// 伺服器那台的遠端桌面（2026-12-03；docs/plans/2026-12-03-hub-remote-desk.md）：deskOpen 的 deviceId 是 <see cref="DeskServiceRules.HubDeviceId"/> 時
/// 不簽信封、不送給任何電腦，由這個程序裡的工作階段當被看的一方（這裡以假的 <see cref="IHubDesk"/> 換掉 MyriagentDesk 服務）：
/// 回 done、看的電腦收得到它的封包、看的一方的封包交給它；服務沒裝好時說明原因；同時只能一個；看的瀏覽器斷線時替它送 close
/// </summary>
public sealed class HubDeskTests
{
    private const string Session = "01J9QZ3K8M5R7T2V4W6X8Y0HUB";

    private static readonly string[] DeskFeatures = [DeviceFeatureRules.Conv1, DeviceFeatureRules.Cmd1, DeviceFeatureRules.Peer1, DeviceFeatureRules.Desk1];

    private sealed class FakeTarget : IDeskLocalTarget
    {
        public int Started;

        public List<DeskPacket> Delivered { get; } = new();

        public void Start() => Interlocked.Increment(ref Started);

        public void Deliver(DeskPacket packet)
        {
            lock (Delivered)
                Delivered.Add(packet);
        }
    }

    private sealed class FakeHubDesk : IHubDesk
    {
        public bool Available { get; set; } = true;

        public string? Problem { get; set; }

        public List<(string SessionId, string Label, string? ViewerKey)> Opened { get; } = new();

        public FakeTarget Target { get; } = new();

        public Func<DeskPacket, bool>? ToViewer { get; private set; }

        public Action? Ended { get; private set; }

        public Task<HubDeskOpen> OpenAsync(string sessionId, string viewerLabel, string? viewerKey, Func<DeskPacket, bool> toViewer, Action ended, CancellationToken cancellationToken)
        {
            lock (Opened)
                Opened.Add((sessionId, viewerLabel, viewerKey));
            if (Problem is { } problem)
                return Task.FromResult(new HubDeskOpen(null, problem));
            ToViewer = toViewer;
            Ended = ended;
            return Task.FromResult(new HubDeskOpen(Target, null));
        }
    }

    private static JObject Open(string requestId = Session) => new()
    {
        ["cmd"] = "deskOpen", ["deviceId"] = DeskServiceRules.HubDeviceId, ["requestId"] = requestId,
    };

    private static DeskPacket Frame(long seq) => new(Session, DeskRules.Frame, seq, new JObject { ["w"] = 10, ["h"] = 10, ["tiles"] = new JArray() });

    private static string NewCommandId() => SyncIds.NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private static async Task<(TestDevice Device, DeviceHubClient Client)> PeerAsync(CommandRouterTests.Setup s, string name)
    {
        var device = await TestDevice.AddAsync(s.Host, name);
        var client = await DeviceHubClient.ConnectAsync(s.Host, device.Token);
        await client.HandshakeAsync(device, DeviceHubClient.ObservedSpki(s.Host), new OutboxPosition(CommandRouterTests.NextSeq(s.Host, device.Id), null, null), features: DeskFeatures);
        return (device, client);
    }

    [Fact]
    public async Task 桌面看伺服器_回done_不送給任何電腦_封包兩個方向都通()
    {
        var desk = new FakeHubDesk();
        await using var s = await CommandRouterTests.Setup.StartAsync(features: DeskFeatures, services: sc => sc.AddSingleton<IHubDesk>(desk));
        var (device, b) = await PeerAsync(s, "B 電腦");
        await using var _ = b;
        using var __ = device;

        var cid = NewCommandId();
        (await b.PeerCmdAsync(new PeerCmd(cid, Open()))).Should().Be(new PeerCmdResult(true, cid, null));
        var result = await b.WaitForAsync<PeerReply>(r => (string?)r.Message["type"] == "commandResult");
        result.Message["state"]!.Value<string>().Should().Be(RemoteResultStates.Done);
        desk.Opened.Should().ContainSingle().Which.Should().Be((Session, "B 電腦", (string?)null));
        desk.Target.Started.Should().Be(1);
        await CommandRouterTests.AssertNoDeliveryAsync(s.Device!, 200);

        // 伺服器那台的影格 → 看的電腦
        desk.ToViewer!(Frame(1)).Should().BeTrue();
        (await b.WaitForAsync<DeskPacket>(p => p.Kind == DeskRules.Frame)).Seq.Should().Be(1);

        // 看的電腦的輸入 → 伺服器那台
        var input = new DeskPacket(Session, DeskRules.Input, 1, new JObject { ["events"] = new JArray(new JObject { ["t"] = "kd", ["k"] = 65 }) });
        (await b.DeskUpAsync(input)).Keep.Should().BeTrue();
        desk.Target.Delivered.Should().ContainSingle().Which.Kind.Should().Be(DeskRules.Input);

        // 另一台不能插進這個工作階段
        var (otherDevice, other) = await PeerAsync(s, "C 電腦");
        await using var ___ = other;
        using var ____ = otherDevice;
        (await other.DeskUpAsync(input)).Keep.Should().BeFalse();

        // 結束：看的一方 close → 交給伺服器那台、轉送忘掉
        (await b.DeskUpAsync(new DeskPacket(Session, DeskRules.Close, 0, null))).Keep.Should().BeFalse();
        desk.Target.Delivered.Should().HaveCount(2);
        desk.ToViewer!(Frame(2)).Should().BeFalse("工作階段已經忘掉");
    }

    [Fact]
    public async Task 服務沒裝好_立即拒絕unsupported_帶說明()
    {
        var desk = new FakeHubDesk { Problem = HubDesk.NotHubModeMessage };
        await using var s = await CommandRouterTests.Setup.StartAsync(features: DeskFeatures, services: sc => sc.AddSingleton<IHubDesk>(desk));
        var (device, b) = await PeerAsync(s, "B 電腦");
        await using var _ = b;
        using var __ = device;

        (await b.PeerCmdAsync(new PeerCmd(NewCommandId(), Open()))).Accepted.Should().BeTrue();
        var result = await b.WaitForAsync<PeerReply>(r => (string?)r.Message["type"] == "commandResult");
        result.Message["state"]!.Value<string>().Should().Be(RemoteResultStates.Rejected);
        result.Message["code"]!.Value<string>().Should().Be(RemoteResultCodes.Unsupported);
        result.Message["message"]!.Value<string>().Should().Be(HubDesk.NotHubModeMessage);
        desk.Target.Started.Should().Be(0);
    }

    [Fact]
    public async Task 同時只能一個_第二個conflict_不再準備()
    {
        var desk = new FakeHubDesk();
        await using var s = await CommandRouterTests.Setup.StartAsync(features: DeskFeatures, services: sc => sc.AddSingleton<IHubDesk>(desk));
        var (device, b) = await PeerAsync(s, "B 電腦");
        await using var _ = b;
        using var __ = device;

        (await b.PeerCmdAsync(new PeerCmd(NewCommandId(), Open()))).Accepted.Should().BeTrue();
        await b.WaitForAsync<PeerReply>(r => (string?)r.Message["type"] == "commandResult");
        (await b.PeerCmdAsync(new PeerCmd(NewCommandId(), Open("01J9QZ3K8M5R7T2V4W6X8Y0HU2")))).Accepted.Should().BeTrue();
        var conflict = await b.WaitForAsync<PeerReply>(r => (string?)r.Message["type"] == "commandResult" && (string?)r.Message["state"] == RemoteResultStates.Rejected);
        conflict.Message["code"]!.Value<string>().Should().Be(RemoteResultCodes.Conflict);
        desk.Opened.Should().HaveCount(1);
    }

    // ---- 轉送（DeskRelays）的本機目標 ----

    private sealed class RecordingBrowser : IDeskBrowserSender
    {
        public List<JObject> Sent { get; } = [];

        public void Send(BrowserConnection connection, ClientOutboxMessage message) => Sent.Add(JObject.Parse(message.Json));
    }

    [Fact]
    public async Task 轉送_瀏覽器看伺服器_影格成為desk訊息_輸入交給本機_瀏覽器斷線替它送close()
    {
        var browserSender = new RecordingBrowser();
        var relays = new DeskRelays(new ConnectionRegistry(), new RecordingDeviceSender(), browserSender, new ManualTimeProvider(), NullLogger<DeskRelays>.Instance);
        var browser = new BrowserConnection("b1", "s1", null, () => { }, new ClientOutbox(100, 1 << 20));
        var target = new FakeTarget();

        relays.CheckOpen(Session, DeskServiceRules.HubDeviceId).Should().BeNull();
        relays.RegisterLocal(Session, new BrowserCommandOrigin(browser), target);
        relays.CheckOpen("01J9QZ3K8M5R7T2V4W6X8Y0HU2", DeskServiceRules.HubDeviceId).Should().NotBeNull("伺服器那台同時只能一個");

        relays.FromLocal(Frame(1)).Should().BeTrue();
        browserSender.Sent.Single()["kind"]!.Value<string>().Should().Be(DeskRules.Frame);

        var input = new DeskPacket(Session, DeskRules.Input, 1, new JObject { ["events"] = new JArray(new JObject { ["t"] = "kd", ["k"] = 65 }) });
        (await relays.ReceiveFromBrowserAsync(browser, input, CancellationToken.None)).Should().BeTrue();
        target.Delivered.Single().Kind.Should().Be(DeskRules.Input);

        await relays.BrowserGoneAsync(browser);
        target.Delivered.Last().Kind.Should().Be(DeskRules.Close);
        relays.Count.Should().Be(0);
        relays.FromLocal(Frame(2)).Should().BeFalse();
    }

    [Fact]
    public void 轉送_本機的end轉給看的一方之後忘掉()
    {
        var browserSender = new RecordingBrowser();
        var relays = new DeskRelays(new ConnectionRegistry(), new RecordingDeviceSender(), browserSender, new ManualTimeProvider(), NullLogger<DeskRelays>.Instance);
        var browser = new BrowserConnection("b1", "s1", null, () => { }, new ClientOutbox(100, 1 << 20));
        relays.RegisterLocal(Session, new BrowserCommandOrigin(browser), new FakeTarget());

        relays.FromLocal(new DeskPacket(Session, DeskRules.End, 0, DeskRules.EndBody("hubExit", "伺服器正在重新啟動"))).Should().BeFalse();
        browserSender.Sent.Single()["kind"]!.Value<string>().Should().Be(DeskRules.End);
        relays.Count.Should().Be(0);
    }

    [Fact]
    public void 電腦狀態_伺服器那台可以遠端桌面時網頁看得到desk()
    {
        var stats = new DeviceStats(12.5, 1L << 30, 4L << 30, [new DiskStats("C:", 1, 2)], 0, 0);
        DeviceStatsRules.HubWebView(new HubStatsEntry("HUB-PC", 1, 0, stats, 2, 1, Desk: true), 0)["desk"]!.Value<bool>().Should().BeTrue();
        DeviceStatsRules.HubWebView(new HubStatsEntry("HUB-PC", 1, 0, stats, 2, 1), 0).ContainsKey("desk").Should().BeFalse("沒有就不帶（舊版網頁照舊）");
    }
}
