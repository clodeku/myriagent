using Myriagent.Agents;
using Myriagent.Background;
using Myriagent.Core;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 背景工作健檢（2026-12-19 使用者要求：偶爾有跑了非常久的背景工作，懷疑是壞掉了，要有檢查機制，真的壞掉就去檢查與修正）。
/// 維護計時器約每分鐘讓探針（<see cref="IBackgroundHealthProbe"/>，背景執行緒）把每個對話的背景工作對到作業系統的程序，
/// 看程序還在不在、有沒有在用 CPU、有沒有在監聽連接埠，推進每個背景工作的狀態（BackgroundHealthRules）：
/// 標頭的 <c>background.tasks[].health</c> 讓網頁分得出伺服器、沒有動靜、程序已經不在；可疑的（BackgroundWatchRules.Due）
/// 在對話閒置時隱藏送出一則檢查訊息，請那個對話的代理確認、壞了就修（設定 backgroundWatch，預設開；次數有上限、記在 meta 的 BackgroundWatch）。
/// 「詳細」對話框的「請代理檢查」（taskCheck）送同一則訊息。只管這台、目前的會話回報的背景工作（副本、換帳戶時留守的舊程序的不管）。
/// 中樞預設沒接（不取樣、不檢查），只有 AppController 以 AttachBackgroundHealth 接上；測試用假的探針
/// </summary>
internal sealed partial class AgentHub
{
    private sealed partial class ConversationState
    {
        /// <summary>各背景工作的健康狀態（鍵是 HealthIds 給的 id）與它們是哪個會話的（換了會話就從頭來）；只在記憶體</summary>
        public Dictionary<string, WorkHealth> BackgroundHealth = new(StringComparer.Ordinal);
        public IAgentSession? BackgroundHealthSession;
    }

    /// <summary>兩次取樣至少隔這麼久（維護每 30 秒一次：約每分鐘取樣一次）</summary>
    internal static readonly TimeSpan BackgroundHealthInterval = TimeSpan.FromSeconds(50);

    /// <summary>自動檢查之前對話要靜止這麼久（一輪剛結束、背景工作剛回報時不搶著送）</summary>
    internal static readonly TimeSpan BackgroundWatchSettle = TimeSpan.FromMinutes(2);

    private IBackgroundHealthProbe? healthProbe;
    private bool healthSampling;
    private DateTime? healthSampledAt;
    private Task healthTask = Task.CompletedTask;

    /// <summary>接上背景工作健檢的探針（只呼叫一次）</summary>
    internal void AttachBackgroundHealth(IBackgroundHealthProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        healthProbe = probe;
    }

    /// <summary>測試用：最近一次取樣（含回 UI 執行緒套用）完成</summary>
    internal Task BackgroundHealthSettled => healthTask;

    /// <summary>維護（每 30 秒）：有背景工作的本機對話取樣一次；沒有的把留著的狀態清掉</summary>
    private void TickBackgroundHealth(DateTime now)
    {
        if (healthProbe is not { } probe || healthSampling || disposed)
            return;
        if (healthSampledAt is { } last && now >= last && now - last < BackgroundHealthInterval)
            return;
        var targets = HealthTargets(now);
        if (targets.Count == 0)
            return;
        healthSampledAt = now;
        healthSampling = true;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        healthTask = done.Task;
        _ = Task.Run(() =>
        {
            IReadOnlyDictionary<string, IReadOnlyList<HealthReading>>? readings = null;
            try
            {
                readings = probe.Sample(targets);
            }
            catch (Exception ex)
            {
                Log.Warn("背景工作健檢取樣失敗：" + ex.Message);
            }
            host.BeginInvoke(() =>
            {
                healthSampling = false;
                try
                {
                    if (!disposed && readings != null)
                        ApplyBackgroundHealth(readings, now);
                }
                finally
                {
                    done.TrySetResult();
                }
            });
        });
    }

