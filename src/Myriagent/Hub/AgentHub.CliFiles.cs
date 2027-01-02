using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Remote;
using Myriagent.RemoteExec;
using Myriagent.Sync;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

// 代理經 myriagent-remote 在電腦之間傳檔案（2026-11-15 使用者要求「也要讓對話框 agent 可以直接上傳或下載檔案到另一台電腦」）：
// - push：這台的檔或資料夾 → 上傳到伺服器（E4，同電腦狀態面板的上傳）→ 型錄的 devicePut 交給那台 → 等那台的電腦狀態回報存好（xfers 的 saved）。
//   很多個檔時分組同時進行（2027-01-02；以前一個存好才傳下一個，200 個 20 KB 的檔要六分多鐘，時間幾乎都在等那台下一次回報狀態）。
// - pull：那台的檔（deviceFetch → fileRef）或資料夾（deviceTree → deviceFetchMany → fileRefs）→ 以電腦狀態面板的下載（PeerXferJob）存進這台的資料夾。
// 那台照舊驗信封、看「可以操作」的政策與閘門（同在面板上傳檔案）。整個流程在背景執行緒，碰到中樞狀態的一律經 UiAsync 回 UI 執行緒
internal sealed partial class AgentHub
{
    /// <summary>進行中的 push、pull（app 自我更新不自動重啟：FileTransferActive）</summary>
    private int cliFileOps;

    /// <summary>pull 的下載在等結果（transferId → 結果；ReplyPeerXfer 交給它，不送給檢視）</summary>
    private readonly Dictionary<string, TaskCompletionSource<(string State, string? Path, string? Error)>> cliXferWaiters = new(StringComparer.Ordinal);

    /// <summary>pull 同時下載的檔（這台所有的 myriagent-remote 合計，留名額給檔案傳輸視窗的下載）</summary>
    private readonly SemaphoreSlim cliPulls = new(CliFileRules.PullDownloads);

    /// <summary>push 在等那台回報存好：期間這台算「有人在看電腦狀態」，伺服器才把其他電腦的狀態（含 xfers）轉過來</summary>
    private int cliStatsDemand;

    /// <summary>每一台：交給它、還沒確認存好的組（這台所有的 push 合計；兩個對話同時傳到同一台時，合計也不能超過它的狀態列得下的筆數）。UI 執行緒</summary>
    private readonly Dictionary<string, SemaphoreSlim> cliUnconfirmed = new(StringComparer.Ordinal);

    /// <summary>有沒有 myriagent-remote 的 push、pull 在進行（任何執行緒讀）</summary>
    internal bool CliFileTransferActive => Volatile.Read(ref cliFileOps) > 0;

    /// <summary>myriagent-remote 的 push、pull（RemoteExecService 從背景執行緒呼叫）：回一行的內容（{t:"files"} 或 {t:"error"}）；<paramref name="status"/> 送進度給 myriagent-remote</summary>
    internal async Task<JObject> HandleFilesCli(string callerId, RemoteExecPipeRequest request, RemoteExecDirectory directory, Action<string> status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(status);
        var (device, isSelf, deviceName, problem) = ResolveMessageDevice(directory, request.Device!);
        if (problem != null)
            return CliError(RemoteExecPipeRules.ErrorUnknownDevice, problem);
        if (isSelf || device is null)
            return CliError(RemoteExecPipeRules.ErrorInvalid, "這台的檔案直接用一般的檔案操作就好（push、pull 是和其他電腦之間傳檔案）");
        if (!device.Online)
            return CliError(RemoteExecPipeRules.ErrorOffline, $"「{deviceName}」目前不在線上，沒有傳檔案");
        if (!await UiAsync(() => peerSink != null && PeerLive))
            return CliError(RemoteExecPipeRules.ErrorOffline, "這台目前沒有連上伺服器（或伺服器還不支援跨電腦操作），沒有傳檔案");

        Interlocked.Increment(ref cliFileOps);
        try
        {
            Log.Info($"對話 {callerId} 經 myriagent-remote {request.Op}「{deviceName}」：{string.Join("、", request.Paths ?? [])} → {request.To}");
            var outcomes = request.Op == RemoteExecPipeRules.OpPush
                ? await PushFilesAsync(device, request, status, ct)
                : await PullFilesAsync(device, request, status, ct);
            if (outcomes.Problem != null)
                return CliError(outcomes.Code ?? RemoteExecPipeRules.ErrorInvalid, outcomes.Problem);
            var items = new JArray(outcomes.Items.Select(o => new JObject { ["source"] = o.Source, ["saved"] = o.Saved, ["error"] = o.Error }));
            return new JObject { ["t"] = "files", ["device"] = deviceName, ["ok"] = outcomes.Items.All(o => o.Error is null), ["items"] = items };
        }
        catch (OperationCanceledException)
        {
            return CliError(RemoteExecPipeRules.ErrorUnknown, "已停止（myriagent-remote 中途結束）");
        }
        finally
        {
            Interlocked.Decrement(ref cliFileOps);
        }
    }

