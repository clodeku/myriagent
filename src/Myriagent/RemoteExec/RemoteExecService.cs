using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Myriagent.Core;
using Myriagent.Remote;
using Myriagent.Sync;
using Newtonsoft.Json.Linq;

namespace Myriagent.RemoteExec;

/// <summary>遠端執行指令經同步送出與收回（<see cref="SyncCoordinator"/> 實作；docs/sync-protocol.md 14.11）</summary>
internal interface IRemoteExecTransport
{
    /// <summary>同步的現況（在 UI 執行緒取快照）</summary>
    Task<RemoteExecDirectory> GetDirectoryAsync();

    /// <summary>送一個這台下的 <c>remoteExec</c>（任何執行緒）：結果以 <see cref="IRemoteExecEndpoint.TryDeliverPeerReply"/> 回來</summary>
    void SubmitPeerCommand(string commandId, JObject cmd);

    /// <summary>停止這台下的指令（任何執行緒）</summary>
    void CancelExec(string commandId);

    /// <summary>被操作的一方：送一段輸出（任何執行緒）</summary>
    void SendExecOutput(ExecChunk chunk);
}

/// <summary>協調者交來的遠端執行指令訊息（任何執行緒）</summary>
internal interface IRemoteExecEndpoint
{
    /// <summary>這台下的指令的結果（<c>PeerReply</c>）：是這裡送出的就接下、回 true；其他（桌面遠端操作的）回 false 交給中樞</summary>
    bool TryDeliverPeerReply(PeerReply reply);

    /// <summary>這台下的指令的一段輸出（<c>ExecReply</c>）</summary>
    void DeliverExecReply(ExecChunk chunk);

    /// <summary>被操作的一方：停止這台正在執行的指令（<c>ExecAbort</c>，或伺服器不再轉送）</summary>
    void AbortExec(string commandId, bool orphaned);
}

/// <summary>
/// 遠端執行指令的桌面端（docs/sync-protocol.md 14.11；2026-10-25 擁有者要求：對話裡的代理經 <c>myriagent-remote</c> 在其他配對的電腦執行主控台指令）：
/// <list type="bullet">
/// <item>被操作的一方：<see cref="Runner"/>（中樞的處理者交給它；輸出經 <see cref="IRemoteExecTransport.SendExecOutput"/> 送出）。</item>
/// <item>發起的一方：本機具名管道（<see cref="RemoteExecPipeRules"/>）收 <c>myriagent-remote</c> 的要求，經同步送 <c>remoteExec</c>，把結果與輸出一行一行寫回去；
/// myriagent-remote 中途結束（被 Ctrl+C、代理的工具逾時）或送 cancel 時要求那台停止。</item>
/// <item>app 換版而且留著對話的 CLI 程序（<see cref="BeginHandoff"/>）：那些程序裡正在等的 myriagent-remote 不算中途結束——連線直接斷掉、那台的指令照跑，
/// myriagent-remote 接到新版（<c>attach</c>）接著收；它接上之前先到的段落新版留著（<see cref="InheritWindow"/>）。正在等的是哪些由 <see cref="ExportRuns"/> 交給新版
/// （<see cref="RemoteExecRunStore"/>）：新版只讓這些接回，時間到了沒有人接的請那台停止。2027-01-01 以前一律當成中途結束，
/// 換版時「留著照跑」的背景工作裡只要有遠端指令就被停掉。</item>
/// </list>
/// 任何執行緒都能呼叫（一把鎖）
/// </summary>
internal sealed class RemoteExecService : IRemoteExecEndpoint, IDisposable
{
    private readonly IRemoteExecTransport transport;
    private readonly Func<string, Task<string?>> conversationTitle;
    private readonly byte[] secret = RandomNumberGenerator.GetBytes(32);

    /// <summary>上一版交棒的金鑰（RemoteExecSecretStore）：只拿來驗證換版時留下來的 CLI 程序手上的權杖，不拿來發新的</summary>
    private readonly IReadOnlyList<byte[]> inheritedSecrets;
    private readonly object gate = new();
    private readonly Dictionary<string, ClientSession> sessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();
    private readonly TimeProvider time;
    private Task? acceptLoop;

    /// <summary>交棒給新版中：結束時不停遠端指令、不說結果不明</summary>
    private volatile bool handingOff;

