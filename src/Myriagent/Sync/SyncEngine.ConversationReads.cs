using Myriagent.Core;

namespace Myriagent.Sync;

/// <summary>
/// 引擎 → 協調者的已讀（read1；協調者的 EnginePort 實作；引擎以 <c>args.Host as IConversationReadPort</c> 取得，沒有就不宣告 read1）。任何執行緒呼叫
/// </summary>
internal interface IConversationReadPort
{
    /// <summary>其他電腦或瀏覽器版看過的對話（格式已檢查過）</summary>
    void DeliverConversationReads(IReadOnlyList<ConversationReadView> reads);
}

/// <summary>協調者給引擎的通知（<c>engine as ISyncEngineConversationReads</c>）：使用者在這台看過一個對話（線上 id；任何執行緒）</summary>
internal interface ISyncEngineConversationReads
{
    void ConversationRead(string conversationId);
}

// 已讀（sync-protocol 14.23，read1）：使用者在這台看過的對話記在 readPending（對話 → 看過的時間），等 ConversationReadRules.SendDelay 之後
// 一個一個送（ConversationReadPublish 帶「多久以前」）；沒有連線時留著等下一條連線，超過一天的丟掉。狀態只在引擎執行緒讀寫
internal sealed partial class SyncEngine : ISyncEngineConversationReads
{
    private IConversationReadPort? ReadsPort => args.Host as IConversationReadPort;
    private readonly Dictionary<string, long> readPending = new(StringComparer.Ordinal);
    private SyncConnection? readConn;
    private ITimer? readTimer;
    private bool readSending;

    public void ConversationRead(string conversationId) => thread.Post(() =>
    {
        if (ReadsPort is null || !ConversationIds.IsWireId(conversationId))
            return;
        readPending[conversationId] = time.GetTimestamp();
        if (readPending.Count > ConversationReadRules.MaxReads)
            readPending.Remove(readPending.MinBy(r => r.Value).Key);
        SendNextRead();
    });

    private void ContributeReadFeatures(List<string> into)
    {
        if (ReadsPort is not null)
            into.Add(DeviceFeatureRules.Read1);
    }

    /// <summary><c>ConversationReadUpdate</c>：格式不合格整則略過，否則交給協調者</summary>
    private void OnConversationReadUpdate(SyncConnection conn, ConversationReadUpdate update)
    {
        if (ReadsPort is not { } port || conn.UpdateOnly)
            return;
        if (ConversationReadRules.CheckUpdate(update) is { } problem)
        {
            Log.Warn($"伺服器送來格式不合格的 ConversationReadUpdate：略過（{problem}）");
            return;
        }
        try
        {
            port.DeliverConversationReads(update.Reads);
        }
        catch (Exception ex)
        {
            Log.Error("交出別處看過的對話失敗", ex);
        }
    }

    private void StartReads(SyncConnection conn)
    {
        if (ReadsPort is null || conn.UpdateOnly || !DeviceFeatureRules.Has(conn.Features, DeviceFeatureRules.Read1))
            return;
        readConn = conn;
        readSending = false;
        SendNextRead();
    }

    private void StopReads(SyncConnection conn)
    {
        if (!ReferenceEquals(readConn, conn))
            return;
        readConn = null;
        readSending = false;
        CancelTimer(ref readTimer);
    }

    /// <summary>最早看過的那個滿了 SendDelay 就送；還沒滿就排計時器</summary>
    private void SendNextRead()
    {
        if (readConn is not { } conn || !IsCurrent(conn) || !conn.Proven || readSending || readTimer is not null || readPending.Count == 0)
            return;
        var (conversationId, at) = readPending.MinBy(r => r.Value);
        var age = time.GetElapsedTime(at);
        if (age < ConversationReadRules.SendDelay)
        {
            readTimer = CreateTimer(ConversationReadRules.SendDelay - age, () =>
            {
                CancelTimer(ref readTimer);
                SendNextRead();
            });
            return;
        }
        var ageMs = (long)age.TotalMilliseconds;
        if (ageMs > ConversationReadRules.MaxAgeMs)
        {
            readPending.Remove(conversationId);
            SendNextRead();
            return;
        }
        readSending = true;
        Spawn(async () =>
        {
            try
            {
                await conn.Session!.ConversationReadPublishAsync(new ConversationReadPublish(conversationId, ageMs), conn.Token);
            }
            catch (SyncTransportException ex) when (ex.Failure.Kind == SyncFailureKind.ClientBug)
            {
                Log.Warn($"伺服器拒收這台的已讀（{ex.Failure.Code}）：丟掉這一則");
            }
            catch (SyncTransportException ex)
            {
                if (ReferenceEquals(readConn, conn))
                    readSending = false;
                Fail(conn, ex.Failure);
                return;
            }
            // 送的期間又看了一次的留著再送
            if (readPending.TryGetValue(conversationId, out var now) && now == at)
                readPending.Remove(conversationId);
            if (!ReferenceEquals(readConn, conn))
                return;
            readSending = false;
            SendNextRead();
        }, conn);
    }
}