    private sealed record CliFilesResult(List<CliFileOutcome> Items, string? Problem = null, string? Code = null);

    // ───────────────────────────── push ─────────────────────────────

    private async Task<CliFilesResult> PushFilesAsync(RemoteExecDevice device, RemoteExecPipeRequest request, Action<string> status, CancellationToken ct)
    {
        var (files, problem) = await Task.Run(() => CliFileRules.ExpandLocal(request.Paths!), ct);
        if (files is null)
            return new CliFilesResult([], problem);
        if (await UiAsync(() => PeerUploaderForTest ?? CurrentReplicaMediaSource() as IPeerUploader) is not { } uploader)
            return new CliFilesResult([], "這台目前沒有連上伺服器，沒有傳檔案", RemoteExecPipeRules.ErrorOffline);

        var unconfirmed = await UiAsync(() =>
        {
            SetCliStatsDemand(+1);
            return cliUnconfirmed.TryGetValue(device.Id, out var slots) ? slots : cliUnconfirmed[device.Id] = new SemaphoreSlim(CliFileRules.PushUnconfirmedGroups);
        });
        var push = new CliPush(device, request.To!, files, uploader, unconfirmed, status);
        try
        {
            // 先一個一個送，到有一個被收下為止：資料夾不對、沒開「可以操作」時，其他的檔不必白白上傳到伺服器才被拒
            var saving = new List<Task>();
            var next = 0;
            while (next < files.Count && push.StopReason is null)
            {
                ct.ThrowIfCancellationRequested();
                push.Say($"上傳 {next + 1}/{files.Count}：{files[next].Shown}（{CliFileRules.Size(files[next].Size)}）");
                var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                saving.Add(PushGroupAsync(push, next++, 1, accepted, ct));
                if (await accepted.Task)
                    break;
            }

            // 收下了一個：其餘的分組同時送
            var groups = push.StopReason is null ? CliFileRules.PushGroups(files, next) : [];
            var cursor = -1;
            await Task.WhenAll([.. saving, .. Enumerable.Range(0, Math.Min(groups.Count, CliFileRules.PushWorkers)).Select(_ => WorkAsync())]);

            async Task WorkAsync()
            {
                while (push.StopReason is null && Interlocked.Increment(ref cursor) is var g && g < groups.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    await PushGroupAsync(push, groups[g].Start, groups[g].Count, null, ct);
                }
            }
        }
        finally
        {
            await UiAsync(() => SetCliStatsDemand(-1));
        }

        var items = push.Results.OfType<CliFileOutcome>().ToList();
        if (push.StopReason is { } reason && files.Count - items.Count is > 0 and var rest)
        {
            // 那台以同一個原因連續不收：剩下的不必再一個一個上傳到伺服器才被拒
            Log.Info($"myriagent-remote push「{device.Name}」：連續 {CliFileRules.RefusedStreakLimit} 個檔被拒（{reason}），其餘 {rest} 個不傳");
            items.Add(new CliFileOutcome($"（其餘 {rest} 個檔）", null,
                $"沒有傳：「{device.Name}」以同一個原因連續拒絕了 {CliFileRules.RefusedStreakLimit} 個檔（{reason}）"));
        }

        return new CliFilesResult(items);
    }