    /// <summary>上一版送出、myriagent-remote 還沒接上的指令先到的段落（commandId → 段落；<see cref="inheriting"/> 期間才收）</summary>
    private readonly Dictionary<string, List<ExecChunk>> unclaimed = new(StringComparer.Ordinal);

    private int unclaimedChars;

    /// <summary>上一版送出的指令在 myriagent-remote 接上之前先到的結果（換版途中那台的人按了拒絕…；commandId → 結果）</summary>
    private readonly Dictionary<string, PeerReply> unclaimedReplies = new(StringComparer.Ordinal);

    private const int MaxUnclaimedReplies = 64;

    /// <summary>上一版交棒時正在等的指令（commandId → 對話）；null＝不知道（上一版還不會交，或讀不到）：那時照 myriagent-remote 說的接</summary>
    private readonly Dictionary<string, string>? inheritedRuns;

    /// <summary>接回過的（<see cref="inheritedRuns"/> 裡的）</summary>
    private readonly HashSet<string> attachedRuns = new(StringComparer.Ordinal);

    /// <summary>沒有人在收、已經要求停止的指令（每個只要求一次）</summary>
    private readonly HashSet<string> orphans = new(StringComparer.Ordinal);

    /// <summary>還在等上一版留下來的 myriagent-remote 接上來</summary>
    private bool inheriting;

    /// <summary>新版啟動之後多久還等上一版留下來的 myriagent-remote 接上來（它自己最多試 3 分鐘）</summary>
    internal static readonly TimeSpan InheritWindow = TimeSpan.FromMinutes(5);

    /// <summary>接上之前先到的段落合計最多留多少（字）；滿了之後到的輸出不留（接上時以 seq 看出缺漏），結束碼照留</summary>
    internal const int MaxUnclaimedChars = 4 * 1024 * 1024;

    /// <param name="transport">同步（正式是 SyncCoordinator）</param>
    /// <param name="confirmer">高風險指令在這台問人</param>
    /// <param name="scriptDirectory">被操作時 PowerShell 的暫存腳本</param>
    /// <param name="pipeName">本機管道的名稱（<see cref="RemoteExecPipeRules.PipeName"/>）</param>
    /// <param name="conversationTitle">對話的標題（UI 執行緒取；給那台的人看是哪個對話下的）</param>
    /// <param name="inheritedSecrets">上一版交棒的金鑰（app 換版時留著 CLI 程序才有）；null＝沒有</param>
    /// <param name="inheritedRuns">上一版交棒時正在等的遠端指令；null＝不知道</param>
    public RemoteExecService(IRemoteExecTransport transport, IRemoteExecConfirmer confirmer, string scriptDirectory, string pipeName,
        Func<string, Task<string?>> conversationTitle, TimeProvider? time = null, Func<bool>? isElevated = null, IReadOnlyList<byte[]>? inheritedSecrets = null,
        IReadOnlyList<RemoteExecRun>? inheritedRuns = null)
    {
        this.inheritedSecrets = inheritedSecrets ?? Array.Empty<byte[]>();
        this.inheritedRuns = inheritedRuns?.DistinctBy(r => r.CommandId).ToDictionary(r => r.CommandId, r => r.Conversation, StringComparer.Ordinal);
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.conversationTitle = conversationTitle ?? throw new ArgumentNullException(nameof(conversationTitle));
        this.time = time ?? TimeProvider.System;
        PipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
        Runner = new RemoteExecRunner(transport.SendExecOutput, confirmer, scriptDirectory, isElevated);
    }

    /// <summary>被操作的一方的執行者（中樞以 AttachRemoteExec 接上）</summary>
    public RemoteExecRunner Runner { get; }

    /// <summary>本機管道的名稱（給對話的 CLI 的環境變數）</summary>
    public string PipeName { get; }

    /// <summary>myriagent-schedule 的定時訊息（AppController 接到中樞，在 UI 執行緒處理）：對話 id、要求 → 結果；沒接時回錯誤</summary>
    public Func<string, JObject, Task<JObject>>? TimedHandler { get; set; }

