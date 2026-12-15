using Myriagent.Sync;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

// 已讀（2026-12-15 使用者回報：在其他電腦看過的對話，這台還一直閃著未讀；sync-protocol 14.23、web-protocol 的 conversationRead／conversationReads）。
// 網頁在使用者點、捲動、打字到一個對話時送 conversationRead，中樞清掉未讀、經同步告訴伺服器；別處看過的從 ApplyConversationReads 進來，
// 看過之前的提醒清掉未讀並要每個視窗停下閃爍，看過之後才發生的照舊。只在 UI 執行緒
internal sealed partial class AgentHub
{
    /// <summary>網頁的 conversationRead：不在這台的、還沒建立的草稿與臨時對話略過；只留這台的對話（localOnly）不告訴伺服器</summary>
    private void ConversationReadCommand(string? conversationId)
    {
        if (conversationId is null || !conversations.TryGetValue(conversationId, out var c) || c.IsDraft || c.Meta.Ephemeral == true)
            return;
        ClearUnread(c);
        if (ConversationIds.ToWire(c.Meta.Id) is { } wire && (c.IsReplica || EffectiveSyncPolicy(c) != ConversationSyncPolicies.LocalOnly))
            sync?.OnConversationRead(wire);
    }

    /// <summary>別處看過的對話（協調者在 UI 執行緒呼叫）：照時間判斷（<see cref="ConversationReadRules.Covers"/>）清掉未讀、停下閃爍</summary>
    internal void ApplyConversationReads(IReadOnlyList<ConversationReadView> reads)
    {
        var covered = new JArray();
        foreach (var read in reads)
        {
            if (FindByWireId(read.ConversationId) is not { } c || c.AttentionAt is not { } at
                || !ConversationReadRules.Covers(read.AgeMs, Environment.TickCount64 - at))
                continue;
            c.AttentionAt = null;
            ClearUnread(c);
            covered.Add(new JObject { ["conversationId"] = c.Meta.Id, ["ageMs"] = 0 });
        }
        if (covered.Count > 0)
            PostToAll(new JObject { ["type"] = "conversationReads", ["reads"] = covered });
    }

    private void ClearUnread(ConversationState c)
    {
        if (!c.Unread)
            return;
        c.Unread = false;
        MarkListDirty();
    }
}