    /// <summary>一次 push 的狀態（幾組同時進行，任何執行緒）</summary>
    private sealed class CliPush(RemoteExecDevice device, string folder, List<CliPushFile> files, IPeerUploader uploader, SemaphoreSlim unconfirmed, Action<string> status)
    {
        private readonly object gate = new();

        /// <summary>有結果的，依完成的先後（看那台是不是一直以同一個原因不收）</summary>
        private readonly List<CliFileOutcome> finished = [];

        private volatile string? stopReason;

        private long saidAt;

        public RemoteExecDevice Device { get; } = device;

        public string Folder { get; } = folder;

        public List<CliPushFile> Files { get; } = files;

        public IPeerUploader Uploader { get; } = uploader;

        /// <summary>每個檔的結果（照檔案的順序；沒有傳的是 null）</summary>
        public CliFileOutcome?[] Results { get; } = new CliFileOutcome?[files.Count];

        /// <summary>同時上傳到伺服器的檔</summary>
        public SemaphoreSlim Uploads { get; } = new(CliFileRules.PushUploads);

        /// <summary>大的檔一次只傳一個（一個就用得滿頻寬，同時傳只是大家都慢）</summary>
        public SemaphoreSlim LargeUploads { get; } = new(1);

        /// <summary>交給那台、還沒確認存好的組（同一台的 push 共用）</summary>
        public SemaphoreSlim Unconfirmed { get; } = unconfirmed;

        /// <summary>那台一直以同一個原因不收：之後的不傳</summary>
        public string? StopReason => stopReason;

        public void Finish(int index, CliFileOutcome outcome)
        {
            lock (gate)
            {
                Results[index] = outcome;
                finished.Add(outcome);
                stopReason ??= CliFileRules.PushStopReason(finished);
                if (finished.Count < Files.Count)
                    Progress(() => $"傳好 {finished.Count(o => o.Error is null)}/{Files.Count} 個檔");
            }
        }

        public void Say(string text)
        {
            lock (gate)
            {
                saidAt = Environment.TickCount64;
                status(text);
            }
        }

        /// <summary>進度（隔 <see cref="CliFileRules.ProgressInterval"/> 才送一行：每一行都進到代理的上下文）</summary>
        public void Progress(Func<string> text)
        {
            lock (gate)
            {
                if (Environment.TickCount64 - saidAt >= (long)CliFileRules.ProgressInterval.TotalMilliseconds)
                    Say(text());
            }
        }
    }

    /// <summary>
    /// 一組檔（同一個子資料夾）：上傳到伺服器、一次交給那台、等它存好，每個檔的結果記進 <paramref name="push"/>。
    /// <paramref name="accepted"/>：那台收下了給 true，沒有收下（上傳失敗、被拒）給 false
    /// </summary>
    private async Task PushGroupAsync(CliPush push, int start, int count, TaskCompletionSource<bool>? accepted, CancellationToken ct)
    {
        try
        {
            var uploads = await Task.WhenAll(Enumerable.Range(start, count).Select(i => PushUploadAsync(push, i, ct)));
            var waiting = new Dictionary<string, int>(StringComparer.Ordinal);
            var entries = new JArray();
            for (var i = 0; i < count; i++)
            {
                if (uploads[i] is not { } entry)
                    continue;
                entries.Add(entry);
                waiting[entry.Value<string>("uploadId")!] = start + i;
            }

            if (waiting.Count == 0)
                return;
            await push.Unconfirmed.WaitAsync(ct);
            try
            {
                if (push.StopReason is not null || !await PushHandOverAsync(push, push.Files[start].Subfolder, entries, waiting))
                    return;
                accepted?.TrySetResult(true);
                await PushWaitSavedAsync(push, waiting, ct);
            }
            finally
            {
                push.Unconfirmed.Release();
            }
        }
        finally
        {
            accepted?.TrySetResult(false);
        }
    }

