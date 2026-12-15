using System.Collections.Concurrent;
using Myriagent.Sync;

namespace Myriagent.Tests.Sync.Fakes;

/// <summary>假伺服器的已讀（read1，sync-protocol 14.23）：記下裝置送來的</summary>
internal sealed partial class FakeSyncServer
{
    public ConcurrentQueue<ConversationReadPublish> ReadPublishes { get; } = new();

    internal sealed partial class FakeSession
    {
        public Task ConversationReadPublishAsync(ConversationReadPublish p, CancellationToken ct) => Call(nameof(DeviceHubMethods.ConversationReadPublish), ct, () =>
        {
            RequireProven();
            server.ReadPublishes.Enqueue(p);
            return true;
        });
    }
}