    /// <summary>
    /// myriagent-remote 的 conversations 與 send（對話之間互送訊息；AppController 接到中樞，在 UI 執行緒處理）：
    /// 發起的對話 id、要求、同步的現況 → 一行的內容；沒接時回錯誤
    /// </summary>
    public Func<string, RemoteExecPipeRequest, RemoteExecDirectory, Task<JObject>>? ConversationHandler { get; set; }

    /// <summary>
    /// myriagent-remote 的 push 與 pull（代理在電腦之間傳檔案；AppController 接到中樞，中樞自己回 UI 執行緒）：
    /// 發起的對話 id、要求、同步的現況、進度（一行一則）、myriagent-remote 中途結束時取消 → 最後一行的內容；沒接時回錯誤
    /// </summary>
    public Func<string, RemoteExecPipeRequest, RemoteExecDirectory, Action<string>, CancellationToken, Task<JObject>>? FileHandler { get; set; }

    /// <summary>這個對話的權杖（給對話的 CLI 的環境變數）</summary>
    public string TokenFor(string conversationId) => RemoteExecPipeRules.Token(secret, conversationId);

    /// <summary>這次執行認得的金鑰（這次的在前）：app 換版而且留著 CLI 程序時交給新版（RemoteExecSecretStore.Save）</summary>
    public IReadOnlyList<byte[]> ExportSecrets() => new[] { secret }.Concat(inheritedSecrets).ToList();

    /// <summary>權杖是這個對話的：這次執行發的，或上一版發給留下來的 CLI 程序的</summary>
    private bool VerifyToken(string conversationId, string token)
        => RemoteExecPipeRules.VerifyToken(secret, conversationId, token)
           || inheritedSecrets.Any(old => RemoteExecPipeRules.VerifyToken(old, conversationId, token));

    /// <summary>正在服務幾個 run（測試用）</summary>
    internal int SessionCount
    {
        get
        {
            lock (gate)
                return sessions.Count;
        }
    }

    /// <summary>結果最多等多久：指令的上限＋等待同意＋路上的時間</summary>
    internal static TimeSpan ResultLimit(int? timeoutSeconds)
        => TimeSpan.FromSeconds(RemoteExecRules.TimeoutSeconds(timeoutSeconds)) + RemoteExecRules.RelayGrace;

    /// <summary>開始收 myriagent-remote 的連線（只呼叫一次）</summary>
    public void StartPipe()
    {
        lock (gate)
        {
            if (acceptLoop is not null)
                return;
            acceptLoop = Task.Run(() => AcceptLoopAsync(stopping.Token));
            if (inheritedSecrets.Count == 0)
                return;
            inheriting = true;
            _ = EndInheritingAsync();
        }
    }

    /// <summary>
    /// 結束這個 app 之前（換版而且留著對話的 CLI 程序時）：之後 <see cref="Dispose"/> 不停遠端指令，正在等的 myriagent-remote 由新版接著服務
    /// </summary>
    public void BeginHandoff() => handingOff = true;

    /// <summary>正在等的遠端指令（換版時交給新版；含上一版交來、還沒接回的）</summary>
    public IReadOnlyList<RemoteExecRun> ExportRuns()
    {
        lock (gate)
        {
            var runs = sessions.Select(s => new RemoteExecRun(s.Key, s.Value.Conversation)).ToList();
            if (inheriting && inheritedRuns is not null)
                runs.AddRange(inheritedRuns.Where(r => !attachedRuns.Contains(r.Key) && !sessions.ContainsKey(r.Key)).Select(r => new RemoteExecRun(r.Key, r.Value)));
            return runs;
        }
    }

    /// <summary>
    /// 一般的結束、同步停下之前：正在等的遠端指令請那台停止（對話的 CLI 等一下跟著 app 結束，沒有人收了）。以前等到 myriagent-remote 被結束時才要求，
    /// 那時同步已經停了、送不出去，沒有輸出的指令就一直跑到自己的時限
    /// </summary>
    public void CancelRuns()
    {
        if (handingOff)
            return;
        List<string> running;
        lock (gate)
            running = sessions.Where(s => !s.Value.Done.IsCompleted).Select(s => s.Key).ToList();
        foreach (var commandId in running)
            transport.CancelExec(commandId);
    }

