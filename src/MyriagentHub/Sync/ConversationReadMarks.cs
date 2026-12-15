using System.Collections.Concurrent;
using Myriagent.Sync;
using MyriagentHub.Realtime;

namespace MyriagentHub.Sync;

/// <summary>
/// 每個對話最後一次被使用者看過的時間（read1；docs/sync-protocol.md 14.23）：只在記憶體，給剛連上的電腦與瀏覽器補上斷線期間漏掉的。
/// 以單調時鐘記（<see cref="TimeProvider.GetTimestamp"/>），送出去的是「多久以前」
/// </summary>
internal sealed class ConversationReadMarks(TimeProvider time)
{
    private readonly object gate = new();
    private readonly Dictionary<string, long> marks = new(StringComparer.Ordinal);

    /// <summary>有人看過一個對話（任何執行緒；第二個參數是送來的那條連線的 origin，不送回去）</summary>
    public event Action<ConversationReadView, string?>? Changed;

    /// <summary>記下（格式要先檢查過）：太舊的、比已經記的還早的不要</summary>
    public void Publish(string conversationId, long ageMs, string? origin)
    {
        if (ageMs > ConversationReadRules.MaxAgeMs)
            return;
        var at = time.GetTimestamp() - (long)(ageMs * (time.TimestampFrequency / 1000.0));
        lock (gate)
        {
            if (marks.TryGetValue(conversationId, out var known) && known >= at)
                return;
            marks[conversationId] = at;
            if (marks.Count > ConversationReadRules.MaxReads)
                marks.Remove(marks.MinBy(m => m.Value).Key);
        }
        Changed?.Invoke(new ConversationReadView(conversationId, ageMs), origin);
    }

    /// <summary>最近看過的（太舊的順便丟掉）</summary>
    public IReadOnlyList<ConversationReadView> Snapshot()
    {
        lock (gate)
        {
            var views = new List<ConversationReadView>(marks.Count);
            foreach (var (id, at) in marks.ToList())
            {
                var age = (long)time.GetElapsedTime(at).TotalMilliseconds;
                if (age > ConversationReadRules.MaxAgeMs)
                    marks.Remove(id);
                else
                    views.Add(new ConversationReadView(id, Math.Max(0, age)));
            }
            return views;
        }
    }
}

/// <summary>
/// 已讀給桌面的轉送（read1）：協商出 read1 的已證明連線（只更新的除外）在證明完成 <see cref="ConversationReadRules.FirstSendDelay"/> 之後
/// 收一份最近看過的，之後每次有人看過就收那一則（送來的那條連線不送回去）。重複收到沒有關係（收的一方照時間判斷），所以不排隊
/// </summary>
internal sealed class ConversationReadFanout(
    ConversationReadMarks marks,
    ConnectionRegistry registry,
    IDeviceMessageSender sender,
    TimeProvider time,
    ILogger<ConversationReadFanout> log) : IHostedService
{
    private readonly ConcurrentDictionary<string, DeviceConnection> targets = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        marks.Changed += OnChanged;
        registry.ConnectionProven += OnConnectionProven;
        registry.ConnectionRemoved += OnConnectionRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        marks.Changed -= OnChanged;
        registry.ConnectionProven -= OnConnectionProven;
        registry.ConnectionRemoved -= OnConnectionRemoved;
        stopping.Cancel();
        return Task.CompletedTask;
    }

    private void OnConnectionProven(DeviceConnection connection)
    {
        if (connection.UpdateOnly || !connection.Allows(DeviceHubMethods.ConversationReadUpdate))
            return;
        _ = SendFirstAsync(connection);
    }

    private void OnConnectionRemoved(DeviceConnection connection) =>
        targets.TryRemove(new KeyValuePair<string, DeviceConnection>(connection.ConnectionId, connection));

    private void OnChanged(ConversationReadView view, string? origin)
    {
        foreach (var target in targets.Values)
        {
            if (origin != ComposerDraftFanout.DeviceOrigin(target.ConnectionId))
                _ = SendAsync(target, new ConversationReadUpdate([view]));
        }
    }

    private async Task SendFirstAsync(DeviceConnection connection)
    {
        try
        {
            await Task.Delay(ConversationReadRules.FirstSendDelay, time, stopping.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        // 先登記再取快照：中間才看過的兩邊都有（重複沒關係），不會漏
        targets[connection.ConnectionId] = connection;
        if (!ReferenceEquals(registry.Get(connection.ConnectionId), connection))
        {
            OnConnectionRemoved(connection);
            return;
        }
        var all = marks.Snapshot();
        if (all.Count > 0)
            await SendAsync(connection, new ConversationReadUpdate(all));
    }

    private async Task SendAsync(DeviceConnection connection, ConversationReadUpdate update)
    {
        try
        {
            await sender.SendAsync(connection.ConnectionId, DeviceHubMethods.ConversationReadUpdate, update, stopping.Token);
        }
        catch (OperationCanceledException)
        {
            // 停機
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "ConversationReadUpdate 送不到裝置連線 {Connection}", connection.ConnectionId);
        }
    }
}

/// <summary>已讀（read1）的登記：記憶體裡的紀錄、給桌面的轉送，宣告 read1。瀏覽器那一側在瀏覽器閘道</summary>
internal static class ConversationReadRegistration
{
    public static IServiceCollection AddHubConversationReads(this IServiceCollection services)
    {
        services.AddSingleton<ConversationReadMarks>();
        services.AddSingleton<ConversationReadFanout>();
        services.AddHostedService(sp => sp.GetRequiredService<ConversationReadFanout>());
        services.AddDeviceHubFeature(DeviceFeatureRules.Read1);
        return services;
    }
}
