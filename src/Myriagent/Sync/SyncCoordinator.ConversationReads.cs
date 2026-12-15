namespace Myriagent.Sync;

// 協調者的已讀（sync-protocol 14.23，read1）：使用者在這台看過的對話（ISyncBridge.OnConversationRead）交給引擎；
// 伺服器送來的（別處看過的）回 UI 執行緒交給中樞（舊一代的丟掉）
internal sealed partial class SyncCoordinator
{
    void ISyncBridge.OnConversationRead(string conversationId) => (engine as ISyncEngineConversationReads)?.ConversationRead(conversationId);

    private void OnConversationReads(int gen, IReadOnlyList<ConversationReadView> reads) => host.BeginInvoke(() =>
    {
        if (disposed || gen != Volatile.Read(ref generation))
            return;
        hub.ApplyConversationReads(reads);
    });

    private sealed partial class EnginePort : IConversationReadPort
    {
        public void DeliverConversationReads(IReadOnlyList<ConversationReadView> reads) => owner.OnConversationReads(gen, reads);
    }
}
