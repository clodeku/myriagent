using Myriagent.Core;
using Myriagent.Remote;

namespace Myriagent.Sync;

/// <summary>引擎給協調者的遠端執行指令功能（<c>SyncEngine</c> 實作；協調者以 <c>engine as ISyncEngineExec</c> 取得）。只把工作排進引擎執行緒</summary>
internal interface ISyncEngineExec
{
    /// <summary>被操作的一方：送一段輸出、狀態或結束碼（任何執行緒）；依呼叫的順序送</summary>
    void SubmitExecOutput(ExecChunk chunk);

    /// <summary>發起的一方：要求停止這台下的指令（任何執行緒；<paramref name="commandId"/> 是 PeerCmd 的 commandId）</summary>
    void SubmitExecCancel(string commandId);
}

/// <summary>
/// 引擎 → 協調者的遠端執行指令（協調者的 EnginePort 實作；引擎以 <c>args.Host as IRemoteExecPort</c> 取得，沒有就不宣告 exec1）。任何執行緒呼叫
/// </summary>
internal interface IRemoteExecPort
{
    /// <summary>宿主接得住遠端執行指令（false 時不宣告 exec1）</summary>
    bool ExecSupported { get; }

    /// <summary>目前能不能搬遠端執行的串流（這條連線交握完成而且協商出 exec1）；值變了才呼叫</summary>
    void ReportExecLive(bool live);

    /// <summary>發起的一方：伺服器轉來的一段（<c>ExecReply</c>；commandId 是發起時的）</summary>
    void DeliverExecReply(ExecChunk chunk);

    /// <summary>
    /// 被操作的一方：停止這個指令（<paramref name="commandId"/> 是信封的 cid）——伺服器轉來的停止要求（<c>ExecAbort</c>），
    /// 或 <c>ExecOutput</c> 回 keep false（<paramref name="orphaned"/>：伺服器不再轉送，發起的電腦離線太久或已經過期）
    /// </summary>
    void AbortExec(string commandId, bool orphaned);
}

// 遠端執行指令的引擎部分（docs/sync-protocol.md 14.11，exec1）：remoteExec 本身照一般的遠端指令（SyncEngine.Commands.cs）驗信封、去重、進中樞閘門；
// 這裡只搬串流。被操作的一方：輸出依序一則一則以 ExecOutput 送（等前一則的回應才送下一則，順序不亂；回 keep false 就請協調者停止那個指令），
// 斷線時沒送出的（含送到一半的那則）照順序留到下一條協商出 exec1 的連線補送（2027-01-01：以前只留結束碼，伺服器部署、網路斷一下就少一段輸出），
// 最多留 MaxOfflineChars 字，滿了先丟最舊的輸出（收的一方以 seq 看出缺漏）、結束碼一定留著；送過的可能再送一次（回應沒收到），收的一方以 seq 略過。
// 發起的一方：ExecCancel 送到伺服器收下為止，沒連上、送到一半斷線的留到下一條協商出 exec1 的連線（2027-01-01：以前送不出去就算了，靠伺服器在發起的電腦
// 離線太久時請那台停止；重新連得很快時那一條不會發生，按了停止的指令就照跑）；ExecReply、ExecAbort 檢查格式後交給協調者。
// 狀態只在引擎執行緒讀寫
internal sealed partial class SyncEngine : ISyncEngineExec
{
    /// <summary>斷線時最多留多少輸出補送（字，所有指令合計）</summary>
    internal const int MaxOfflineChars = 4 * 1024 * 1024;

    private IRemoteExecPort? ExecPort => args.Host is IRemoteExecPort { ExecSupported: true } port ? port : null;

    /// <summary>上一次回報的「能不能搬」（引擎執行緒）</summary>
    private bool execLiveReported;

    /// <summary>還沒送到伺服器的停止要求最多留幾個（滿了先丟最舊的）</summary>
    internal const int MaxPendingCancels = 64;

    /// <summary>伺服器還沒收下的停止要求（依序；引擎執行緒）</summary>
    private readonly List<string> execCancels = [];

