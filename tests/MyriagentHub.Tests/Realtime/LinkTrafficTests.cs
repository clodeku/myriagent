using System.Buffers;
using System.IO.Pipelines;
using Myriagent.Remote;
using Myriagent.Security;
using Myriagent.Sync;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MyriagentHub.Realtime;
using MyriagentHub.Sync;
using MyriagentHub.Tests.TestSupport;
using Newtonsoft.Json.Linq;
using static MyriagentHub.Tests.TestSupport.BrowserFixtures;

namespace MyriagentHub.Tests.Realtime;

/// <summary>
/// 電腦狀態面板的資料流（sync-protocol 14.8 的「資料流」）：連線層的計數（<see cref="LinkTraffic"/>）、電腦之間的轉送量（<see cref="PeerFlowMeter"/>）、
/// 轉送迴圈每秒換成速率跟著 StatsUpdate 發布（沒人看不算、面板自己的回報不算、停了發一次空的），真的 Kestrel 連線上量得到、瀏覽器的 deviceStats 帶 flows
/// </summary>
public sealed class LinkTrafficTests
{
    private static readonly DeviceStats Sample = new(12.5, 4L << 30, 16L << 30, [new DiskStats("C:", 100L << 30, 500L << 30)], 2_000, 300, RttMs: 30, Cores: 8);

    [Fact]
    public async Task 計數的管線_用掉的算上行_寫出的算下行_內容原樣經過()
    {
        var inbound = new Pipe();
        var outbound = new Pipe();
        var traffic = new LinkTraffic();
        var counter = traffic.Open();
        var wrapped = LinkTraffic.Wrap(new Duplex(inbound.Reader, outbound.Writer), counter);

        var sent = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        await inbound.Writer.WriteAsync(sent);
        var read = await wrapped.Input.ReadAsync();
        read.Buffer.ToArray().Should().Equal(sent, "內容原樣經過");
        wrapped.Input.AdvanceTo(read.Buffer.GetPosition(30), read.Buffer.End);
        counter.Up.Should().Be(30, "只看過、還沒用掉的 70 個不算（之後用掉時才算）");

        await inbound.Writer.WriteAsync(new byte[10]);
        read = await wrapped.Input.ReadAsync();
        read.Buffer.Length.Should().Be(80);
        wrapped.Input.AdvanceTo(read.Buffer.End);
        counter.Up.Should().Be(110);

        await inbound.Writer.WriteAsync(new byte[5]);
        wrapped.Input.TryRead(out read).Should().BeTrue();
        wrapped.Input.AdvanceTo(read.Buffer.End);
        counter.Up.Should().Be(115, "TryRead 讀到的也算");

        await wrapped.Output.WriteAsync(new byte[] { 1, 2, 3 });
        var memory = wrapped.Output.GetMemory(4);
        memory.Span[0] = 9;
        memory.Span[1] = 8;
        wrapped.Output.Advance(2);
        await wrapped.Output.FlushAsync();
        counter.Down.Should().Be(5);
        var written = await outbound.Reader.ReadAsync();
        written.Buffer.ToArray().Should().Equal(1, 2, 3, 9, 8);
        outbound.Reader.AdvanceTo(written.Buffer.End);

        // 結束照樣轉給裡面那個
        await wrapped.Output.CompleteAsync();
        (await outbound.Reader.ReadAsync()).IsCompleted.Should().BeTrue();
        await wrapped.Input.CompleteAsync();
        (await inbound.Writer.FlushAsync()).IsCompleted.Should().BeTrue();
        counter.Up.Should().Be(115);
        counter.Down.Should().Be(5);
    }

