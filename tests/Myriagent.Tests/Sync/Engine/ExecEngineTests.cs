using Myriagent.Remote;
using Myriagent.Sync;
using Myriagent.Tests.Sync.Fakes;

namespace Myriagent.Tests.Sync.Engine;

/// <summary>
/// 遠端執行指令的引擎（sync-protocol 14.11）：宿主接得住才宣告 exec1（跟著 cmd1、peer1）；輸出依序以 ExecOutput 送、回 keep false 就請宿主停止；
/// 斷線時沒送出的照順序留到下一條連線；ExecReply、ExecAbort 驗過交給宿主；ExecCancel 在能送時送
/// </summary>
public sealed class ExecEngineTests
{
    private static readonly string Cid = SyncIds.NewUlid(1_760_000_000_000);

    private static FakeCommandPort UseExecPort(EngineHarness h, bool serverExec = true, bool hostExec = true)
    {
        var port = CommandEngineTests.UsePort(h);
        port.ExecSupported = hostExec;
        h.Server.Features = serverExec
            ? [DeviceFeatureRules.Cmd1, DeviceFeatureRules.Peer1, DeviceFeatureRules.Exec1]
            : [DeviceFeatureRules.Cmd1, DeviceFeatureRules.Peer1];
        return port;
    }

    private static ExecChunk Out(long seq, string text) => new(Cid, seq, RemoteExecRules.KindOut, text);

    private static ExecChunk Exit(long seq, int code) => new(Cid, seq, RemoteExecRules.KindExit, null, code);

    [Fact]
    public async Task 宿主接得住才宣告exec1_協商出來時回報能搬()
    {
        await using (var without = new EngineHarness())
        {
            UseExecPort(without, hostExec: false);
            await without.StartAsync();
            without.Server.Hellos.Last().Features.Should().Equal(DeviceFeatureRules.Cmd1, DeviceFeatureRules.Peer1, DeviceFeatureRules.Collab1, DeviceFeatureRules.Xfer1, DeviceFeatureRules.Xfer2, DeviceFeatureRules.Ctl1, DeviceFeatureRules.Lay1);
        }

        await using var h = new EngineHarness();
        var port = UseExecPort(h);
        await h.StartAsync();
        h.Server.Hellos.Last().Features.Should().Equal(DeviceFeatureRules.Cmd1, DeviceFeatureRules.Peer1, DeviceFeatureRules.Exec1, DeviceFeatureRules.Collab1, DeviceFeatureRules.Xfer1, DeviceFeatureRules.Xfer2, DeviceFeatureRules.Ctl1, DeviceFeatureRules.Lay1);
        await CommandEngineTests.WaitUntilAsync(() => port.ExecLive.Count > 0, "回報能搬");
        port.ExecLive.Should().Equal(true);
    }

    [Fact]
    public async Task 輸出依序送_keep_false時請宿主停止()
    {
        await using var h = new EngineHarness();
        var port = UseExecPort(h);
        h.Server.ExecOutputResponder = c => new ExecOutputResult(c.Seq < 2);
        await h.StartAsync();

        for (var i = 0; i < 3; i++)
            h.Engine.SubmitExecOutput(Out(i, "第 " + i + " 段"));
        h.Engine.SubmitExecOutput(Exit(3, 0));
        await CommandEngineTests.WaitUntilAsync(() => h.Server.ExecOutputs.Count == 4, "四段都送了");
        await h.IdleAsync();

        h.Server.ExecOutputs.Select(c => c.Seq).Should().Equal(0, 1, 2, 3);
        port.ExecAborts.Should().Equal((Cid, true));
    }

    [Fact]
    public async Task 斷線時沒送出的照順序補送_送到一半的再送一次()
    {
        await using var h = new EngineHarness();
        UseExecPort(h);
        await h.StartAsync();
        h.Engine.SubmitExecOutput(Out(0, "a"));
        await CommandEngineTests.WaitUntilAsync(() => h.Server.ExecOutputs.Count == 1, "第一段送了");

        // 第 1 段送到一半連線斷了（伺服器重新啟動）
        h.Server.ExecOutputResponder = c =>
        {
            h.Server.ExecOutputResponder = null;
            h.Server.Current!.Drop();
            throw new IOException("連線斷了");
        };
        h.Engine.SubmitExecOutput(Out(1, "b"));
        await h.IdleAsync();
        h.Engine.SubmitExecOutput(Out(2, "c"));
        h.Engine.SubmitExecOutput(Exit(3, 0));
        await h.IdleAsync();
        h.Server.ExecOutputs.Should().HaveCount(1, "還沒連上");

        await h.AdvanceAsync(1);
        (await h.StateAsync()).Should().Be(SyncEngineState.Live);
        await CommandEngineTests.WaitUntilAsync(() => h.Server.ExecOutputs.Count == 4, "連上之後補送");
        await h.IdleAsync();
        h.Server.ExecOutputs.Select(c => c.Seq).Should().Equal(0, 1, 2, 3);
    }

