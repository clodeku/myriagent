using Myriagent.Sync;
using Microsoft.AspNetCore.SignalR;

namespace MyriagentHub.Realtime;

/// <summary>
/// 裝置 hub 的各電腦即時狀態（sync-protocol 14.8，<c>stat1</c>；服務以方法參數注入，同 DeviceHub.Peer.cs）。型別寫完整名稱：方法和型別同名
/// </summary>
internal sealed partial class DeviceHub
{
    /// <summary>
    /// 裝置 → 伺服器（Invoke，<c>stat1</c>）：這台這一刻的狀態放上看板（只在記憶體），回現在有沒有別人在看。
    /// 連線沒協商出 stat1、內容不合格回 <c>invalid</c>；太密的不收、照樣回 watched（裝置以這次呼叫的往返時間當延遲）
    /// </summary>
    public Myriagent.Sync.StatsPublishResult StatsPublish(Myriagent.Sync.StatsPublish? request, ConnectionRegistry registry, DeviceStatsBoard board,
        LinkTraffic traffic)
    {
        if (registry.Get(Context.ConnectionId) is not { IsProven: true } connection || !connection.Allows(DeviceHubMethods.StatsPublish))
            throw new HubException(SyncErrorCodes.Invalid);
        var problem = request is null ? "沒有內容" : DeviceStatsRules.Check(request.Stats);
        if (request is null || problem is not null)
        {
            log.LogDebug("裝置 {DeviceId} 的 StatsPublish 不合格：{Problem}", connection.DeviceId, problem);
            throw new HubException(SyncErrorCodes.Invalid);
        }
        var outcome = board.Publish(connection.ConnectionId, connection.DeviceId, request.Stats, request.Watch);
        // 這一則回報與它的回應不算這台的流量（資料流：面板自己造成的不算）
        traffic.Discount(connection.DeviceId, StatsPublishBytes(request), StatsResultBytes);
        return new Myriagent.Sync.StatsPublishResult(outcome.Watched);
    }

    /// <summary><c>StatsPublish</c> 的回應在線上大約多少位元組</summary>
    private const int StatsResultBytes = 64 + DeviceFlowRules.FrameOverheadBytes;

    /// <summary>一則 <c>StatsPublish</c> 在線上大約多少位元組（JSON＋SignalR 的外層＋框）；量不出來當 0（不扣）</summary>
    private static int StatsPublishBytes(Myriagent.Sync.StatsPublish request)
    {
        try
        {
            return System.Text.Encoding.UTF8.GetByteCount(SyncJson.Serialize(request)) + 64 + DeviceFlowRules.FrameOverheadBytes;
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