    [Fact]
    public void 取用_只算記成某一台的連線_關閉時沒取的記在那台名下_扣除可以扣成負的()
    {
        var traffic = new LinkTraffic();
        var first = traffic.Open();
        first.AddUp(4_000);
        first.AddDown(3_000);
        traffic.LiveCount.Should().Be(1);
        traffic.Take().Should().BeEmpty("還不知道是哪一台的先不取");

        first.Owner = "d_A";
        traffic.Take().Should().Equal(new Dictionary<string, (long Up, long Down)> { ["d_A"] = (4_000, 3_000) }, "認證之後才記得上：交握的位元組留到這時一起算");
        traffic.Take().Should().BeEmpty("取過的不再算");

        // 同一台的兩條連線加總
        var second = traffic.Open();
        second.Owner = "d_A";
        first.AddUp(100);
        second.AddUp(20);
        second.AddDown(7);
        traffic.Take()["d_A"].Should().Be((120L, 7L));

        // 兩次取用之間開了又關的短連線也算得到；沒記成任何一台的丟掉
        first.AddDown(40);
        traffic.Close(first);
        traffic.Close(first);
        var anonymous = traffic.Open();
        anonymous.AddUp(9_999);
        traffic.Close(anonymous);
        traffic.LiveCount.Should().Be(1);
        traffic.Take().Should().Equal(new Dictionary<string, (long Up, long Down)> { ["d_A"] = (0, 40) });

        // 扣掉面板自己的回報：扣得比量到的多就是負的（由算速率的那一邊當成 0）
        second.AddDown(500);
        traffic.Discount("d_A", 30, 800);
        traffic.Discount("d_A", 0, 0);
        traffic.Discount("", 5, 5);
        traffic.Take()["d_A"].Should().Be((-30L, -300L));
        traffic.Take().Should().BeEmpty();
    }

    [Fact]
    public void 電腦之間的轉送量_同一組累加_不是兩台不同的電腦不記_最多256組()
    {
        var meter = new PeerFlowMeter();
        meter.Add("d_A", "d_B", DeviceFlowRules.KindMedia, 1_000);
        meter.Add("d_A", "d_B", DeviceFlowRules.KindMedia, 500);
        meter.Add("d_A", "d_B", DeviceFlowRules.KindDesk, 70);
        meter.Add("d_B", "d_A", DeviceFlowRules.KindMedia, 9);
        meter.Add("d_A", "d_A", DeviceFlowRules.KindMedia, 1_000);
        meter.Add(null, "d_B", DeviceFlowRules.KindMedia, 1_000);
        meter.Add("d_A", "", DeviceFlowRules.KindMedia, 1_000);
        meter.Add("d_A", "d_B", DeviceFlowRules.KindExec, 0);
        meter.Take().Should().BeEquivalentTo(new[]
        {
            ("d_A", "d_B", DeviceFlowRules.KindMedia, 1_500L),
            ("d_A", "d_B", DeviceFlowRules.KindDesk, 70L),
            ("d_B", "d_A", DeviceFlowRules.KindMedia, 9L),
        });
        meter.Take().Should().BeEmpty("取完歸零");

        for (var i = 0; i < PeerFlowMeter.MaxKeys + 40; i++)
            meter.Add("d_A", "d_" + i, DeviceFlowRules.KindMedia, 10);
        meter.Add("d_A", "d_0", DeviceFlowRules.KindMedia, 5);
        var capped = meter.Take();
        capped.Should().HaveCount(PeerFlowMeter.MaxKeys, "超過上限的不記");
        capped.Single(p => p.To == "d_0").Bytes.Should().Be(15, "已經在記的照樣累加");
    }

    [Fact]
    public void 遠端桌面封包的大小_只走訪不序列化_大約是JSON的長度()
    {
        PeerFlowMeter.EstimateBytes(null).Should().Be(0);
        var packet = new JObject { ["t"] = "frame", ["seq"] = 12, ["tiles"] = new JArray(new JObject { ["x"] = 0, ["y"] = 64, ["data"] = new string('A', 20_000) }) };
        var real = packet.ToString(Newtonsoft.Json.Formatting.None).Length;
        PeerFlowMeter.EstimateBytes(packet).Should().BeInRange(real - 64, real + 64);
    }