    [Fact]
    public async Task 斷線太久_留著的輸出有上限_先丟最舊的_結束碼一定留著()
    {
        await using var h = new EngineHarness();
        UseExecPort(h);
        await h.StartAsync();
        h.Server.Current!.Drop();
        await h.IdleAsync();
        h.Engine.SubmitExecOutput(Exit(0, 9));
        var text = new string('x', RemoteExecRules.MaxChunkChars);
        var count = (SyncEngine.MaxOfflineChars / text.Length) + 10;
        for (var i = 1; i <= count; i++)
            h.Engine.SubmitExecOutput(Out(i, text));
        await h.IdleAsync();
        await h.AdvanceAsync(1);
        await CommandEngineTests.WaitUntilAsync(() => h.Server.ExecOutputs.LastOrDefault()?.Seq == count, "補送到最後一段");
        var seqs = h.Server.ExecOutputs.Select(c => c.Seq).ToList();
        seqs[0].Should().Be(0, "結束碼不丟");
        seqs[1].Should().Be(11, "最舊的輸出丟掉");
        h.Server.ExecOutputs.Sum(c => c.Text?.Length ?? 0).Should().BeLessThanOrEqualTo(SyncEngine.MaxOfflineChars);
    }

    [Fact]
    public async Task 伺服器沒有exec1_不送()
    {
        await using var h = new EngineHarness();
        var port = UseExecPort(h, serverExec: false);
        await h.StartAsync();

        h.Engine.SubmitExecOutput(Out(0, "x"));
        h.Engine.SubmitExecOutput(Exit(1, 0));
        h.Engine.SubmitExecCancel(Cid);
        await h.IdleAsync();
        h.Server.ExecOutputs.Should().BeEmpty();
        h.Server.ExecCancels.Should().BeEmpty();
        port.ExecLive.Should().BeEmpty("一直是不能搬，值沒變就不回報");
    }

    [Fact]
    public async Task 能送時送ExecCancel()
    {
        await using var h = new EngineHarness();
        UseExecPort(h);
        await h.StartAsync();
        h.Engine.SubmitExecCancel(Cid);
        await CommandEngineTests.WaitUntilAsync(() => !h.Server.ExecCancels.IsEmpty, "送出停止要求");
        h.Server.ExecCancels.Single().CommandId.Should().Be(Cid);
    }

    /// <summary>以前沒連上就算了：斷線時按停止，那台的指令照跑到自己的時限（2027-01-01）</summary>
    [Fact]
    public async Task 沒連上時的停止要求留著_連上就送_送過的不再送()
    {
        await using var h = new EngineHarness();
        UseExecPort(h);
        await h.StartAsync();
        h.Server.Current!.Drop();
        await h.IdleAsync();
        h.Engine.SubmitExecCancel(Cid);
        h.Engine.SubmitExecCancel(Cid);
        await h.IdleAsync();
        h.Server.ExecCancels.Should().BeEmpty("還沒連上");

        await h.AdvanceAsync(1);
        await CommandEngineTests.WaitUntilAsync(() => !h.Server.ExecCancels.IsEmpty, "連上之後送");
        await h.IdleAsync();
        h.Server.ExecCancels.Should().ContainSingle().Which.CommandId.Should().Be(Cid);

        h.Server.Current!.Drop();
        await h.IdleAsync();
        for (var i = 0; i < 10 && await h.StateAsync() != SyncEngineState.Live; i++)
            await h.AdvanceAsync(1);
        (await h.StateAsync()).Should().Be(SyncEngineState.Live);
        await h.IdleAsync();
        h.Server.ExecCancels.Should().ContainSingle("伺服器收下了");
    }

    [Fact]
    public async Task ExecReply與ExecAbort交給宿主_格式不合格的略過()
    {
        await using var h = new EngineHarness();
        var port = UseExecPort(h);
        await h.StartAsync();
        var session = h.Server.Current!;

        var good = Out(0, "hi");
        session.Events.OnExecReply(good);
        session.Events.OnExecReply(new ExecChunk("bad", 0, RemoteExecRules.KindOut, "hi"));
        session.Events.OnExecReply(new ExecChunk(Cid, 0, "weird", "hi"));
        session.Events.OnExecAbort(new ExecAbort(Cid));
        session.Events.OnExecAbort(new ExecAbort("bad"));
        await h.IdleAsync();

        port.ExecReplies.Should().ContainSingle().Which.Should().BeSameAs(good);
        port.ExecAborts.Should().Equal((Cid, false));
    }
}
