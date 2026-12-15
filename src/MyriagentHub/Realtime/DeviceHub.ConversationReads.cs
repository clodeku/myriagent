using Myriagent.Sync;
using MyriagentHub.Sync;
using Microsoft.AspNetCore.SignalR;

namespace MyriagentHub.Realtime;

/// <summary>裝置 hub 的已讀（read1，docs/sync-protocol.md 14.23；服務以方法參數注入，同 DeviceHub.ComposerDrafts.cs）</summary>
internal sealed partial class DeviceHub
{
    /// <summary>
    /// 裝置 → 伺服器（Invoke，<c>read1</c>）：使用者在這台看過這個對話了。連線沒協商出 read1、內容不合格回 <c>invalid</c>（裝置只記錄、不重連）
    /// </summary>
    public Task ConversationReadPublish(Myriagent.Sync.ConversationReadPublish? request, ConnectionRegistry registry, ConversationReadMarks marks)
    {
        if (registry.Get(Context.ConnectionId) is not { IsProven: true } connection || !connection.Allows(DeviceHubMethods.ConversationReadPublish))
            throw new HubException(SyncErrorCodes.Invalid);
        if (ConversationReadRules.CheckPublish(request) is { } problem)
        {
            log.LogDebug("裝置 {DeviceId} 的 ConversationReadPublish 不合格：{Problem}", connection.DeviceId, problem);
            throw new HubException(SyncErrorCodes.Invalid);
        }
        marks.Publish(request!.ConversationId, request.AgeMs, ComposerDraftFanout.DeviceOrigin(connection.ConnectionId));
        return Task.CompletedTask;
    }
}