    [Fact]
    public async Task 轉送_資料流_沒人看不算_回來第一次只歸零_有傳輸每秒一份_停了發一次空的_自己的StatsUpdate不算()
    {
        var clock = new StepClock();
        var board = new DeviceStatsBoard(clock);
        var registry = new ConnectionRegistry();
        var sender = new RecordingDeviceSender();
        var traffic = new LinkTraffic();
        var meter = new PeerFlowMeter();
        var fanout = new DeviceStatsFanout(board, registry, sender, new HubStatsSampler(NullLogger<HubStatsSampler>.Instance), clock, NullLogger<DeviceStatsFanout>.Instance,
            traffic: traffic, peerFlows: meter);
        var watcher = Connect(registry, "cW", SyncIds.NewDeviceId());
        var other = Connect(registry, "cA", SyncIds.NewDeviceId());
        var linkW = traffic.Open();
        linkW.Owner = watcher.DeviceId;
        var linkA = traffic.Open();
        linkA.Owner = other.DeviceId;
        List<StatsUpdate> Updates() => sender.All.Where(s => s.Method == DeviceHubMethods.StatsUpdate).Select(s => (StatsUpdate)s.Message).ToList();

        // 沒人在看：不算
        linkA.AddUp(5_000_000);
        board.Publish(other.ConnectionId, other.DeviceId, Sample, watch: false);
        await fanout.RunOnceAsync(CancellationToken.None);
        board.Published!.Flows.Should().BeNull();
        Updates().Should().BeEmpty();

        // 開始看（t=0）：沒人看的期間累積的只歸零，不當成一大筆流量
        board.Publish(watcher.ConnectionId, watcher.DeviceId, Sample, watch: true);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates().Should().ContainSingle().Which.Flows.Should().BeNull();

        // 不到 1 秒不算
        clock.Advance(500);
        linkA.AddUp(300_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates().Should().HaveCount(1);

        // t=1 秒：有傳輸就發一份（主機還不到取樣的時候、看板也沒變）
        clock.Advance(500);
        linkA.AddDown(4_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates().Should().HaveCount(2);
        Updates()[1].Flows.Should().BeEquivalentTo(new FlowStats([new LinkFlow(other.DeviceId, 300_000, 4_000)], []), "在看的那台只收了自己的 StatsUpdate：不列");
        DeviceFlowRules.Check(Updates()[1].Flows).Should().BeNull();

        // t=2 秒：在看的那台的連線上真的傳了上一則 StatsUpdate（更早那一則的扣除已經在上一次計算用掉），加上轉送來的 2 MB（另一台 → 它）
        var own = (long)StatsWireSize.Estimate(Updates()[1], compressed: false);
        own.Should().BeGreaterThan(DeviceFlowRules.MinRate, "不扣的話這台會被列出來：這項檢查才有意義");
        linkW.AddDown(own + 2_000_000);
        linkA.AddUp(2_000_000);
        meter.Add(other.DeviceId, watcher.DeviceId, DeviceFlowRules.KindMedia, 2_000_000);
        clock.Advance(1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates().Should().HaveCount(3);
        var busy = Updates()[2].Flows!;
        busy.Links.Should().BeEquivalentTo(new[] { new LinkFlow(other.DeviceId, 2_000_000, 0), new LinkFlow(watcher.DeviceId, 0, 2_000_000) }, "StatsUpdate 自己的位元組剛好扣掉");
        busy.Links.Select(l => l.DeviceId).Should().BeInAscendingOrder(StringComparer.Ordinal);
        busy.Peers.Should().Equal(new PeerFlow(other.DeviceId, watcher.DeviceId, 2_000_000, DeviceFlowRules.KindMedia));

        // t=3 秒：傳輸停了（連線上只有上一則 StatsUpdate）：發一次空的讓面板停下來
        linkW.AddDown(StatsWireSize.Estimate(Updates()[2], compressed: false));
        clock.Advance(1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates().Should().HaveCount(4);
        Updates()[3].Flows.Should().BeNull();

        // t=4 秒：主機重新取樣的那一份；t=5 秒：沒有傳輸、什麼都沒變，不多發
        clock.Advance(1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates().Should().HaveCount(5);
        Updates()[4].Flows.Should().BeNull();
        clock.Advance(1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates().Should().HaveCount(5, "沒有傳輸時不多發");

        // 兩次計算隔太久（迴圈被卡住）：只歸零
        linkA.AddUp(8_000_000);
        clock.Advance(DeviceFlowRules.MaxSampleGapMs + 1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates()[^1].Flows.Should().BeNull();

        // 不看了再回來：中間累積的不算，之後的照算
        board.Publish(watcher.ConnectionId, watcher.DeviceId, Sample, watch: false);
        linkA.AddUp(9_000_000);
        clock.Advance(1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        board.Published!.Flows.Should().BeNull();
        clock.Advance(1_000);
        board.Publish(watcher.ConnectionId, watcher.DeviceId, Sample, watch: true);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates()[^1].Flows.Should().BeNull("回來之後的第一次只歸零");
        linkA.AddUp(100_000);
        clock.Advance(1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates()[^1].Flows!.Links.Should().Equal(new LinkFlow(other.DeviceId, 100_000, 0));

        // 離線的電腦不列（連線關閉時留在名下的量）
        linkA.AddUp(700_000);
        traffic.Close(linkA);
        registry.Remove(other.ConnectionId);
        board.Remove(other.ConnectionId);
        clock.Advance(1_000);
        await fanout.RunOnceAsync(CancellationToken.None);
        Updates()[^1].Flows.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 真的連線_電腦傳的量算得到_經伺服器轉送的記成電腦之間_面板自己的回報不算_停了回到沒有(bool deflate)
    {
        await using var host = await HubTestHost.StartAsync(kestrel: true);
        using var a = await TestDevice.AddAsync(host, "電腦甲");
        using var b = await TestDevice.AddAsync(host, "電腦乙");
        var (ca, seenA) = await DeviceHubClient.ConnectKestrelAsync(host, a.Token, deflate);
        await using var closeA = ca;
        var (cb, seenB) = await DeviceHubClient.ConnectKestrelAsync(host, b.Token, deflate);
        await using var closeB = cb;
        string[] features = [DeviceFeatureRules.Stat1, DeviceFeatureRules.Exec1];
        await ca.HandshakeAsync(a, HandshakeRules.SpkiSha256(seenA), features: features);
        await cb.HandshakeAsync(b, HandshakeRules.SpkiSha256(seenB), features: features);
        host.Services.GetRequiredService<LinkTraffic>().LiveCount.Should().BeGreaterThanOrEqualTo(2, "每條連線都在計數");
        var registry = host.Services.GetRequiredService<ConnectionRegistry>();
        foreach (var device in new[] { a, b })
            registry.ConnectionsOf(device.Id).Should().OnlyContain(c => c.Compressed == deflate, "伺服器知道這條連線有沒有壓縮");

        // 乙開著面板；甲有一個乙下的遠端指令在跑（輸出經伺服器轉給乙）
        var cid = SyncIds.NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        host.Services.GetRequiredService<ExecRelays>().Register(cid, b.Id, SyncIds.NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), a.Id, 60);
        await ca.Connection.InvokeAsync<StatsPublishResult>(DeviceHubMethods.StatsPublish, new StatsPublish(Sample, Watch: false));
        await cb.Connection.InvokeAsync<StatsPublishResult>(DeviceHubMethods.StatsPublish, new StatsPublish(Sample, Watch: true));
        await cb.WaitForAsync<StatsUpdate>(u => u.Devices.Count == 2, 10_000);

        using var stop = new CancellationTokenSource();
        // 壓不下去的字：量到的是線上真的傳的量
        var text = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(22_000));
        var pump = Task.Run(async () =>
        {
            for (var seq = 1L; !stop.IsCancellationRequested; seq++)
            {
                await ca.Connection.InvokeAsync<ExecOutputResult>(DeviceHubMethods.ExecOutput, new ExecChunk(cid, seq, RemoteExecRules.KindOut, text));
                await Task.Delay(100);
            }
        });
        StatsUpdate busy;
        try
        {
            busy = await cb.WaitForAsync<StatsUpdate>(
                u => u.Flows is { } f && f.Peers.Count > 0 && f.Links.Any(l => l.DeviceId == a.Id && l.Up >= 100_000) && f.Links.Any(l => l.DeviceId == b.Id && l.Down >= 100_000), 20_000);
        }
        finally
        {
            stop.Cancel();
            await pump;
        }

        var flows = busy.Flows!;
        DeviceFlowRules.Check(flows).Should().BeNull();
        flows.Links.Single(l => l.DeviceId == a.Id).Up.Should().BeLessThan(1_000_000, "量到的是連線上真的傳的量：每 0.1 秒一段 3 萬字，最多每秒 30 萬出頭");
        flows.Links.Single(l => l.DeviceId == b.Id).Down.Should().BeLessThan(1_000_000);
        flows.Links.Single(l => l.DeviceId == b.Id).Up.Should().Be(0, "乙只送了狀態回報");
        var peer = flows.Peers.Should().ContainSingle().Subject;
        (peer.From, peer.To, peer.Kind).Should().Be((a.Id, b.Id, DeviceFlowRules.KindExec));
        peer.Rate.Should().BeInRange(50_000, 1_000_000);

        // 停了：收到一份沒有資料流的
        await cb.WaitForAsync<StatsUpdate>(u => u.Flows is null, 20_000);

        // 面板自己的往來（乙每秒回報一次、每一份 StatsUpdate 都送給乙）不算流量
        var quietUntil = Environment.TickCount64 + 3_500;
        while (Environment.TickCount64 < quietUntil)
        {
            await cb.Connection.InvokeAsync<StatsPublishResult>(DeviceHubMethods.StatsPublish, new StatsPublish(Sample with { Cpu = Random.Shared.Next(1, 90) }, Watch: true));
            await Task.Delay(1_050);
        }
        var later = new List<StatsUpdate>();
        while (cb.Received.Reader.TryRead(out var message))
        {
            if (message is StatsUpdate update)
                later.Add(update);
        }
        later.Should().NotBeEmpty("乙的回報讓看板一直有新的一份");
        later.Should().OnlyContain(u => u.Flows == null, "只有面板自己的狀態往來時要是靜止的");
    }

    [Fact]
    public async Task 瀏覽器的deviceStats帶flows_沒有傳輸是null_有的時候是每秒的量()
    {
        await using var host = await HubTestHost.StartAsync();
        using var a = await TestDevice.AddAsync(host, "電腦甲");
        using var b = await TestDevice.AddAsync(host, "電腦乙");
        await using var ca = await DeviceHubClient.ConnectAsync(host, a.Token);
        await using var cb = await DeviceHubClient.ConnectAsync(host, b.Token);
        var observed = DeviceHubClient.ObservedSpki(host);
        await ca.HandshakeAsync(a, observed, features: [DeviceFeatureRules.Stat1]);
        await cb.HandshakeAsync(b, observed, features: [DeviceFeatureRules.Stat1]);
        await ca.Connection.InvokeAsync<StatsPublishResult>(DeviceHubMethods.StatsPublish, new StatsPublish(Sample, Watch: false));

        await using var owner = await LoginAndConnectAsync(host);
        await owner.Hub.ReadyAsync();
        (await owner.Hub.CmdAsync(new { cmd = "monitor", on = true }))["accepted"]!.Value<bool>().Should().BeTrue();
        var idle = await owner.Hub.WaitForAsync("deviceStats", m => m["devices"] is JArray { Count: 1 }, 10_000);
        idle.Should().ContainKey("flows");
        idle["flows"]!.Type.Should().Be(JTokenType.Null, "沒有傳輸");

        // 測試主機沒有真的連線層：直接把量放進計數與轉送量（轉送迴圈每秒取用一次）
        var traffic = host.Services.GetRequiredService<LinkTraffic>();
        var meter = host.Services.GetRequiredService<PeerFlowMeter>();
        var link = traffic.Open();
        link.Owner = a.Id;
        using var stop = new CancellationTokenSource();
        var pump = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                link.AddUp(200_000);
                meter.Add(a.Id, b.Id, DeviceFlowRules.KindMedia, 150_000);
                await Task.Delay(100);
            }
        });
        JObject busy;
        try
        {
            busy = await owner.Hub.WaitForAsync("deviceStats", m => m["flows"] is JObject, 20_000);
        }
        finally
        {
            stop.Cancel();
            await pump;
        }

        var flows = (JObject)busy["flows"]!;
        var one = (JObject)((JArray)flows["links"]!).Should().ContainSingle().Subject;
        one.Value<string>("id").Should().Be(a.Id);
        one.Value<long>("up").Should().BeGreaterThan(100_000);
        one.Value<long>("down").Should().Be(0);
        var peer = (JObject)((JArray)flows["peers"]!).Should().ContainSingle().Subject;
        (peer.Value<string>("from"), peer.Value<string>("to"), peer.Value<string>("kind")).Should().Be((a.Id, b.Id, DeviceFlowRules.KindMedia));
        peer.Value<long>("rate").Should().BeGreaterThan(100_000);

        await owner.Hub.WaitForAsync("deviceStats", m => m["flows"]!.Type == JTokenType.Null, 20_000);
        traffic.Close(link);
    }

    private static DeviceConnection Connect(ConnectionRegistry registry, string connectionId, string deviceId)
    {
        var connection = new DeviceConnection(connectionId, deviceId, () => { }, new UpstreamContext(deviceId, null, null), [DeviceFeatureRules.Stat1]);
        registry.Add(connection, 0);
        registry.MarkProven(connection);
        return connection;
    }

    private sealed class Duplex(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input { get; } = input;

        public PipeWriter Output { get; } = output;
    }

    /// <summary>單調時鐘一毫秒一格、手動前進（看板與轉送只用 GetTimestamp）</summary>
    private sealed class StepClock : TimeProvider
    {
        private long now = 1_000_000;

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Interlocked.Read(ref now);

        public void Advance(long ms) => Interlocked.Add(ref now, ms);
    }
}