    /// <summary>等上一版留下來的 myriagent-remote 的時間到了：沒有人接的指令請那台停止（它的對話程序已經不在了）</summary>
    private async Task EndInheritingAsync()
    {
        try
        {
            await Task.Delay(InheritWindow, time, stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        List<string> abandoned;
        lock (gate)
        {
            inheriting = false;
            // 交來的清單裡沒有人接回的（不管有沒有輸出），加上清單之外卻有輸出的；結束碼已經到了的不必停
            var finished = unclaimed.Where(u => u.Value.Any(c => c.Kind == RemoteExecRules.KindExit)).Select(u => u.Key).ToHashSet(StringComparer.Ordinal);
            abandoned = (inheritedRuns?.Keys ?? Enumerable.Empty<string>()).Where(id => !attachedRuns.Contains(id)).Concat(unclaimed.Keys)
                .Distinct(StringComparer.Ordinal).Where(id => !finished.Contains(id)).ToList();
            unclaimed.Clear();
            unclaimedChars = 0;
            unclaimedReplies.Clear();
        }

        foreach (var commandId in abandoned)
        {
            Log.Info($"上一版送出的遠端執行指令 {commandId} 沒有 myriagent-remote 接著收：要求停止");
            transport.CancelExec(commandId);
        }
    }

    public bool TryDeliverPeerReply(PeerReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        ClientSession? session;
        lock (gate)
        {
            // 接回之前先到的結果留著（別的跨電腦指令的也會經過這裡：照舊回 false，由中樞處理）
            if (!sessions.TryGetValue(reply.CommandId, out session) && inheriting
                && (inheritedRuns?.ContainsKey(reply.CommandId) ?? true) && unclaimedReplies.Count < MaxUnclaimedReplies)
                unclaimedReplies[reply.CommandId] = reply;
        }

        if (session is null)
            return false;
        session.OnResult(reply.Message);
        return true;
    }

    public void DeliverExecReply(ExecChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ClientSession? session;
        var orphan = false;
        lock (gate)
        {
            if (!sessions.TryGetValue(chunk.CommandId, out session))
            {
                if (inheriting)
                    KeepUnclaimed(chunk);
                else if (chunk.Kind != RemoteExecRules.KindExit && !handingOff && orphans.Count < MaxOrphans)
                    orphan = orphans.Add(chunk.CommandId);
            }
        }

        if (orphan)
        {
            Log.Info($"遠端執行指令 {chunk.CommandId} 還在送輸出、這台已經沒有人在收：要求停止");
            transport.CancelExec(chunk.CommandId);
        }

        session?.OnChunk(chunk);
    }

    private const int MaxOrphans = 256;

    private void KeepUnclaimed(ExecChunk chunk)
    {
        var length = chunk.Text?.Length ?? 0;
        if (chunk.Kind != RemoteExecRules.KindExit && unclaimedChars + length > MaxUnclaimedChars)
            return;
        if (!unclaimed.TryGetValue(chunk.CommandId, out var kept))
            unclaimed[chunk.CommandId] = kept = [];
        kept.Add(chunk);
        unclaimedChars += length;
    }

    public void AbortExec(string commandId, bool orphaned) => Runner.Abort(commandId, orphaned);

    public void Dispose()
    {
        stopping.Cancel();
        Runner.Dispose();
        if (handingOff)
            return;   // 正在等的 myriagent-remote：連線斷掉就好，它會接到新版
        List<ClientSession> all;
        lock (gate)
            all = sessions.Values.ToList();
        foreach (var session in all)
            session.Fail(RemoteExecPipeRules.ErrorUnknown, "這台的 Clode Myriagent 結束了，不知道遠端指令有沒有執行完");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"遠端執行指令的本機管道開不起來（{ex.Message}），5 秒後再試");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                return;
            }
            catch (IOException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            _ = HandleClientAsync(server, ct);
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        await using var _ = server;
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(server, utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var output = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        var writing = WriteLoopAsync(server, output.Reader, utf8);
        try
        {
            string? first;
            using (var firstLine = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                firstLine.CancelAfter(TimeSpan.FromSeconds(10));
                first = await reader.ReadLineAsync(firstLine.Token).ConfigureAwait(false);
            }

            var (request, problem) = RemoteExecPipeRules.ParseRequest(first);
            if (request is null)
            {
                output.Writer.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorInvalid, problem!));
                return;
            }

            if (!VerifyToken(request.Conversation, request.Token))
            {
                output.Writer.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorToken,
                    "權杖對不上：myriagent-remote 只能在這台 Clode Myriagent 的對話裡執行（app 更新重開之後，請讓對話重新開始一輪再試）"));
                return;
            }