    /// <summary>還沒送出的段落（依序；引擎執行緒）</summary>
    private readonly LinkedList<ExecChunk> execOutgoing = new();

    /// <summary><see cref="execOutgoing"/> 裡的字數</summary>
    private int execOutgoingChars;

    /// <summary>正在送的那條連線（null＝沒有在送）</summary>
    private SyncConnection? execSendingOn;

    /// <summary>正在送的那一段（<see cref="execSendingOn"/> 不是 null 時）</summary>
    private ExecChunk? execInFlight;

    public void SubmitExecOutput(ExecChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        thread.Post(() => OnSubmitExecOutput(chunk));
    }

    public void SubmitExecCancel(string commandId)
    {
        ArgumentException.ThrowIfNullOrEmpty(commandId);
        thread.Post(() => OnSubmitExecCancel(commandId));
    }

    /// <summary>目前這條連線能搬遠端執行的串流（交握完成而且協商出 exec1）</summary>
    private SyncConnection? ExecConnection()
        => current is { Proven: true, Session: not null } conn && DeviceFeatureRules.Has(conn.Features, DeviceFeatureRules.Exec1) ? conn : null;

    private void OnSubmitExecOutput(ExecChunk chunk)
    {
        execOutgoing.AddLast(chunk);
        execOutgoingChars += ExecLength(chunk);
        if (ExecConnection() is null)
            TrimOfflineExec();
        PumpExec();
    }

    private static int ExecLength(ExecChunk chunk) => chunk.Text?.Length ?? 0;

    /// <summary>沒有連線時留著的超過上限：先丟最舊的輸出，結束碼不丟</summary>
    private void TrimOfflineExec()
    {
        for (var node = execOutgoing.First; node is not null && execOutgoingChars > MaxOfflineChars;)
        {
            var next = node.Next;
            if (node.Value.Kind != RemoteExecRules.KindExit)
            {
                execOutgoingChars -= ExecLength(node.Value);
                execOutgoing.Remove(node);
            }

            node = next;
        }
    }

    /// <summary>送到一半、沒收到回應的那一段放回最前面，等下一條連線再送</summary>
    private void RequeueExecInFlight(SyncConnection conn)
    {
        if (!ReferenceEquals(execSendingOn, conn))
            return;
        execSendingOn = null;
        if (execInFlight is not { } chunk)
            return;
        execInFlight = null;
        execOutgoing.AddFirst(chunk);
        execOutgoingChars += ExecLength(chunk);
    }

    /// <summary>沒有在送、有下一則、連線可以用時送下一則；回應到了（引擎執行緒）再送下一則</summary>
    private void PumpExec()
    {
        if (execSendingOn is not null || execOutgoing.First is not { } first || ExecConnection() is not { } conn)
            return;
        var chunk = first.Value;
        execOutgoing.RemoveFirst();
        execOutgoingChars -= ExecLength(chunk);
        execSendingOn = conn;
        execInFlight = chunk;
        Spawn(async () =>
        {
            ExecOutputResult? result = null;
            try
            {
                result = await conn.Session!.ExecOutputAsync(chunk, conn.Token);
            }
            catch (SyncTransportException ex) when (ex.Failure.Kind == SyncFailureKind.ClientBug)
            {
                // 太大或伺服器判定格式錯誤：丟掉這一段，不重連
                Log.Warn($"伺服器拒收遠端執行指令 {chunk.CommandId} 的輸出（{ex.Failure.Code}）");
            }
            catch (SyncTransportException ex)
            {
                // 連線已經丟掉的由 OnExecClosed 放回去了，不會放兩次
                RequeueExecInFlight(conn);
                Fail(conn, ex.Failure);
                // 下一條連線可能已經交握完成：留著的現在就接著送
                PumpExec();
                return;
            }
            catch (OperationCanceledException)
            {
                RequeueExecInFlight(conn);
                throw;
            }

            if (ReferenceEquals(execSendingOn, conn))
            {
                execSendingOn = null;
                execInFlight = null;
            }

            if (result is { Keep: false } && chunk.Kind != RemoteExecRules.KindExit && ExecPort is { } port)
            {
                Log.Info($"伺服器不再轉送遠端執行指令 {chunk.CommandId}：停止它");
                try
                {
                    port.AbortExec(chunk.CommandId, orphaned: true);
                }
                catch (Exception ex)
                {
                    Log.Error("請協調者停止遠端執行指令失敗", ex);
                }
            }

            PumpExec();
        }, conn);
    }

