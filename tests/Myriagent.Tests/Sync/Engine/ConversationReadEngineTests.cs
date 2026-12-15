using System.Collections.Concurrent;
using Myriagent.Sync;
using Myriagent.Tests.Sync.Fakes;

namespace Myriagent.Tests.Sync.Engine;

/// <summary>
/// 已讀的引擎（sync-protocol 14.23）：有 port 才宣告 read1；使用者看過的等 SendDelay 才送、帶「多久以前」；沒有連線時留著、重連後補送；
/// 伺服器送來的驗過格式才交出
/// </summary>
public sealed class ConversationReadEngineTests
{
    private static readonly string A = new('a', 32);

    private static FakeReadPort UsePort(EngineHarness h, bool server = true)
    {
        var port = new FakeReadPort(h.Host);
        h.HostPort = port;
        h.Server.Features = server ? [DeviceFeatureRules.Read1] : [];
        return port;
    }

    [Fact]
    public async Task 看過的等一下才送_斷線時留著_重連後帶著經過的時間補送()
    {
        await using var h = new EngineHarness();
        UsePort(h);
        await h.StartAsync();
        h.Server.Hellos.Last().Features.Should().Equal(DeviceFeatureRules.Read1);

        h.Engine.ConversationRead(A);
        await h.IdleAsync();
        h.Server.ReadPublishes.Should().BeEmpty("等完成事件先上伺服器");
        await h.AdvanceAsync(2);
        await CommandEngineTests.WaitUntilAsync(() => h.Server.ReadPublishes.Count == 1, "滿 SendDelay");
        h.Server.ReadPublishes.Last().ConversationId.Should().Be(A);
        h.Server.ReadPublishes.Last().AgeMs.Should().BeInRange(1_500, 2_000);
        await h.AdvanceAsync(10);
        h.Server.ReadPublishes.Should().HaveCount(1, "送過就不再送");

        var hellos = h.Server.Hellos.Count;
        h.Server.Current!.Drop();
        await h.IdleAsync();
        h.Engine.ConversationRead(A);
        await h.AdvanceAsync(5);
        await CommandEngineTests.WaitUntilAsync(() => h.Server.Hellos.Count > hellos && h.Server.ReadPublishes.Count == 2, "重連後補送");
        h.Server.ReadPublishes.Last().AgeMs.Should().BeGreaterThanOrEqualTo(1_000);
    }

    [Fact]
    public async Task 伺服器沒有read1_不送_沒有port不宣告()
    {
        await using var h = new EngineHarness();
        UsePort(h, server: false);
        await h.StartAsync();
        h.Engine.ConversationRead(A);
        await h.AdvanceAsync(10);
        h.Server.ReadPublishes.Should().BeEmpty();

        await using var bare = new EngineHarness();
        bare.Server.Features = [DeviceFeatureRules.Read1];
        await bare.StartAsync();
        bare.Server.Hellos.Last().Features.Should().BeNull();
    }

    private sealed class FakeReadPort(FakeHostPort inner) : ISyncHostPort, IConversationReadPort
    {
        public ConcurrentQueue<ConversationReadView> Delivered { get; } = new();

        public void DeliverConversationReads(IReadOnlyList<ConversationReadView> reads)
        {
            foreach (var r in reads)
                Delivered.Enqueue(r);
        }

        public long UiAliveAt => inner.UiAliveAt;

        public Task RunOnUiAsync(Action action, CancellationToken ct) => inner.RunOnUiAsync(action, ct);

        public void PublishStatus(SyncStatusSnapshot status) => inner.PublishStatus(status);

        public void PublishPollSnapshot(UsagePollSnapshot snapshot) => inner.PublishPollSnapshot(snapshot);

        public void PingUi() => inner.PingUi();
    }
}