    /// <summary>一個檔上傳到伺服器；成功回 devicePut 的一筆，失敗記下結果、回 null</summary>
    private static async Task<JObject?> PushUploadAsync(CliPush push, int index, CancellationToken ct)
    {
        var f = push.Files[index];
        var large = f.Size > CliFileRules.PushLargeFile ? push.LargeUploads : null;
        if (large is not null)
            await large.WaitAsync(ct);
        try
        {
            await push.Uploads.WaitAsync(ct);
            try
            {
                var uploadId = SyncIds.NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                var uploaded = await push.Uploader.UploadAsync(uploadId, f.Path, null, ct);
                var (entry, problem) = CliFileRules.UploadEntry(uploaded.Status, uploaded.Json, uploadId, f.Name);
                if (entry is null)
                    push.Finish(index, new CliFileOutcome(f.Path, null, problem));
                return entry;
            }
            finally
            {
                push.Uploads.Release();
            }
        }
        finally
        {
            large?.Release();
        }
    }

    /// <summary>上傳好的一組交給那台（devicePut）；收下回 true，沒有收下就記下每個檔的結果</summary>
    private async Task<bool> PushHandOverAsync(CliPush push, string subfolder, JArray entries, Dictionary<string, int> waiting)
    {
        var device = push.Device;
        var put = new JObject
        {
            ["cmd"] = RemoteCommandCatalog.DevicePut,
            ["deviceId"] = device.Id,
            ["requestId"] = "cp-" + waiting.Keys.First(),
            ["folder"] = push.Folder,
            ["uploads"] = entries,
        };
        if (subfolder.Length > 0)
            put[RemoteCommandCatalog.DevicePutSubfolder] = subfolder;
        var replies = await PeerExchangeAsync(put, m => m.Value<string>("type") == "commandResult", TimeSpan.FromMilliseconds(PeerHubRules.PendingMs));
        var result = replies?.LastOrDefault();
        if (result?.Value<string>("state") == RemoteResultStates.Done)
            return true;
        var problem = result is null
            ? $"等不到「{device.Name}」的結果，不知道檔案有沒有收下"
            : result.Value<string>("message") ?? $"「{device.Name}」拒絕了（{result.Value<string>("code") ?? "沒有原因"}；那台要開「可以操作」）";
        foreach (var index in waiting.Values)
            push.Finish(index, new CliFileOutcome(push.Files[index].Path, null, problem, Refused: result is not null));
        return false;
    }