    /// <summary>要取樣的對話與背景工作（UI 執行緒）；順便清掉已經沒有背景工作、換了會話的對話留著的狀態</summary>
    private List<HealthTarget> HealthTargets(DateTime now)
    {
        var targets = new List<HealthTarget>();
        foreach (var c in conversations.Values)
        {
            var work = c.IsReplica || c.IsDraft ? null : BackgroundOf(c);
            if (work == null)
            {
                if (c.BackgroundHealth.Count > 0)
                    c.BackgroundHealth = new Dictionary<string, WorkHealth>(StringComparer.Ordinal);
                c.BackgroundHealthSession = null;
                continue;
            }
            if (!ReferenceEquals(c.BackgroundHealthSession, c.Session))
            {
                c.BackgroundHealth = new Dictionary<string, WorkHealth>(StringComparer.Ordinal);
                c.BackgroundHealthSession = c.Session;
            }
            var ids = HealthIds(c, work);
            foreach (var gone in c.BackgroundHealth.Keys.Where(k => !ids.Contains(k)).ToList())
                c.BackgroundHealth.Remove(gone);
            var works = new List<HealthWorkTarget>(work.Tools.Count);
            for (int i = 0; i < work.Tools.Count; i++)
            {
                var tool = work.Tools[i];
                c.BackgroundHealth.TryGetValue(ids[i], out var health);
                // 只有指令找得到程序（子代理、Monitor、計時器不是程序）
                var command = tool.ToolKind == "bash" ? BackgroundTaskDetailRules.SplitCommand(tool.Detail, tool.Title).Command : null;
                works.Add(new HealthWorkTarget(ids[i], command, BackgroundStart(c, i, now).ToFileTimeUtc(), health?.Root, health?.Members ?? [], health?.Firm ?? false));
            }
            targets.Add(new HealthTarget(c.Meta.Id, c.Session?.ActivitySource?.ProcessId ?? 0, works));
        }
        return targets;
    }

    /// <summary>
    /// 各背景工作的 id（和 Tools 同順序）：標頭的 key＋開始的時間（同一個會話裡一個背景工作的開始時間不變；同樣說明、同時開始的再加序號）
    /// </summary>
    private static List<string> HealthIds(ConversationState c, AgentBackgroundWorkEvent work)
    {
        var ids = new List<string>(work.Tools.Count);
        for (int i = 0; i < work.Tools.Count; i++)
        {
            var id = BackgroundTaskDetailRules.Key(work.Tools[i]) + "@" + (i < c.BackgroundStarts.Count ? c.BackgroundStarts[i].Ticks : 0);
            var unique = id;
            for (int n = 2; ids.Contains(unique); n++)
                unique = id + "#" + n;
            ids.Add(unique);
        }
        return ids;
    }

    private static string HealthKeyOf(string id) => id[..id.IndexOf('@')];

    private static DateTime BackgroundStart(ConversationState c, int index, DateTime now)
        => index < c.BackgroundStarts.Count ? c.BackgroundStarts[index] : c.BackgroundSince ?? now;

    /// <summary>取樣的結果回到 UI 執行緒：推進狀態、狀態變了就重送標頭與記日誌，再看要不要請代理檢查</summary>
    private void ApplyBackgroundHealth(IReadOnlyDictionary<string, IReadOnlyList<HealthReading>> readings, DateTime now)
    {
        foreach (var (conversationId, list) in readings)
        {
            // 取樣期間換了會話、背景工作都結束了：這份不算
            if (!conversations.TryGetValue(conversationId, out var c) || BackgroundOf(c) is not { } work || !ReferenceEquals(c.BackgroundHealthSession, c.Session))
                continue;
            var ids = HealthIds(c, work);
            bool changed = false;
            foreach (var reading in list)
            {
                int index = ids.IndexOf(reading.Id);
                if (index < 0)
                    continue;
                c.BackgroundHealth.TryGetValue(reading.Id, out var previous);
                var next = BackgroundHealthRules.Advance(previous, reading, now);
                c.BackgroundHealth[reading.Id] = next;
                if (!JToken.DeepEquals(BackgroundHealthRules.View(previous), BackgroundHealthRules.View(next)))
                    changed = true;
                if (previous?.State != next.State && !(previous == null && next.State == BackgroundHealthState.Unknown))
                {
                    Journal("bg.health", c, new JObject
                    {
                        ["tool"] = BackgroundJournalRules.Tool(work.Tools[index]),
                        ["from"] = previous != null ? BackgroundHealthRules.StateName(previous.State) ?? "unknown" : null,
                        ["to"] = BackgroundHealthRules.StateName(next.State) ?? "unknown",
                        ["sec"] = BackgroundJournalRules.Seconds(now - BackgroundStart(c, index, now)),
                        ["pid"] = next.Root?.Pid,
                        ["program"] = next.RootName,
                        ["procs"] = next.Members.Count > 0 ? next.Members.Count : null,
                        ["ports"] = next.Ports.Count > 0 ? new JArray(next.Ports.Take(BackgroundHealthRules.MaxPorts)) : null,
                    });
                }
            }
            if (changed)
                MarkHeaderDirty(c);
        }
        // 探針讀不到的（不是指令、讀不到程序表）照樣看：看不出狀態的只看執行了多久
        foreach (var c in conversations.Values.ToList())
            TryBackgroundWatch(c, now);
    }