    private void OnSubmitExecCancel(string commandId)
    {
        if (!execCancels.Contains(commandId))
        {
            if (execCancels.Count >= MaxPendingCancels)
                execCancels.RemoveAt(0);
            execCancels.Add(commandId);
        }

        if (ExecConnection() is { } conn)
            SendExecCancel(conn, commandId);
    }

    /// <summary>送一個停止要求；伺服器回應了（不認得的也算：那個指令已經結束）才拿掉</summary>
    private void SendExecCancel(SyncConnection conn, string commandId)
    {
        Spawn(async () =>
        {
            try
            {
                await conn.Session!.ExecCancelAsync(new ExecCancel(commandId), conn.Token);
                execCancels.Remove(commandId);
            }
            catch (SyncTransportException ex) when (ex.Failure.Kind == SyncFailureKind.ClientBug)
            {
                execCancels.Remove(commandId);
                Log.Warn($"伺服器拒收遠端執行指令 {commandId} 的停止要求（{ex.Failure.Code}）");
            }
            catch (SyncTransportException ex)
            {
                Fail(conn, ex.Failure);
            }
        }, conn);
    }

    /// <summary><c>exec1</c> 的 <c>ExecReply</c>（發起的一方）：格式合格才交給協調者</summary>
    private void OnExecReply(SyncConnection conn, ExecChunk chunk)
    {
        if (ExecPort is not { } port)
            return;
        if (!RemoteExecRules.IsValidChunk(chunk))
        {
            Log.Warn("伺服器送來格式不合格的 ExecReply：略過");
            return;
        }

        port.DeliverExecReply(chunk);
    }

    /// <summary><c>exec1</c> 的 <c>ExecAbort</c>（被操作的一方）</summary>
    private void OnExecAbort(SyncConnection conn, ExecAbort abort)
    {
        if (ExecPort is not { } port)
            return;
        if (abort is null || !SyncIds.IsUlid(abort.CommandId))
        {
            Log.Warn("伺服器送來格式不合格的 ExecAbort：略過");
            return;
        }

        port.AbortExec(abort.CommandId, orphaned: false);
    }

    /// <summary>值變了才回報「能不能搬」</summary>
    private void ReportExecLive(SyncConnection? conn)
    {
        if (ExecPort is not { } port)
            return;
        var live = conn is not null && ReferenceEquals(ExecConnection(), conn);
        if (live == execLiveReported)
            return;
        execLiveReported = live;
        try
        {
            port.ReportExecLive(live);
        }
        catch (Exception ex)
        {
            Log.Error("回報遠端執行指令能不能用失敗", ex);
        }
    }

    /// <summary>交握完成：補送上一條連線沒送出的</summary>
    private void OnExecProven(SyncConnection conn)
    {
        ReportExecLive(conn);
        if (!ReferenceEquals(ExecConnection(), conn))
            return;
        foreach (var commandId in execCancels.ToList())
            SendExecCancel(conn, commandId);
        if (execOutgoing.Count == 0)
            return;
        Log.Info($"補送上一條連線沒送出的遠端執行輸出與結束碼 {execOutgoing.Count} 則");
        PumpExec();
    }

    /// <summary>連線丟掉了：沒送出的留到下一條連線</summary>
    private void OnExecClosed(SyncConnection conn)
    {
        ReportExecLive(null);
        RequeueExecInFlight(conn);
        TrimOfflineExec();
    }
}
