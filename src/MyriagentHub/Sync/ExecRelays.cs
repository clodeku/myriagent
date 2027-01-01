using Myriagent.Remote;
using Myriagent.Sync;
using MyriagentHub.Hosting;
using MyriagentHub.Realtime;
using Newtonsoft.Json;

namespace MyriagentHub.Sync;

/// <summary>
/// 遠端執行指令的串流轉送（docs/sync-protocol.md 14.11，<c>exec1</c>；2026-10-25）：<c>remoteExec</c> 照一般的遠端指令簽發（<see cref="CommandRouter"/>
/// 寫列、送出之前在這裡登記 cid → 發起的電腦與它的 commandId），之後：
/// <list type="bullet">
/// <item>被操作的電腦以 <c>ExecOutput</c> 送輸出、狀態與結束碼：只收登記的目標電腦送來的，commandId 換成發起時的，以 <c>ExecReply</c> 依序轉給發起電腦
/// 目前 <c>Order</c> 最大、已證明、協商出 <c>exec1</c> 的連線。發起的電腦暫時不在（換版、斷線）時留著（每個指令最多 <see cref="MaxPendingChars"/> 字，
/// 滿了先丟最舊的輸出、結束碼一定留著），它連回來就補送（<see cref="OnConnectionProven"/>）。結束（<c>exit</c>）那一段送出之後不再轉送，
/// 結束碼再留 <see cref="ExitRetention"/>（發起的電腦這段期間重新連上就再送一次），之後忘掉。</item>
/// <item>發起的電腦連不上超過 <see cref="RemoteExecRules.OriginLostLimit"/>、伺服器不認得這個 cid（過期、已結束）時回 <c>keep: false</c>，
/// 被操作的電腦停止那個指令（不讓沒人收的指令一直跑）。</item>
/// <item>發起的電腦以 <c>ExecCancel</c> 要求停止：只認它自己下的，轉成 <c>ExecAbort</c> 給目標電腦每條協商出 <c>exec1</c> 的連線。</item>
/// </list>
/// 登記另外寫成 <c>db\exec-relays.json</c>（變了之後 <see cref="SaveDelay"/> 寫一次、停機時寫）：伺服器重新啟動後接著轉送。2027-01-01 以前只在記憶體，
/// 每次部署伺服器，各台正在執行的遠端指令一送輸出就被停掉，沒有輸出的那些做完了、發起的一方也等不到結果。
/// 檔案裡只有 id、期限與還沒送到的結束碼，沒有指令內容與輸出；壞掉、讀不到就當成沒有。最多 <see cref="MaxEntries"/> 筆，滿了先丟最舊的。
/// 任何執行緒都能呼叫（一把鎖）
/// </summary>
internal sealed class ExecRelays(ConnectionRegistry registry, IDeviceMessageSender sender, TimeProvider time, ILogger<ExecRelays> log, PeerFlowMeter? peerFlows = null,
    HubPaths? paths = null) : IHostedService
{
    public const int MaxEntries = 1024;

    /// <summary>發起的電腦不在時，一個指令最多留多少輸出（字）</summary>
    public const int MaxPendingChars = 256 * 1024;

    /// <summary>所有指令合計最多留多少輸出（字）</summary>
    public const int MaxTotalPendingChars = 8 * 1024 * 1024;

    public const string FileName = "exec-relays.json";

    /// <summary>登記變了之後多久寫檔（期間的變動併成一次）</summary>
    public static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 電腦（重新）連上之後多久才開始送 <c>ExecReply</c>、<c>ExecAbort</c>（等它處理完 ProveResponse、拉完名冊）：0.2.171 以前的桌面在交握完成前收到這兩種會
    /// 丟例外斷線、那一段就不見了；之後的桌面會先暫存。這段期間的先留著
    /// </summary>
    public static readonly TimeSpan ResumeDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 結束碼送出之後再留多久：送進去的那條連線其實已經斷了（電腦睡眠、網路中斷、那台的 app 正在換版）時伺服器看不出來，發起的電腦在這段期間重新連上就再送一次
    /// （收過的以 seq 略過）；少了結束碼，發起的一方要等到指令的時限才知道
    /// </summary>
    public static readonly TimeSpan ExitRetention = TimeSpan.FromMinutes(2);

    private readonly object gate = new();

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private sealed class Entry(string cid, string originDeviceId, string originCommandId, string targetDeviceId, long expiresAtMs, long sequence)
    {
        public string Cid { get; } = cid;

        public string OriginDeviceId { get; } = originDeviceId;

        public string OriginCommandId { get; } = originCommandId;

        public string TargetDeviceId { get; } = targetDeviceId;

        public long ExpiresAtMs { get; } = expiresAtMs;

        public long Sequence { get; } = sequence;

        /// <summary>從什麼時候起發起的電腦沒有能收的連線（null＝有）</summary>
        public long? OriginMissingSinceMs { get; set; }

        /// <summary>還沒送給發起電腦的段落（依序）</summary>
        public LinkedList<ExecChunk> Pending { get; } = new();

        public int PendingChars { get; set; }

        /// <summary>有一個 <see cref="FlushAsync"/> 正在送（同時只有一個，順序才不會亂）</summary>
        public bool Sending { get; set; }

        /// <summary>結束碼送出過了（之後可能再送一次）：不再收輸出、不再停止</summary>
        public bool Finished { get; set; }

        /// <summary>已經送出的結束碼（這個指令結束了，只為了 <see cref="ExitRetention"/> 留著）</summary>
        public ExecChunk? SentExit { get; set; }

        /// <summary>發起的電腦要求停止過：被操作的電腦（重新）連上時再送一次 <c>ExecAbort</c>（要求的當下它可能不在線）</summary>
        public bool CancelRequested { get; set; }
    }

    /// <summary>檔案裡的一筆</summary>
    private sealed record SavedEntry(string Cid, string Origin, string OriginCommandId, string Target, long ExpiresAtMs, ExecChunk? Exit, bool Cancel = false);

    /// <summary>剛連上、還在 <see cref="ResumeDelay"/> 裡的連線（連線 id）</summary>
    private readonly HashSet<string> settling = new(StringComparer.Ordinal);

    private long sequence;

    private int totalPendingChars;

    private bool saveScheduled;

    private int saveVersion;

    private int savedVersion;

    internal string? FilePath => paths is null ? null : Path.Combine(paths.DbDir, FileName);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Load();
        registry.ConnectionProven += OnConnectionProven;
        return Task.CompletedTask;
    }

    /// <summary>停機：還沒寫的照寫</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        registry.ConnectionProven -= OnConnectionProven;
        SaveNow();
        return Task.CompletedTask;
    }

    /// <summary>還沒結束的指令有幾個（結束碼送出之後暫時留著的不算）</summary>
    public int Count
    {
        get
        {
            lock (gate)
                return entries.Values.Count(e => !e.Finished);
        }
    }

    /// <summary>
    /// 登記一個已簽發的 <c>remoteExec</c>（<see cref="CommandRouter"/> 送 <c>CommandDelivery</c> 之前）：期限是指令的上限時間加上
    /// <see cref="RemoteExecRules.RelayGrace"/>（等待同意、最後一段在路上）
    /// </summary>
    public void Register(string cid, string originDeviceId, string originCommandId, string targetDeviceId, int timeoutSeconds)
    {
        var now = NowMs();
        var expires = now + (long)(TimeSpan.FromSeconds(RemoteExecRules.TimeoutSeconds(timeoutSeconds)) + RemoteExecRules.RelayGrace).TotalMilliseconds;
        lock (gate)
        {
            foreach (var stale in entries.Values.Where(e => e.ExpiresAtMs <= now).ToList())
                Forget(stale);
            while (entries.Count >= MaxEntries)
                Forget(entries.Values.OrderBy(e => !e.Finished).ThenBy(e => e.Sequence).First());
            entries[cid] = new Entry(cid, originDeviceId, originCommandId, targetDeviceId, expires, ++sequence);
            ScheduleSave();
        }
    }

    /// <summary>裝置 hub 的 <c>ExecOutput</c>（被操作的電腦）：見類別說明</summary>
    public async Task<ExecOutputResult> ReceiveOutputAsync(DeviceConnection? connection, ExecChunk? chunk, CancellationToken cancellationToken)
    {
        if (connection is null || !connection.IsProvenSyncing || !connection.Allows(DeviceHubMethods.ExecOutput))
            return new ExecOutputResult(false);
        if (!RemoteExecRules.IsValidChunk(chunk))
        {
            // 自己的桌面送的：程式錯誤，丟掉這一段但不停下指令
            log.LogWarning("電腦 {DeviceId} 送來格式不合格的遠端執行輸出：略過", connection.DeviceId);
            return new ExecOutputResult(true);
        }

        var now = NowMs();
        Entry entry;
        lock (gate)
        {
            if (!entries.TryGetValue(chunk!.CommandId, out var found) || !string.Equals(found.TargetDeviceId, connection.DeviceId, StringComparison.Ordinal)
                || found.Finished)
                return new ExecOutputResult(false);
            entry = found;
            if (entry.ExpiresAtMs <= now)
            {
                Forget(entry);
                return new ExecOutputResult(false);
            }

            if (ReplyConnections(entry.OriginDeviceId).Any())
            {
                entry.OriginMissingSinceMs = null;
            }
            else
            {
                entry.OriginMissingSinceMs ??= now;
                if (chunk.Kind != RemoteExecRules.KindExit && now - entry.OriginMissingSinceMs.Value >= (long)RemoteExecRules.OriginLostLimit.TotalMilliseconds)
                {
                    Forget(entry);
                    log.LogInformation("遠端執行指令 {Cid} 的發起電腦 {Origin} 連不上太久：請 {Target} 停止", entry.Cid, entry.OriginDeviceId, entry.TargetDeviceId);
                    return new ExecOutputResult(false);
                }
            }

            Keep(entry, chunk);
        }

        await FlushAsync(entry);
        return new ExecOutputResult(true);
    }

    /// <summary>把留著的段落依序送給發起的電腦；它不在、或另一個正在送（會接著送完）就返回</summary>
    private async Task FlushAsync(Entry entry)
    {
        while (true)
        {
            string connection;
            ExecChunk chunk;
            lock (gate)
            {
                if (entry.Sending || entry.Pending.First is not { } first || ReplyConnection(entry.OriginDeviceId) is not { } reply)
                    return;
                entry.Sending = true;
                chunk = first.Value;
                connection = reply;
            }

            var sent = false;
            try
            {
                // 不用呼叫端的取消權杖：被操作的電腦剛好斷線，不影響轉給發起的電腦
                await sender.SendAsync(connection, DeviceHubMethods.ExecReply, chunk with { CommandId = entry.OriginCommandId }, CancellationToken.None);
                sent = true;
            }
            catch (Exception ex)
            {
                // 留在最前面，下一段來或它重新連上時再送
                log.LogWarning(ex, "遠端執行指令 {Cid} 的輸出送不到發起的電腦 {Origin}", entry.Cid, entry.OriginDeviceId);
            }

            lock (gate)
            {
                entry.Sending = false;
                // 送的途中被擠掉的（滿了先丟最舊的）已經不在最前面
                if (sent && ReferenceEquals(entry.Pending.First?.Value, chunk))
                    RemoveFirst(entry);
                if (sent && chunk.Kind == RemoteExecRules.KindExit)
                    Finish(entry, chunk);
            }

            if (!sent)
                return;
            // 輸出從被操作的電腦轉給發起的電腦（電腦狀態面板的資料流）
            peerFlows?.Add(entry.TargetDeviceId, entry.OriginDeviceId, DeviceFlowRules.KindExec, Length(chunk) + 96);
        }
    }

    /// <summary>結束碼送出了（鎖裡）：不再轉送，只留著結束碼一陣子（<see cref="ExitRetention"/>，從第一次送出算）</summary>
    private void Finish(Entry entry, ExecChunk exit)
    {
        if (!entries.TryGetValue(entry.Cid, out var current) || !ReferenceEquals(current, entry))
            return;
        entry.SentExit = exit;
        totalPendingChars -= entry.PendingChars;
        entry.PendingChars = 0;
        entry.Pending.Clear();
        if (!entry.Finished)
        {
            entry.Finished = true;
            _ = ForgetLaterAsync(entry);
        }

        ScheduleSave();
    }

    private async Task ForgetLaterAsync(Entry entry)
    {
        await Task.Delay(ExitRetention, time);
        lock (gate)
            Forget(entry);
    }

    /// <summary>電腦（重新）連上：隔 <see cref="ResumeDelay"/> 補送它不在時留著的輸出、結束碼與停止要求</summary>
    private void OnConnectionProven(DeviceConnection connection)
    {
        if (!connection.Allows(DeviceHubMethods.ExecReply) && !connection.Allows(DeviceHubMethods.ExecAbort))
            return;
        lock (gate)
            settling.Add(connection.ConnectionId);
        _ = ResumeAsync(connection);
    }

    private async Task ResumeAsync(DeviceConnection connection)
    {
        try
        {
            await Task.Delay(ResumeDelay, time);
            List<Entry> replies;
            List<Entry> cancels;
            lock (gate)
            {
                settling.Remove(connection.ConnectionId);
                foreach (var finished in entries.Values.Where(e => e.SentExit is not null && string.Equals(e.OriginDeviceId, connection.DeviceId, StringComparison.Ordinal)))
                {
                    Keep(finished, finished.SentExit!);
                    finished.SentExit = null;
                }

                replies = entries.Values.Where(e => e.Pending.Count > 0 && string.Equals(e.OriginDeviceId, connection.DeviceId, StringComparison.Ordinal)).ToList();
                cancels = entries.Values.Where(e => e is { CancelRequested: true, Finished: false } && string.Equals(e.TargetDeviceId, connection.DeviceId, StringComparison.Ordinal)).ToList();
            }

            foreach (var entry in cancels)
                await AbortAsync(entry, CancellationToken.None);
            foreach (var entry in replies)
                await FlushAsync(entry);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "補送遠端執行指令留著的輸出失敗");
        }
    }

    /// <summary>排進這個指令的待送（鎖裡）：超過上限先丟最舊的輸出（收的一方以 seq 看出缺漏），結束碼不丟</summary>
    private void Keep(Entry entry, ExecChunk chunk)
    {
        entry.Pending.AddLast(chunk);
        entry.PendingChars += Length(chunk);
        totalPendingChars += Length(chunk);
        while ((entry.PendingChars > MaxPendingChars || totalPendingChars > MaxTotalPendingChars)
               && entry.Pending.First is { } oldest && oldest.Value.Kind != RemoteExecRules.KindExit && entry.Pending.Count > 1)
            RemoveFirst(entry);
        if (chunk.Kind == RemoteExecRules.KindExit)
            ScheduleSave();
    }

    private void RemoveFirst(Entry entry)
    {
        var length = Length(entry.Pending.First!.Value);
        entry.Pending.RemoveFirst();
        entry.PendingChars -= length;
        totalPendingChars -= length;
    }

    private void Forget(Entry entry)
    {
        if (!entries.TryGetValue(entry.Cid, out var current) || !ReferenceEquals(current, entry))
            return;
        entries.Remove(entry.Cid);
        totalPendingChars -= entry.PendingChars;
        entry.PendingChars = 0;
        entry.Pending.Clear();
        ScheduleSave();
    }

    private static int Length(ExecChunk chunk) => chunk.Text?.Length ?? 0;

    /// <summary>裝置 hub 的 <c>ExecCancel</c>（發起的電腦）：只認它自己下、還在登記的指令</summary>
    public async Task<ExecCancelResult> CancelAsync(DeviceConnection? connection, ExecCancel? request, CancellationToken cancellationToken)
    {
        if (connection is null || !connection.IsProvenSyncing || !connection.Allows(DeviceHubMethods.ExecCancel)
            || request is null || !SyncIds.IsUlid(request.CommandId))
            return new ExecCancelResult(false);

        Entry? entry;
        lock (gate)
        {
            entry = entries.Values.FirstOrDefault(e => !e.Finished && string.Equals(e.OriginDeviceId, connection.DeviceId, StringComparison.Ordinal)
                                                       && string.Equals(e.OriginCommandId, request.CommandId, StringComparison.Ordinal));
            if (entry is { CancelRequested: false })
            {
                entry.CancelRequested = true;
                ScheduleSave();
            }
        }

        if (entry is null)
            return new ExecCancelResult(false);
        // 那台現在不在線（伺服器剛重啟、它正在重新連線）也算收下：連上時再送
        await AbortAsync(entry, cancellationToken);
        return new ExecCancelResult(true);
    }

    /// <summary>請被操作的電腦停止：送給它每條 exec1 連線（剛連上的等 <see cref="ResumeDelay"/> 之後由 <see cref="ResumeAsync"/> 送）</summary>
    private async Task AbortAsync(Entry entry, CancellationToken cancellationToken)
    {
        List<DeviceConnection> targets;
        lock (gate)
            targets = registry.ConnectionsOf(entry.TargetDeviceId).Where(c => c.IsProvenSyncing && c.Allows(DeviceHubMethods.ExecAbort) && !settling.Contains(c.ConnectionId)).ToList();
        foreach (var target in targets)
        {
            try
            {
                await sender.SendAsync(target.ConnectionId, DeviceHubMethods.ExecAbort, new ExecAbort(entry.Cid), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "遠端執行指令 {Cid} 的停止要求送不到 {Target}", entry.Cid, entry.TargetDeviceId);
            }
        }
    }

    /// <summary>發起的電腦目前收得到 <c>ExecReply</c> 的連線：已證明、協商出 exec1、<c>Order</c> 最大的；剛連上的還不送（鎖裡呼叫）</summary>
    private string? ReplyConnection(string deviceId) =>
        ReplyConnections(deviceId).Where(c => !settling.Contains(c.ConnectionId)).OrderByDescending(c => c.Order).FirstOrDefault()?.ConnectionId;

    private IEnumerable<DeviceConnection> ReplyConnections(string deviceId) =>
        registry.ConnectionsOf(deviceId).Where(c => c.IsProvenSyncing && c.Allows(DeviceHubMethods.ExecReply));

    private long NowMs() => time.GetUtcNow().ToUnixTimeMilliseconds();

    // ───────────────────────────── 寫檔 ─────────────────────────────

    private void ScheduleSave()
    {
        if (paths is null)
            return;
        saveVersion++;
        if (saveScheduled)
            return;
        saveScheduled = true;
        _ = SaveLaterAsync();
    }

    private async Task SaveLaterAsync()
    {
        await Task.Delay(SaveDelay, time);
        SaveNow();
    }

    /// <summary>寫檔（排定的時間到了、停機；測試直接呼叫）：沒有變動不寫</summary>
    internal void SaveNow()
    {
        if (FilePath is not { } path)
            return;
        string json;
        int version;
        lock (gate)
        {
            saveScheduled = false;
            if (saveVersion == savedVersion)
                return;
            version = saveVersion;
            json = JsonConvert.SerializeObject(entries.Values.OrderBy(e => e.Sequence)
                .Select(e => new SavedEntry(e.Cid, e.OriginDeviceId, e.OriginCommandId, e.TargetDeviceId, e.ExpiresAtMs,
                    e.Pending.Last?.Value is { Kind: RemoteExecRules.KindExit } exit ? exit : e.SentExit, e.CancelRequested)).ToList(), Formatting.None);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
            lock (gate)
            {
                if (savedVersion < version)
                    savedVersion = version;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "遠端執行指令的登記寫檔失敗（下次變動再寫）");
        }
    }

    /// <summary>啟動：讀回上一次還沒結束、還沒過期的</summary>
    private void Load()
    {
        if (FilePath is not { } path)
            return;
        try
        {
            if (!File.Exists(path) || JsonConvert.DeserializeObject<List<SavedEntry?>>(File.ReadAllText(path)) is not { } saved)
                return;
            var now = NowMs();
            lock (gate)
            {
                foreach (var e in saved.OfType<SavedEntry>())
                {
                    if (!SyncIds.IsUlid(e.Cid) || string.IsNullOrEmpty(e.Origin) || string.IsNullOrEmpty(e.OriginCommandId) || string.IsNullOrEmpty(e.Target)
                        || e.ExpiresAtMs <= now || entries.Count >= MaxEntries || entries.ContainsKey(e.Cid))
                        continue;
                    var entry = new Entry(e.Cid, e.Origin, e.OriginCommandId, e.Target, e.ExpiresAtMs, ++sequence) { CancelRequested = e.Cancel };
                    if (e.Exit is { Kind: RemoteExecRules.KindExit } exit && RemoteExecRules.IsValidChunk(exit) && exit.CommandId == e.Cid)
                        Keep(entry, exit);
                    entries[e.Cid] = entry;
                }

                if (entries.Count > 0)
                    log.LogInformation("接著轉送重新啟動之前還沒結束的遠端執行指令 {Count} 個", entries.Count);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogWarning(ex, "讀不到遠端執行指令的登記，當成沒有");
        }
    }
}