    /// <summary>標頭 background.tasks[].key → 那個說明的背景工作裡最需要注意的那一個的狀態</summary>
    private static Dictionary<string, WorkHealth> HealthByKey(ConversationState c)
    {
        var byKey = new Dictionary<string, WorkHealth>(StringComparer.Ordinal);
        if (c.BackgroundHealth.Count == 0 || !ReferenceEquals(c.BackgroundHealthSession, c.Session))
            return byKey;
        foreach (var group in c.BackgroundHealth.GroupBy(p => HealthKeyOf(p.Key), StringComparer.Ordinal))
        {
            if (BackgroundHealthRules.Worst(group.Select(p => p.Value)) is { } worst)
                byKey[group.Key] = worst;
        }
        return byKey;
    }

    /// <summary>這個對話的背景工作現在看到的樣子（BackgroundWatchRules 用；和 Tools 同順序）</summary>
    private List<BackgroundWatchRules.Work> WatchWorks(ConversationState c, AgentBackgroundWorkEvent work, DateTime now)
    {
        var ids = HealthIds(c, work);
        bool own = ReferenceEquals(c.BackgroundHealthSession, c.Session);
        var works = new List<BackgroundWatchRules.Work>(work.Tools.Count);
        for (int i = 0; i < work.Tools.Count; i++)
        {
            var tool = work.Tools[i];
            var health = own && c.BackgroundHealth.TryGetValue(ids[i], out var h) ? h : null;
            var started = BackgroundStart(c, i, now);
            // app 重開、接回程序之後回報的開始時間會重來：對得到程序就看根程序什麼時候建立的
            if (health?.Root is { } root && DateTime.FromFileTimeUtc(root.CreatedAt).ToLocalTime() is var created && created < started)
                started = created;
            works.Add(new BackgroundWatchRules.Work(BackgroundTaskDetailRules.Key(tool), BackgroundWatchRules.Label(tool), health?.State ?? BackgroundHealthState.Unknown,
                started, health?.Since ?? now, health?.Ports ?? [], health?.Root?.Pid, health?.Members.Count ?? 0));
        }
        return works;
    }

    /// <summary>
    /// 現在能不能自動送檢查訊息給這個對話：閒置的本機對話、沒有別的事在等（等你回應、排隊的訊息、換版、換帳戶、等額度、過載重試、
    /// 背景指令的結果還沒交給代理），而且靜止了一陣子
    /// </summary>
    private bool CanBackgroundWatch(ConversationState c, DateTime now)
        => IsLive(c) && !c.IsReplica && c.Meta.Ephemeral != true && !c.Running && c.Session != null
           && c.WaitingCount == 0 && !AwaitsUser(c) && c.Queue.Count == 0 && c.Restart.Plan == null && !IsRestartInFlight(c) && !IsCliUpdateBlocking(c.Meta.Provider)
           && c.PendingBackgroundFinished.Count == 0 && c.PendingBackgroundCheck == null && c.PausedQuestion == null && c.Meta.QuotaWait == null
           && c.OverloadRetryTicket == 0 && c.PendingAccountSwitch == null && c.Meta.DeferredAccount == null && !c.BackgroundStopping
           && now - c.LastActivity >= BackgroundWatchSettle;

    /// <summary>帳戶還有額度可以花在檢查上（用完的、每週額度剩不到 10% 的不自動檢查）</summary>
    private bool BackgroundWatchAffordable(ConversationState c)
        => accounts.Find(c.Meta.AccountId) is { } account
           && !(ExhaustedFor(c.Meta.Model).TryGetValue(account.Id, out var until) && until > DateTimeOffset.Now)
           && !(WeeklyRemaining(account) < BackgroundWatchRules.MinWeeklyRemaining);

