using System.Collections.Concurrent;
using Myriagent.Sync;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MyriagentHub.Realtime;

/// <summary>
/// 已讀給瀏覽器（read1，sync-protocol 14.23；web-protocol 的 <c>conversationReads</c>）：使用者在某台電腦或某個瀏覽器看過一個對話，
/// 伺服器記的未讀清掉（閘道迴圈裡），擁有者的其他連線收到後停下那個對話的閃爍；連線送過 init 之後另收一份最近看過的
/// （手機在背景時斷線，回來後補上）。協作人不送也不收（未讀只算擁有者的）
/// </summary>
internal sealed partial class BrowserGateway
{
    public const string ConversationReadsType = "conversationReads";

    /// <summary>等迴圈清未讀的（對話 id、看過的時間，Unix 毫秒）：未讀的集合只由迴圈讀寫</summary>
    private readonly ConcurrentQueue<(string Id, long At)> pendingReads = new();

    /// <summary><c>{type:"conversationReads", reads:[{conversationId, ageMs}]}</c></summary>
    internal static ClientOutboxMessage ConversationReadsMessage(IEnumerable<ConversationReadView> reads)
    {
        var list = new JArray(reads.Select(r => new JObject { ["conversationId"] = r.ConversationId, ["ageMs"] = r.AgeMs }));
        return new ClientOutboxMessage(ConversationReadsType, new JObject { ["type"] = ConversationReadsType, ["reads"] = list }.ToString(Formatting.None));
    }

    /// <summary>有人看過一個對話（呼叫 Publish 的執行緒）：排給迴圈清未讀，擁有者的每一條連線（送來的那條除外）入列</summary>
    internal void OnConversationRead(ConversationReadView view, string? origin)
    {
        if (views is not null)
        {
            pendingReads.Enqueue((view.ConversationId, time.GetUtcNow().ToUnixTimeMilliseconds() - view.AgeMs));
            Wake();
        }
        var message = ConversationReadsMessage([view]);
        foreach (var connection in connections.Snapshot())
        {
            if (connection.IsCollaborator || origin == BrowserOrigin(connection.ConnectionId))
                continue;
            SendAfterInit(connection, message);
        }
    }

    /// <summary>
    /// 迴圈：看過的對話清掉未讀。排在這一輪標未讀（<see cref="ApplyUnread"/>）之後：完成的事件與「看過」同一輪到的算看過了；
    /// 看過之後才標的（<see cref="ConversationReadRules.Covers"/>）留著
    /// </summary>
    private void ApplyReads(long nowMs)
    {
        while (pendingReads.TryDequeue(out var read))
        {
            if (Views.Unread is { } unread && unread.Since(read.Id) is { } since && ConversationReadRules.Covers(nowMs - read.At, nowMs - since.At))
                unread.Clear(read.Id);
        }
    }

    /// <summary>init 剛入列（迴圈裡）：擁有者的連線接著收最近看過的（沒有時不送）。溢出要重送 init 時回 true</summary>
    private bool EnqueueConversationReads(BrowserConnection connection, long nowMs)
    {
        if (conversationReads is null || connection.IsCollaborator)
            return false;
        var all = conversationReads.Snapshot();
        return all.Count > 0 && Enqueue(connection, ConversationReadsMessage(all), nowMs).Resync;
    }
}
