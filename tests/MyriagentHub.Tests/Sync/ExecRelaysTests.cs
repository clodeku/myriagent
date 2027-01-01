using Myriagent.Remote;
using Myriagent.Sync;
using MyriagentHub.Hosting;
using MyriagentHub.Realtime;
using MyriagentHub.Sync;
using MyriagentHub.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace MyriagentHub.Tests.Sync;

/// <summary>
/// 遠端執行指令的串流轉送（docs/sync-protocol.md 14.11，exec1）：只收登記的目標電腦送來的段落，commandId 換成發起時的轉給發起電腦最新的 exec1 連線；
/// 發起電腦連不上超過上限、不認得的 cid、過期都回 keep false；結束碼轉送之後忘掉；停止要求只認發起的電腦下的
/// </summary>
public sealed class ExecRelaysTests
{
    private const string Origin = "d_01J9QZ3K8M5R7T2V4W6X8Y0AAA";

    private const string Target = "d_01J9QZ3K8M5R7T2V4W6X8Y0BBB";

    private const string Other = "d_01J9QZ3K8M5R7T2V4W6X8Y0CCC";

    private const string Cid = "01J9QZ3K8M5R7T2V4W6X8Y0C1D";

    private const string OriginCommandId = "01J9QZ3K8M5R7T2V4W6X8Y0A1G";

    private static readonly string[] Exec = [DeviceFeatureRules.Cmd1, DeviceFeatureRules.Peer1, DeviceFeatureRules.Exec1];

    private readonly ConnectionRegistry registry = new();

    private readonly RecordingDeviceSender sender = new();

    private readonly ManualTimeProvider clock = new();

    private readonly ExecRelays relays;

    public ExecRelaysTests() => relays = new ExecRelays(registry, sender, clock, NullLogger<ExecRelays>.Instance);

    private DeviceConnection Connect(string connectionId, string deviceId, IReadOnlyList<string>? features = null, bool prove = true)
    {
        var connection = new DeviceConnection(connectionId, deviceId, () => { }, new UpstreamContext(deviceId, null, null), features ?? Exec);
        registry.Add(connection, clock.NowMs);
        if (prove)
            registry.MarkProven(connection);
        return connection;
    }

    private static ExecChunk Out(long seq) => new(Cid, seq, RemoteExecRules.KindOut, "第 " + seq + " 段");