    /// <summary>有可疑的背景工作、現在又方便就請代理檢查（設定 backgroundWatch）</summary>
    private void TryBackgroundWatch(ConversationState c, DateTime now)
    {
        if (!settings.BackgroundWatch || c.IsDraft || BackgroundOf(c) is not { } work || !CanBackgroundWatch(c, now))
            return;
        var works = WatchWorks(c, work, now);
        var log = c.Meta.BackgroundWatch;
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var w in works)
        {
            var (checks, at) = BackgroundWatchRules.ChecksOf(log, w.Key, w.StartedAt);
            if (BackgroundWatchRules.Due(w, checks, at, now) is { } reason)
                reasons.TryAdd(w.Key, reason);
        }
        if (reasons.Count == 0 || !BackgroundWatchRules.CanSend(log?.Sent, new DateTimeOffset(now)) || !BackgroundWatchAffordable(c))
            return;
        SendBackgroundWatch(c, works, reasons, now, manual: false);
    }

    /// <summary>記下這次檢查、隱藏送出檢查訊息（對話裡加一則提示）</summary>
    private void SendBackgroundWatch(ConversationState c, List<BackgroundWatchRules.Work> works, Dictionary<string, string> reasons, DateTime now, bool manual)
    {
        var log = c.Meta.BackgroundWatch;
        // 以前同樣說明的另一個背景工作留下的紀錄：從頭算
        var fresh = works.Where(w => reasons.ContainsKey(w.Key) && BackgroundWatchRules.ChecksOf(log, w.Key, w.StartedAt).Checks == 0).Select(w => w.Key).ToHashSet(StringComparer.Ordinal);
        c.Meta.BackgroundWatch = BackgroundWatchRules.Record(log, reasons.Keys, fresh, works.Select(w => w.Key).ToHashSet(StringComparer.Ordinal), new DateTimeOffset(now), automatic: !manual);
        Log.Info($"對話 {c.Meta.Id} 的背景工作健檢：{(manual ? "使用者要求" : "自動")}請代理檢查 {reasons.Count} 個（{string.Join("、", reasons.Values.Distinct())}）");
        Journal("bg.watch", c, new JObject
        {
            ["manual"] = manual ? true : null,
            ["count"] = works.Count,
            ["due"] = new JArray(works.Where(w => reasons.ContainsKey(w.Key)).Select(w => new JObject
            {
                ["title"] = BackgroundJournalRules.Clip(w.Label),
                ["why"] = reasons[w.Key],
                ["state"] = BackgroundHealthRules.StateName(w.State) ?? "unknown",
                ["sec"] = BackgroundJournalRules.Seconds(now - w.StartedAt),
                ["checks"] = c.Meta.BackgroundWatch.Works.FirstOrDefault(e => e.Key == w.Key)?.Checks,
            })),
        });
        SaveConversation(c, saveItems: false);
        _ = SendCoreAsync(c, BackgroundWatchRules.CheckText(works, reasons, now, manual), new List<AgentAttachment>(),
            hiddenNotice: BackgroundWatchRules.Notice(works, reasons, now, manual), hiddenNoticeKind: AgentNoticeKind.BackgroundTask, rememberLocal: false, returnHome: false);
    }

    /// <summary>
    /// 「詳細」對話框的「請代理檢查」（taskCheck；docs/web-protocol.md）：請這個對話的代理檢查這一個背景工作。
    /// 只認目前回報的背景工作；代理正忙、在等你回應、正在換版時只提示送指令的視窗
    /// </summary>
    private void CheckBackgroundTask(IAgentView view, ConversationState? c, string? key)
    {
        if (c == null || c.IsReplica || c.IsDraft || string.IsNullOrEmpty(key))
            return;
        var work = c.Session != null ? BackgroundOf(c) : null;
        if (work == null || FindTool(work.Tools, key) < 0)
        {
            Toast(FindCarriedDetail(c, key) != null ? "這個背景工作在換帳戶之前的程序裡執行，現在的代理檢查不到它" : "這個背景工作已經結束了", view: view);
            return;
        }
        string? busy = c.Running ? "代理這一輪還在執行，結束後再按一次"
            : c.WaitingCount > 0 || AwaitsUser(c) ? "代理在等你回應，先回應它"
            : c.Restart.Plan != null || IsRestartInFlight(c) || IsCliUpdateBlocking(c.Meta.Provider) ? "正在更新，稍後再按一次"
            : c.Queue.Count > 0 ? "還有排隊的訊息沒有送出，先處理它們"
            : null;
        if (busy != null)
        {
            Toast(busy, view: view);
            return;
        }
        var now = DateTime.Now;
        SendBackgroundWatch(c, WatchWorks(c, work, now), new Dictionary<string, string>(StringComparer.Ordinal) { [key] = "asked" }, now, manual: true);
    }
}