    /// <summary>
    /// 那台接下了：在背景從伺服器下載、存檔，進度與結果在它的電腦狀態（xfers）。每收到新的一份狀態就看一次；
    /// 整組 <see cref="CliFileRules.SaveStallLimit"/> 都沒有進展就放棄（同一組是依序存的，後面的會等前面的）
    /// </summary>
    private async Task PushWaitSavedAsync(CliPush push, Dictionary<string, int> waiting, CancellationToken ct)
    {
        var (device, folder) = (push.Device, push.Folder);
        var total = waiting.Values.Sum(i => push.Files[i].Size);
        long stored = 0, lastDone = -1;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lastChange = Environment.TickCount64;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (arrived, xfers) = await UiAsync(() => (remoteStatsArrived.Task, RemoteXfers(device.Id)));
            var left = waiting.Count;
            var done = 0L;
            foreach (var x in xfers ?? [])
            {
                if (!waiting.TryGetValue(x.Id, out var index))
                    continue;
                var f = push.Files[index];
                seen.Add(x.Id);
                if (x.State is not ("saved" or "failed"))
                {
                    done += x.Done;
                    continue;
                }

                waiting.Remove(x.Id);
                stored += f.Size;
                var name = x.Saved ?? x.Name;
                push.Finish(index, x.State == "saved"
                    ? new CliFileOutcome(f.Path, LocalPathRules.JoinRelative(folder, f.Subfolder.Length == 0 ? name : f.Subfolder + "\\" + name), null)
                    : new CliFileOutcome(f.Path, null, $"「{device.Name}」存檔失敗（下載或寫入出錯）"));
            }

            if (waiting.Count == 0)
                return;
            done += stored;
            if (done != lastDone || waiting.Count != left)
            {
                lastDone = done;
                lastChange = Environment.TickCount64;
            }
            else if (Environment.TickCount64 - lastChange > (long)CliFileRules.SaveStallLimit.TotalMilliseconds)
            {
                foreach (var (id, index) in waiting)
                {
                    push.Finish(index, new CliFileOutcome(push.Files[index].Path, null,
                        $"「{device.Name}」{(seen.Contains(id) ? "存檔的進度停住了" : "一直沒有回報接收的進度")}，不知道檔案有沒有存好"));
                }

                return;
            }

            if (push.Files.Count == 1)
                push.Progress(() => $"「{device.Name}」接收中：{CliFileRules.Size(done)}／{CliFileRules.Size(total)}");
            await Task.WhenAny(arrived, Task.Delay(1000, ct));
        }
    }

    /// <summary>其他電腦最近一次回報的接收狀態（UI 執行緒）</summary>
    private IReadOnlyList<XferStats>? RemoteXfers(string deviceId) => remoteStats.FirstOrDefault(e => e.DeviceId == deviceId)?.Stats.Xfers;

    /// <summary>push 等結果期間算「有人在看電腦狀態」（UI 執行緒）</summary>
    private bool SetCliStatsDemand(int delta)
    {
        var before = monitorViews.Count > 0 || cliStatsDemand > 0;
        cliStatsDemand = Math.Max(0, cliStatsDemand + delta);
        var now = monitorViews.Count > 0 || cliStatsDemand > 0;
        if (now != before)
            sync?.OnMonitorWatchChanged(now);
        return now;
    }

    // ───────────────────────────── pull ─────────────────────────────

    private async Task<CliFilesResult> PullFilesAsync(RemoteExecDevice device, RemoteExecPipeRequest request, Action<string> status, CancellationToken ct)
    {
        var to = request.To!.Trim();
        if (!Path.IsPathFullyQualified(to) || !AgentAttachmentRules.IsLocalDrivePath(to))
            return new CliFilesResult([], $"存檔的資料夾「{to}」要是這台本機磁碟上的完整路徑");
        try
        {
            Directory.CreateDirectory(to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CliFilesResult([], $"建不了存檔的資料夾「{to}」：{ex.Message}");
        }

        var items = new List<CliFileOutcome>();
        var seq = 0;
        foreach (var path in request.Paths!)
        {
            ct.ThrowIfCancellationRequested();
            status($"向「{device.Name}」要 {path}");
            var rid = "cf-" + ++seq;
            var fetched = await PeerExchangeAsync(new JObject { ["cmd"] = RemoteCommandCatalog.DeviceFetch, ["deviceId"] = device.Id, ["requestId"] = rid, ["path"] = path },
                m => IsFailedResult(m) || m.Value<string>("type") == "fileRef" && m.Value<string>("requestId") == rid, TimeSpan.FromMilliseconds(PeerHubRules.PendingMs));
            var reply = fetched?.LastOrDefault();
            if (reply is null)
            {
                items.Add(new CliFileOutcome(path, null, $"等不到「{device.Name}」的結果"));
                continue;
            }

            if (IsFailedResult(reply))
            {
                items.Add(new CliFileOutcome(path, null, reply.Value<string>("message") ?? $"「{device.Name}」拒絕了（{reply.Value<string>("code") ?? "沒有原因"}；那台要開「可以操作」）"));
                continue;
            }

            if (reply.Value<string>("url") is { Length: > 0 } url)
            {
                status($"下載 {reply.Value<string>("name")}（{CliFileRules.Size(reply.Value<long?>("size") ?? 0)}）");
                items.Add(await PullOneAsync(path, url, reply.Value<string>("name"), to, string.Empty, status, ct));
                continue;
            }

            // 不是檔（或讀不了）：試著當資料夾整個下載
            var folder = await PullFolderAsync(device, path, to, status, items, ct);
            if (folder != null)
                items.Add(new CliFileOutcome(path, null, reply.Value<string>("error") is { Length: > 0 } fileError && folder.Contains("不是資料夾", StringComparison.Ordinal) ? fileError : folder));
        }

        return new CliFilesResult(items);
    }

    /// <summary>整個資料夾：列檔、每 200 個要一次下載參照、幾個同時下載（結果加進 <paramref name="items"/>）；列不出來回原因</summary>
    private async Task<string?> PullFolderAsync(RemoteExecDevice device, string path, string to, Action<string> status, List<CliFileOutcome> items, CancellationToken ct)
    {
        var rid = "ct-" + SyncIds.NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var listed = await PeerExchangeAsync(new JObject { ["cmd"] = RemoteCommandCatalog.DeviceTree, ["deviceId"] = device.Id, ["requestId"] = rid, ["path"] = path },
            m => IsFailedResult(m) || m.Value<string>("type") == "fileTree" && m.Value<string>("requestId") == rid, TimeSpan.FromMilliseconds(PeerHubRules.PendingMs));
        if (listed?.LastOrDefault() is not { } tree || IsFailedResult(tree))
            return listed?.LastOrDefault()?.Value<string>("message") ?? $"「{device.Name}」沒有回應";
        if (tree.Value<string>("root") is not { Length: > 0 } root)
            return tree.Value<string>("error") is { Length: > 0 } error ? error + "（不是資料夾，或讀不了）" : "不是資料夾，或讀不了";
        var name = tree.Value<string>("name") is { Length: > 0 } n ? n : LocalPathRules.NameOf(root);
        var files = (tree["files"] as JArray ?? []).OfType<JObject>().Select(f => f.Value<string>("path")).OfType<string>().ToList();
        if (files.Count > CliFileRules.MaxFiles)
            return $"資料夾裡有 {files.Count} 個檔，一次最多 {CliFileRules.MaxFiles} 個";
        // 那台只列出一部分（檔案太多、列太久）：照樣抓列出來的，但要說清楚少了——以前結果是成功，少掉的檔沒有人知道
        if (tree.Value<bool?>("truncated") == true)
            items.Add(new CliFileOutcome(path, null, $"「{name}」太大，那台只列出 {files.Count} 個檔，其餘的沒有下載：請改成一個一個子資料夾抓"));
        if (files.Count == 0)
        {
            Directory.CreateDirectory(Path.Combine(to, name));
            items.Add(new CliFileOutcome(path, Path.Combine(to, name), null));
            return null;
        }

        status($"資料夾「{name}」有 {files.Count} 個檔");
        var index = 0;
        var saidAt = Environment.TickCount64;
        foreach (var batch in files.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            var mid = "cm-" + SyncIds.NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var got = await PeerExchangeAsync(new JObject
            {
                ["cmd"] = RemoteCommandCatalog.DeviceFetchMany, ["deviceId"] = device.Id, ["requestId"] = mid, ["root"] = root,
                ["pathsJson"] = new JArray(batch).ToString(Newtonsoft.Json.Formatting.None),
            }, m => IsFailedResult(m) || m.Value<string>("type") == "fileRefs" && m.Value<string>("requestId") == mid, TimeSpan.FromMilliseconds(PeerHubRules.PendingMs));
            if (got?.LastOrDefault() is not { } refs || IsFailedResult(refs))
            {
                var why = got?.LastOrDefault()?.Value<string>("message") ?? $"「{device.Name}」沒有回應";
                items.AddRange(batch.Select(p => new CliFileOutcome(LocalPathRules.JoinRelative(root, p), null, why)));
                continue;
            }

            var wanted = (refs["refs"] as JArray ?? []).OfType<JObject>().ToList();
            var outcomes = new CliFileOutcome[wanted.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, wanted.Count), new ParallelOptions { MaxDegreeOfParallelism = CliFileRules.PullDownloads, CancellationToken = ct },
                async (i, token) =>
                {
                    var rel = wanted[i].Value<string>("path") ?? string.Empty;
                    var source = LocalPathRules.JoinRelative(root, rel);
                    var n = Interlocked.Increment(ref index);
                    var said = Interlocked.Read(ref saidAt);
                    if (Environment.TickCount64 - said >= (long)CliFileRules.ProgressInterval.TotalMilliseconds
                        && Interlocked.CompareExchange(ref saidAt, Environment.TickCount64, said) == said)
                        status($"下載 {n}/{files.Count}：{name}\\{rel}");
                    outcomes[i] = wanted[i].Value<string>("url") is { Length: > 0 } url
                        ? await PullOneAsync(source, url, wanted[i].Value<string>("name"), to, DeviceFolderRules.CleanSubfolder(CliFileRules.PullSubfolder(name, rel)) ?? name, status, token)
                        : new CliFileOutcome(source, null, wanted[i].Value<string>("error") ?? "那台不給這個檔");
                });
            items.AddRange(outcomes);
        }

        return null;
    }

    /// <summary>一個檔：以電腦狀態面板的下載（PeerXferJob）存進 <paramref name="to"/>（加上子資料夾），等它結束</summary>
    private async Task<CliFileOutcome> PullOneAsync(string source, string url, string? name, string to, string subfolder, Action<string> status, CancellationToken ct)
    {
        if (ReplicaMediaRules.KeyOfRelativeUrl(url) is not { Purpose: MediaPurposes.File } file)
            return new CliFileOutcome(source, null, "那台給的下載連結不對");
        await cliPulls.WaitAsync(ct);
        try
        {
            return await PullSaveAsync(source, file.Key, name, to, subfolder, status, ct);
        }
        finally
        {
            cliPulls.Release();
        }
    }

    private async Task<CliFileOutcome> PullSaveAsync(string source, string key, string? name, string to, string subfolder, Action<string> status, CancellationToken ct)
    {
        const string Full = "同時下載的檔案太多，請稍候再試";
        var transferId = SyncIds.NewUlid(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var done = new TaskCompletionSource<(string State, string? Path, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? Start()
        {
            if (disposed || PeerXferSource() is null)
                return "這台目前沒有連上伺服器";
            if (peerXfers.Count >= MaxPeerXfers)
                return Full;
            var target = subfolder.Length == 0 ? to : LocalPathRules.JoinRelative(to, subfolder);
            cliXferWaiters[transferId] = done;
            RunPeerXfer(new PeerXferJob(transferId, key, name, to, target, CreateBase: false, DeviceTransferRules.PartPath(target, transferId)), resume: false);
            return null;
        }

        var started = await UiAsync(Start);
        // 檔案傳輸視窗的下載占滿了：等它空出來（以前直接算失敗）
        for (var tries = 0; started == Full && tries < 120; tries++)
        {
            await Task.Delay(500, ct);
            started = await UiAsync(Start);
        }

        if (started != null)
            return new CliFileOutcome(source, null, started);

        using var cancel = ct.Register(() => host.BeginInvoke(() =>
        {
            if (peerXfers.TryGetValue(transferId, out var job))
                job.Cts?.Cancel();
        }));
        var waited = 0;
        while (await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken.None)) != done.Task)
        {
            waited += 15;
            status($"下載中（已經 {waited} 秒）：{name}");
        }

        var (state, path, error) = await done.Task;
        return state == "done" ? new CliFileOutcome(source, path, null) : new CliFileOutcome(source, null, state == "cancelled" ? "已停止" : error ?? "下載失敗");
    }

    /// <summary>結果是 commandResult 而且不是 done（被拒、結果不明）</summary>
    private static bool IsFailedResult(JObject m) => m.Value<string>("type") == "commandResult" && m.Value<string>("state") != RemoteResultStates.Done;

    /// <summary>ReplyPeerXfer 開頭：是 pull 在等的下載就交給它（結束的狀態才算），回 true（不送給檢視）</summary>
    private bool TryDeliverCliXfer(string transferId, string state, string? path, string? error)
    {
        if (!cliXferWaiters.TryGetValue(transferId, out var waiter))
            return false;
        if (state is "done" or "failed" or "cancelled")
        {
            cliXferWaiters.Remove(transferId);
            waiter.TrySetResult((state, path, error));
        }

        return true;
    }
}