            // 定時訊息（myriagent-schedule）：不需要配對
            if (request.Op == RemoteExecPipeRules.OpTimed)
            {
                var result = TimedHandler is { } handler
                    ? await handler(request.Conversation, request.Timed!).ConfigureAwait(false)
                    : new JObject { ["ok"] = false, ["message"] = "這台的 Clode Myriagent 沒有開定時訊息" };
                result["t"] = "timed";
                output.Writer.TryWrite(result.ToString(Newtonsoft.Json.Formatting.None));
                return;
            }

            // 接著收上一版送出的 run：不必等同步連上（連上之後段落自己會到）
            if (request.Op == RemoteExecPipeRules.OpAttach)
            {
                await AttachAsync(request, reader, output.Writer, ct).ConfigureAwait(false);
                return;
            }

            var directory = await transport.GetDirectoryAsync().ConfigureAwait(false);

            // 在電腦之間傳檔案（myriagent-remote push／pull）：myriagent-remote 中途結束（讀到結尾）就停止
            if (request.Op is RemoteExecPipeRules.OpPush or RemoteExecPipeRules.OpPull)
            {
                if (FileHandler is not { } files)
                {
                    output.Writer.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorUnknown, "這台的 Clode Myriagent 不支援在電腦之間傳檔案"));
                    return;
                }

                using var gone = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var watcher = WatchEndAsync(reader, gone);
                var writer = output.Writer;
                var result = await files(request.Conversation, request, directory,
                    text => writer.TryWrite(new JObject { ["t"] = "status", ["code"] = "progress", ["text"] = text }.ToString(Newtonsoft.Json.Formatting.None)),
                    gone.Token).ConfigureAwait(false);
                writer.TryWrite(result.ToString(Newtonsoft.Json.Formatting.None));
                return;
            }

            // 對話之間互送訊息（myriagent-remote conversations／send）：未配對也能送給這台的對話
            if (request.Op is RemoteExecPipeRules.OpConversations or RemoteExecPipeRules.OpSend)
            {
                var result = ConversationHandler is { } handler
                    ? await handler(request.Conversation, request, directory).ConfigureAwait(false)
                    : new JObject { ["t"] = "error", ["code"] = RemoteExecPipeRules.ErrorUnknown, ["message"] = "這台的 Clode Myriagent 不支援對話之間互送訊息" };
                output.Writer.TryWrite(result.ToString(Newtonsoft.Json.Formatting.None));
                return;
            }

            if (!directory.Paired || directory.SelfDeviceId is null)
            {
                output.Writer.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorNotPaired, "這台電腦還沒有和 MyriagentHub 配對，沒有其他電腦可以操作"));
                return;
            }

            if (request.Op == RemoteExecPipeRules.OpList)
            {
                output.Writer.TryWrite(RemoteExecPipeRules.Devices(directory));
                return;
            }

            await RunAsync(request, directory, reader, output.Writer, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("處理 myriagent-remote 的要求失敗", ex);
            output.Writer.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorUnknown, "這台的 Clode Myriagent 處理要求時出錯：" + ex.Message));
        }
        finally
        {
            output.Writer.TryComplete();
            try
            {
                await writing.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }

    private async Task RunAsync(RemoteExecPipeRequest request, RemoteExecDirectory directory, StreamReader reader, ChannelWriter<string> output, CancellationToken ct)
    {
        var (device, problem) = RemoteExecPipeRules.Resolve(directory.Devices, request.Device!);
        if (device is null)
        {
            output.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorUnknownDevice, problem!));
            return;
        }

        if (RemoteExecPipeRules.Precheck(device) is { } precheck)
        {
            output.TryWrite(RemoteExecPipeRules.Error(device.Self ? RemoteExecPipeRules.ErrorInvalid : RemoteExecPipeRules.ErrorOffline, precheck));
            return;
        }

        if (!directory.Live)
        {
            output.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorOffline, "這台目前沒有連上 MyriagentHub（或伺服器還不支援遠端執行指令），請稍後再試"));
            return;
        }

        string? label = null;
        try
        {
            label = await conversationTitle(request.Conversation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"取不到對話標題：{ex.Message}");
        }

        var commandId = SyncIds.NewUlid(time.GetUtcNow().ToUnixTimeMilliseconds());
        var session = new ClientSession(output, 0, request.Conversation);
        lock (gate)
            sessions[commandId] = session;
        Log.Info($"對話 {request.Conversation} 經 myriagent-remote 在「{device.Name}」執行指令（{commandId}）：{RemoteExecRunRules.Preview(request.Command!)}");
        output.TryWrite(RemoteExecPipeRules.Accepted(device, commandId));
        transport.SubmitPeerCommand(commandId, RemoteExecPipeRules.Command(device, request, label));
        await ServeAsync(commandId, session, request.TimeoutSeconds, reader, ct).ConfigureAwait(false);
    }

    /// <summary>上一版送出的 run 由這個連線接著收：先補它接上之前到的段落（<see cref="ClientSession"/> 以 seq 略過收過的）</summary>
    private async Task AttachAsync(RemoteExecPipeRequest request, StreamReader reader, ChannelWriter<string> output, CancellationToken ct)
    {
        var commandId = request.CommandId!;
        var session = new ClientSession(output, request.NextSeq, request.Conversation);
        lock (gate)
        {
            // 上一版交來的清單裡沒有（已經結束、不是這個對話下的）：馬上說明，不讓它空等到時限
            if (inheritedRuns is not null && !(inheritedRuns.TryGetValue(commandId, out var owner) && owner == request.Conversation))
            {
                output.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorUnknown, "這個遠端指令已經結束，或不是這個對話下的"));
                return;
            }

            if (sessions.ContainsKey(commandId))
            {
                output.TryWrite(RemoteExecPipeRules.Error(RemoteExecPipeRules.ErrorUnknown, "這個遠端指令已經有別的 myriagent-remote 在收"));
                return;
            }

            output.TryWrite(RemoteExecPipeRules.Attached());
            sessions[commandId] = session;
            attachedRuns.Add(commandId);
            // 在鎖裡補：之後到的段落要排在這些後面
            if (unclaimed.Remove(commandId, out var kept))
            {
                unclaimedChars -= kept.Sum(c => c.Text?.Length ?? 0);
                foreach (var chunk in kept)
                    session.OnChunk(chunk);
            }

            if (unclaimedReplies.Remove(commandId, out var reply))
                session.OnResult(reply.Message);
        }

        Log.Info($"對話 {request.Conversation} 的 myriagent-remote 接著收上一版送出的遠端執行指令 {commandId}（從第 {request.NextSeq} 段）");
        await ServeAsync(commandId, session, request.TimeoutSeconds, reader, ct).ConfigureAwait(false);
    }

    /// <summary>服務一個 run 到它結束：等結束碼、讀 myriagent-remote 送來的停止要求</summary>
    private async Task ServeAsync(string commandId, ClientSession session, int? timeoutSeconds, StreamReader reader, CancellationToken ct)
    {
        try
        {
            // 等結束碼；同時讀 myriagent-remote 送來的 cancel，讀到檔案結尾（myriagent-remote 結束了）就要求那台停止
            using var watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var gone = WatchClientAsync(reader, commandId, watching.Token);
            var limit = Task.Delay(ResultLimit(timeoutSeconds), watching.Token);
            var first = await Task.WhenAny(session.Done, gone, limit).ConfigureAwait(false);
            if (ct.IsCancellationRequested && handingOff)
            {
                // 換版：myriagent-remote 還在等，由新版接著服務
                Log.Info($"遠端執行指令 {commandId} 交給新版接著收");
            }
            else if (first == gone && !session.Done.IsCompleted)
            {
                Log.Info($"myriagent-remote 中途結束：要求停止遠端執行指令 {commandId}");
                transport.CancelExec(commandId);
            }
            else if (first == limit && !session.Done.IsCompleted)
            {
                session.Fail(RemoteExecPipeRules.ErrorUnknown, "等不到那台的結果（連線中斷或那台的 app 結束），不知道指令有沒有執行完");
            }

            watching.Cancel();
        }
        finally
        {
            lock (gate)
                sessions.Remove(commandId);
        }
    }

    /// <summary>push、pull：myriagent-remote 送 cancel、讀到結尾（中途結束）或讀不下去時取消</summary>
    private static async Task WatchEndAsync(StreamReader reader, CancellationTokenSource gone)
    {
        try
        {
            while (await reader.ReadLineAsync(gone.Token).ConfigureAwait(false) is { } line)
            {
                if (line.Contains("\"" + RemoteExecPipeRules.OpCancel + "\"", StringComparison.Ordinal))
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return;
        }

        try
        {
            gone.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>讀 myriagent-remote 之後送的行：cancel 就要求停止（繼續等結束碼）；讀到結尾或讀不下去時結束</summary>
    private async Task WatchClientAsync(StreamReader reader, string commandId, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    return;
                if (line.Contains("\"" + RemoteExecPipeRules.OpCancel + "\"", StringComparison.Ordinal))
                {
                    Log.Info($"myriagent-remote 要求停止遠端執行指令 {commandId}");
                    transport.CancelExec(commandId);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
        catch (OperationCanceledException)
        {
            // 結束碼到了：不再讀
        }
    }

    private static async Task WriteLoopAsync(Stream stream, ChannelReader<string> lines, Encoding encoding)
    {
        await foreach (var line in lines.ReadAllAsync().ConfigureAwait(false))
        {
            var bytes = encoding.GetBytes(line + "\n");
            await stream.WriteAsync(bytes).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
    }

    /// <summary>一個 run 的連線：結果與段落轉成一行一行（依 seq；缺的送 gap、重複的丟掉）</summary>
    private sealed class ClientSession(ChannelWriter<string> output, long firstSeq, string conversation)
    {
        private readonly object gate = new();
        private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long nextSeq = firstSeq;

        public Task Done => done.Task;

        /// <summary>下這個指令的對話</summary>
        public string Conversation { get; } = conversation;

        public void OnResult(JObject message)
        {
            if (message["type"] is not JValue { Value: "commandResult" })
                return;
            var state = message["state"] is JValue { Type: JTokenType.String, Value: string s } ? s : null;
            var text = message["message"] is JValue { Type: JTokenType.String, Value: string m } && m.Length > 0 ? m : null;
            var code = message["code"] is JValue { Type: JTokenType.String, Value: string c } ? c : null;
            switch (state)
            {
                case RemoteResultStates.Done:
                    // 那台接下了：輸出與結束碼走串流
                    break;
                case RemoteResultStates.Rejected:
                    Fail(RemoteExecPipeRules.ErrorRejected, text ?? RejectText(code));
                    break;
                default:
                    Fail(RemoteExecPipeRules.ErrorUnknown, text ?? "不知道那台有沒有執行這個指令（結果不明）");
                    break;
            }
        }

        public void OnChunk(ExecChunk chunk)
        {
            lock (gate)
            {
                if (done.Task.IsCompleted || chunk.Seq < nextSeq)
                    return;
                if (chunk.Seq > nextSeq)
                    output.TryWrite(RemoteExecPipeRules.Gap());
                nextSeq = chunk.Seq + 1;
                output.TryWrite(RemoteExecPipeRules.Chunk(chunk));
                if (chunk.Kind == RemoteExecRules.KindExit)
                    done.TrySetResult();
            }
        }

        public void Fail(string code, string message)
        {
            lock (gate)
            {
                if (done.Task.IsCompleted)
                    return;
                output.TryWrite(RemoteExecPipeRules.Error(code, message));
                done.TrySetResult();
            }
        }

        private static string RejectText(string? code) => code switch
        {
            RemoteResultCodes.Policy => "那台的設定不允許這個指令",
            RemoteResultCodes.Offline => "那台目前不在線上",
            RemoteResultCodes.Unsupported => "那台的 Clode Myriagent 不支援遠端執行指令",
            RemoteResultCodes.Busy => "那台現在很忙，請稍後再試",
            "not_sent" => "這台目前沒有連上伺服器，指令沒有送出",
            "rate_limited" => "送得太快，請稍後再試",
            _ => $"那台拒絕了這個指令（{code ?? "沒有原因"}）",
        };
    }
}