    [Fact]
    public async Task 目標的段落換成發起時的commandId_轉給發起電腦最新的連線_結束碼之後忘掉()
    {
        Connect("origin-old", Origin);
        Connect("origin-new", Origin);
        Connect("origin-no-exec", Origin, [DeviceFeatureRules.Cmd1, DeviceFeatureRules.Peer1]);
        var target = Connect("target", Target);
        relays.Register(Cid, Origin, OriginCommandId, Target, 60);

        (await relays.ReceiveOutputAsync(target, Out(0), CancellationToken.None)).Keep.Should().BeTrue();
        (await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, 1, RemoteExecRules.KindExit, null, 0), CancellationToken.None)).Keep.Should().BeTrue();

        var replies = sender.All.Where(s => s.Method == DeviceHubMethods.ExecReply).ToList();
        replies.Select(r => r.ConnectionId).Should().Equal("origin-new", "origin-new");
        replies.Select(r => ((ExecChunk)r.Message).CommandId).Should().AllBe(OriginCommandId);
        ((ExecChunk)replies[0].Message).Text.Should().Be("第 0 段");
        relays.Count.Should().Be(0, "結束碼轉送之後忘掉");
        (await relays.ReceiveOutputAsync(target, Out(2), CancellationToken.None)).Keep.Should().BeFalse("之後到的不認得");
    }

    [Fact]
    public async Task 只收目標電腦的_沒證明或沒有exec1的連線一律不收_格式不合格的丟掉()
    {
        Connect("origin", Origin);
        var target = Connect("target", Target);
        var other = Connect("other", Other);
        var unproven = Connect("target-unproven", Target, prove: false);
        var oldTarget = Connect("target-old", Target, [DeviceFeatureRules.Cmd1]);
        relays.Register(Cid, Origin, OriginCommandId, Target, 60);

        (await relays.ReceiveOutputAsync(other, Out(0), CancellationToken.None)).Keep.Should().BeFalse("不是這個指令的目標");
        (await relays.ReceiveOutputAsync(unproven, Out(0), CancellationToken.None)).Keep.Should().BeFalse();
        (await relays.ReceiveOutputAsync(oldTarget, Out(0), CancellationToken.None)).Keep.Should().BeFalse();
        (await relays.ReceiveOutputAsync(null, Out(0), CancellationToken.None)).Keep.Should().BeFalse();
        (await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, 0, "weird", "x"), CancellationToken.None)).Keep.Should().BeTrue("格式不合格只丟這一段");
        sender.All.Should().BeEmpty();
        relays.Count.Should().Be(1);
    }

    [Fact]
    public async Task 發起電腦連不上太久_請目標停止()
    {
        var origin = Connect("origin", Origin);
        var target = Connect("target", Target);
        relays.Register(Cid, Origin, OriginCommandId, Target, 3600);
        registry.Remove(origin.ConnectionId);

        (await relays.ReceiveOutputAsync(target, Out(0), CancellationToken.None)).Keep.Should().BeTrue("剛斷線：留著、等它回來");
        clock.Advance(RemoteExecRules.OriginLostLimit - TimeSpan.FromSeconds(1));
        (await relays.ReceiveOutputAsync(target, Out(1), CancellationToken.None)).Keep.Should().BeTrue();

        Connect("origin-back", Origin);
        (await relays.ReceiveOutputAsync(target, Out(2), CancellationToken.None)).Keep.Should().BeTrue();
        sender.All.Select(s => s.ConnectionId).Should().AllBe("origin-back");
        sender.All.Select(s => ((ExecChunk)s.Message).Seq).Should().Equal(0L, 1L, 2L);

        registry.Remove("origin-back");
        (await relays.ReceiveOutputAsync(target, Out(3), CancellationToken.None)).Keep.Should().BeTrue("回來過一次：重新計時");
        clock.Advance(RemoteExecRules.OriginLostLimit);
        (await relays.ReceiveOutputAsync(target, Out(4), CancellationToken.None)).Keep.Should().BeFalse("連不上超過上限");
        relays.Count.Should().Be(0);
    }

    [Fact]
    public async Task 發起電腦不在時的輸出留著_連回來就補送_不必等下一段()
    {
        await relays.StartAsync(CancellationToken.None);
        var target = Connect("target", Target);
        relays.Register(Cid, Origin, OriginCommandId, Target, 3600);
        await relays.ReceiveOutputAsync(target, Out(0), CancellationToken.None);
        await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, 1, RemoteExecRules.KindExit, null, 7), CancellationToken.None);
        sender.All.Should().BeEmpty();
        relays.Count.Should().Be(1, "結束碼還沒送到：登記留著");

        Connect("other", Other);
        Connect("origin-back", Origin);
        sender.All.Should().BeEmpty("等它處理完交握才送");
        clock.Advance(ExecRelays.ResumeDelay);

        await WaitUntilAsync(() => relays.Count == 0);
        sender.All.Select(s => s.ConnectionId).Should().Equal("origin-back", "origin-back");
        var chunks = sender.All.Select(s => (ExecChunk)s.Message).ToList();
        chunks.Select(c => c.Seq).Should().Equal(0L, 1L);
        chunks.Should().OnlyContain(c => c.CommandId == OriginCommandId);
        chunks[1].ExitCode.Should().Be(7);
        await relays.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// 剛連上的電腦還在交握：0.2.171 以前的桌面這時收到 ExecReply 會丟例外斷線、那一段就不見了。以前只有「連上時補送」那條路會等，
    /// 這段空窗裡剛好有新的輸出到，積著的就連同結束碼一次送出去（2027-01-01 審查時發現）
    /// </summary>
    [Fact]
    public async Task 剛連上的先不送_這段期間到的新輸出也等_之後照順序送()
    {
        await relays.StartAsync(CancellationToken.None);
        var target = Connect("target", Target);
        clock.Advance(ExecRelays.ResumeDelay);
        relays.Register(Cid, Origin, OriginCommandId, Target, 3600);
        await relays.ReceiveOutputAsync(target, Out(0), CancellationToken.None);
        clock.Advance(RemoteExecRules.OriginLostLimit - TimeSpan.FromSeconds(1));
        Connect("origin", Origin);
        clock.Advance(TimeSpan.FromSeconds(2));
        (await relays.ReceiveOutputAsync(target, Out(1), CancellationToken.None)).Keep.Should().BeTrue("已經連上了：不算離線太久");
        sender.All.Should().BeEmpty("交握還沒完成");

        clock.Advance(ExecRelays.ResumeDelay);
        await WaitUntilAsync(() => sender.All.Count == 2);
        sender.All.Select(s => ((ExecChunk)s.Message).Seq).Should().Equal(0L, 1L);
        await relays.StopAsync(CancellationToken.None);
    }

    /// <summary>送進去的連線其實已經斷了（電腦睡眠、正在換版）：伺服器看不出來，少了結束碼發起的一方要空等到時限</summary>
    [Fact]
    public async Task 結束碼送出後發起的電腦又重新連上_再送一次_過了保留時間就忘掉()
    {
        await relays.StartAsync(CancellationToken.None);
        var origin = Connect("origin", Origin);
        var target = Connect("target", Target);
        clock.Advance(ExecRelays.ResumeDelay);
        relays.Register(Cid, Origin, OriginCommandId, Target, 3600);
        await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, 0, RemoteExecRules.KindExit, null, 7), CancellationToken.None);
        await WaitUntilAsync(() => sender.All.Count == 1);
        await WaitUntilAsync(() => relays.Count == 0);
        (await relays.ReceiveOutputAsync(target, Out(1), CancellationToken.None)).Keep.Should().BeFalse();
        (await relays.CancelAsync(origin, new ExecCancel(OriginCommandId), CancellationToken.None)).Found.Should().BeFalse();

        registry.Remove(origin.ConnectionId);
        Connect("origin-2", Origin);
        clock.Advance(ExecRelays.ResumeDelay);
        await WaitUntilAsync(() => sender.All.Count == 2);
        sender.All[1].ConnectionId.Should().Be("origin-2");
        ((ExecChunk)sender.All[1].Message).ExitCode.Should().Be(7);

        clock.Advance(ExecRelays.ExitRetention);
        await Task.Delay(50);
        Connect("origin-3", Origin);
        clock.Advance(ExecRelays.ResumeDelay);
        await Task.Delay(100);
        sender.All.Should().HaveCount(2, "過了保留時間");
        await relays.StopAsync(CancellationToken.None);
    }

    /// <summary>伺服器剛重啟、那台正在重新連線時按停止：以前回「沒有」就算了，指令照跑</summary>
    [Fact]
    public async Task 被操作的電腦不在時的停止要求留著_重新啟動也在_它連上就送()
    {
        var directory = TempDir.Create();
        try
        {
            var paths = new HubPaths(directory);
            var before = new ExecRelays(registry, sender, clock, NullLogger<ExecRelays>.Instance, null, paths);
            await before.StartAsync(CancellationToken.None);
            var origin = Connect("origin", Origin);
            clock.Advance(ExecRelays.ResumeDelay);
            before.Register(Cid, Origin, OriginCommandId, Target, 3600);
            (await before.CancelAsync(origin, new ExecCancel(OriginCommandId), CancellationToken.None)).Found.Should().BeTrue("收下了");
            sender.All.Should().BeEmpty();
            await before.StopAsync(CancellationToken.None);

            var after = new ExecRelays(registry, sender, clock, NullLogger<ExecRelays>.Instance, null, paths);
            await after.StartAsync(CancellationToken.None);
            Connect("target", Target);
            sender.All.Should().BeEmpty("等它處理完交握");
            clock.Advance(ExecRelays.ResumeDelay);
            await WaitUntilAsync(() => sender.All.Count == 1);
            sender.All[0].ConnectionId.Should().Be("target");
            ((ExecAbort)sender.All[0].Message).CommandId.Should().Be(Cid);
            await after.StopAsync(CancellationToken.None);
        }
        finally
        {
            TempDir.TryDelete(directory);
        }
    }

    [Fact]
    public async Task 留著的輸出有上限_先丟最舊的_結束碼一定留著()
    {
        var target = Connect("target", Target);
        relays.Register(Cid, Origin, OriginCommandId, Target, 3600);
        var text = new string('x', RemoteExecRules.MaxChunkChars);
        var count = (ExecRelays.MaxPendingChars / text.Length) + 5;
        for (var i = 0; i < count; i++)
            (await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, i, RemoteExecRules.KindOut, text), CancellationToken.None)).Keep.Should().BeTrue();
        await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, count, RemoteExecRules.KindExit, null, 0), CancellationToken.None);
        await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, count + 1, RemoteExecRules.KindOut, text), CancellationToken.None);

        Connect("origin", Origin);
        await relays.ReceiveOutputAsync(target, new ExecChunk(Cid, count + 2, RemoteExecRules.KindOut, "最後"), CancellationToken.None);
        var seqs = sender.All.Select(s => ((ExecChunk)s.Message).Seq).ToList();
        seqs.Should().BeInAscendingOrder().And.Contain(count, "結束碼不丟");
        seqs[0].Should().BeGreaterThan(0, "最舊的丟掉了");
        sender.All.Sum(s => ((ExecChunk)s.Message).Text?.Length ?? 0).Should().BeLessThanOrEqualTo(ExecRelays.MaxPendingChars);
    }

    [Fact]
    public async Task 伺服器重新啟動後接著轉送_還沒送到的結束碼也留著_過期與壞掉的不讀()
    {
        var directory = TempDir.Create();
        try
        {
            await RestartAsync(new HubPaths(directory));
        }
        finally
        {
            TempDir.TryDelete(directory);
        }
    }

    private async Task RestartAsync(HubPaths paths)
    {
        const string second = "01J9QZ3K8M5R7T2V4W6X8Y0C2D";
        const string expired = "01J9QZ3K8M5R7T2V4W6X8Y0C3D";
        var before = new ExecRelays(registry, sender, clock, NullLogger<ExecRelays>.Instance, null, paths);
        await before.StartAsync(CancellationToken.None);
        before.Register(Cid, Origin, OriginCommandId, Target, 3600);
        before.Register(second, Origin, "01J9QZ3K8M5R7T2V4W6X8Y0A2G", Target, 3600);
        before.Register(expired, Origin, "01J9QZ3K8M5R7T2V4W6X8Y0A3G", Target, 10);
        var target = Connect("target", Target);
        await before.ReceiveOutputAsync(target, new ExecChunk(second, 0, RemoteExecRules.KindOut, "不存檔的輸出"), CancellationToken.None);
        await before.ReceiveOutputAsync(target, new ExecChunk(second, 1, RemoteExecRules.KindExit, null, 3), CancellationToken.None);
        await before.StopAsync(CancellationToken.None);
        File.ReadAllText(before.FilePath!).Should().NotContain("不存檔的輸出");

        clock.Advance(TimeSpan.FromSeconds(10) + RemoteExecRules.RelayGrace);
        var after = new ExecRelays(registry, sender, clock, NullLogger<ExecRelays>.Instance, null, paths);
        await after.StartAsync(CancellationToken.None);
        after.Count.Should().Be(2, "過期的不讀");
        Connect("origin", Origin);
        (await after.ReceiveOutputAsync(target, Out(5), CancellationToken.None)).Keep.Should().BeTrue("重新啟動之前以前會回 false、把指令停掉");
        clock.Advance(ExecRelays.ResumeDelay);
        await WaitUntilAsync(() => after.Count == 1);
        sender.All.Select(s => ((ExecChunk)s.Message)).Should().Contain(c => c.Kind == RemoteExecRules.KindExit && c.ExitCode == 3);
        await after.StopAsync(CancellationToken.None);

        File.WriteAllText(after.FilePath!, "{壞掉");
        var broken = new ExecRelays(registry, sender, clock, NullLogger<ExecRelays>.Instance, null, paths);
        await broken.StartAsync(CancellationToken.None);
        broken.Count.Should().Be(0);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(10);
        condition().Should().BeTrue();
    }

    [Fact]
    public async Task 過期的不轉送()
    {
        Connect("origin", Origin);
        var target = Connect("target", Target);
        relays.Register(Cid, Origin, OriginCommandId, Target, 10);
        clock.Advance(TimeSpan.FromSeconds(10) + RemoteExecRules.RelayGrace);
        (await relays.ReceiveOutputAsync(target, Out(0), CancellationToken.None)).Keep.Should().BeFalse();
        sender.All.Should().BeEmpty();
    }

    [Fact]
    public async Task 停止要求只認發起的電腦_轉成ExecAbort給目標每條exec1連線()
    {
        var origin = Connect("origin", Origin);
        var other = Connect("other", Other);
        Connect("target-1", Target);
        Connect("target-2", Target);
        Connect("target-old", Target, [DeviceFeatureRules.Cmd1]);
        relays.Register(Cid, Origin, OriginCommandId, Target, 60);

        (await relays.CancelAsync(other, new ExecCancel(OriginCommandId), CancellationToken.None)).Found.Should().BeFalse("不是它下的");
        (await relays.CancelAsync(origin, new ExecCancel("01J9QZ3K8M5R7T2V4W6X8Y0ZZZ"), CancellationToken.None)).Found.Should().BeFalse();
        (await relays.CancelAsync(origin, new ExecCancel("bad"), CancellationToken.None)).Found.Should().BeFalse();
        sender.All.Should().BeEmpty();

        (await relays.CancelAsync(origin, new ExecCancel(OriginCommandId), CancellationToken.None)).Found.Should().BeTrue();
        var aborts = sender.All.Where(s => s.Method == DeviceHubMethods.ExecAbort).ToList();
        aborts.Select(a => a.ConnectionId).Should().BeEquivalentTo(["target-1", "target-2"]);
        aborts.Select(a => ((ExecAbort)a.Message).CommandId).Should().AllBe(Cid);
        relays.Count.Should().Be(1, "還要轉送最後的結束碼");
    }

    [Fact]
    public void 登記滿了先丟最舊的()
    {
        for (var i = 0; i < ExecRelays.MaxEntries + 5; i++)
            relays.Register(SyncIds.NewUlid(1_760_000_000_000 + i), Origin, OriginCommandId, Target, 60);
        relays.Count.Should().Be(ExecRelays.MaxEntries);
    }
}
