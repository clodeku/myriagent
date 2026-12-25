using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Update;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 留守的程序（換帳戶時還有背景工作的舊程序，AgentHub.Carried.cs）也撐得過 app 更新：排空的最後一步，對話目前的程序都停好、放開之後，
/// 留守的一起放開留在代理主機，狀態寫進 resume.json 的 Carried，新版（或放棄更新時就地）以同一個程序接回。
/// 以前留守的程序不交棒、一直擋著更新：換帳戶之前開著的預覽伺服器永遠不會結束，那台電腦就一直停在舊版。
/// <list type="bullet">
/// <item>放得開的不擋更新（<see cref="CarriedHoldsUpdate"/>），放不開的照舊一直等；強制更新、使用者自己開了新版時放不開的照舊跟著 app 結束</item>
/// <item>放開的當下先把它們記成「被中斷」的結果（<see cref="CarriedResult.Handoff"/>）存進 meta，接回成功才拿掉：中間當掉、回滾到不認得 Carried 的舊版、
/// resume.json 讀不到時，那個程序都不會有人接回，代理照樣會知道這些背景工作停了</item>
/// </list>
/// </summary>
internal sealed partial class AgentHub
{
    private sealed partial class CarriedSession
    {
        /// <summary>這次留守的代號：放開時記下的結果（CarriedResult.Handoff）與 resume.json 的那一筆靠它對上</summary>
        public string Key { get; init; } = Guid.NewGuid().ToString("N")[..12];

        /// <summary>app 更新會把它放開、由新版接回（排空的最後一步開始時定下）：running.json 不列它的背景工作——它們不會跟著 app 結束</summary>
        public bool HandsOff;

        /// <summary>正在放開；放開之後接回要用的狀態（接回有結果才清掉）；正在接回</summary>
        public bool Detaching;
        public JObject? Detached;
        public bool Attaching;

        /// <summary>這次排空試過、放不開（照放不開的背景工作處理）；DetachWaitSince＝從什麼時候起一直放不開（Environment.TickCount64）</summary>
        public bool CannotDetach;
        public long? DetachWaitSince;

        /// <summary>程序現在不在這個會話手上（正在放開、放開著、正在接回）：會話說「沒有程序」不代表它結束了</summary>
        public bool Offline => Detaching || Detached != null || Attaching;
    }

    /// <summary>app 結束會停掉的留守程序（還有背景工作、不會由新版接回的）</summary>
    private static IEnumerable<CarriedSession> CarriedStoppedByExit(ConversationState c) => LiveCarried(c).Where(k => !k.HandsOff);

    /// <summary>app 結束會停掉這個對話的背景工作（running.json 要記的）：目前的程序的，或不會由新版接回的留守程序的</summary>
    private static bool ExitStopsBackgroundWork(ConversationState c) => BackgroundOf(c) != null || (c.Carried.Count > 0 && CarriedStoppedByExit(c).Any());

    /// <summary>留守的程序為什麼擋著 app 更新（「carried」加上會話說放不開的原因）；沒有留守的、都放得開的回 null</summary>
    private string? CarriedHoldsUpdate(ConversationState c)
    {
        if (c.Carried.Count == 0 || c.IsReplica || !IsLive(c))
            return null;
        foreach (var carried in LiveCarried(c))
        {
            if (carried.Offline)
                continue;
            if (processHost == null)
                return "carried";
            if (carried.CannotDetach)
                return "carried:cannotDetach";
            if (carried.Session.DetachBlocker is { } why)
                return "carried:" + why;
        }
        return null;
    }

    // ───────────────────────────── 放開 ─────────────────────────────

    /// <summary>
    /// 對話目前的程序要放開之前（StartRestartDetach 寫 running.json 之前）：同一個對話放得開的留守程序先標成「由新版接回」，
    /// 那份快照才不會把它們列成被停掉的
    /// </summary>
    private void PlanCarriedHandoff(ConversationState c)
    {
        foreach (var carried in LiveCarried(c))
            carried.HandsOff = carried.HandsOff || (processHost != null && !carried.CannotDetach && carried.Session.CanDetachProcess);
    }

    /// <summary>
    /// 排空的最後一步，對話目前的程序都停好、放開之後：放開留守的程序。回傳還沒有結果的數目（0＝可以交棒了）。
    /// 一直放不開的：強制更新、使用者自己開了新版時不等（照舊跟著 app 結束）；其他的留在這裡等，協調器看到 BackgroundWorkRunning 就放棄這次更新
    /// </summary>
    private int DetachCarriedStep(int generation)
    {
        int left = 0;
        long now = Environment.TickCount64;
        foreach (var c in conversations.Values.Where(c => c.Carried.Count > 0 && !c.IsReplica && IsLive(c)).ToList())
        {
            foreach (var carried in LiveCarried(c).ToList())
            {
                if (carried.Detached != null)
                    continue;
                if (!carried.Detaching && !carried.CannotDetach && processHost != null && carried.Session.CanDetachProcess)
                {
                    carried.DetachWaitSince = null;
                    _ = DetachCarriedAsync(c, carried, generation);
                }
                else if (!carried.Detaching && !carried.CannotDetach)
                {
                    // 會話一時放不開（剛停下它自己開的一輪、控制請求在途）：等一下再看
                    carried.DetachWaitSince ??= now;
                    if (processHost == null || now - carried.DetachWaitSince >= DetachReadyWait.TotalMilliseconds)
                        GiveUpCarriedDetach(c, carried, carried.Session.DetachBlocker);
                }
                if (carried.Detached == null && !(carried.CannotDetach && (appUpdateForcedAt != null || appDrainStopsBackground)))
                    left++;
            }
        }
        return left;
    }

    /// <summary>這次排空不放開它了：背景工作照「跟著 app 結束」的算（running.json 補回來）</summary>
    private void GiveUpCarriedDetach(ConversationState c, CarriedSession carried, string? why)
    {
        carried.CannotDetach = true;
        carried.HandsOff = false;
        Log.Info($"app 更新：對話 {c.Meta.Id} 留守的程序（帳戶 {carried.AccountId}）放不開{(why == null ? string.Empty : "：" + why)}");
        Journal("carry.detached", c, new JObject { ["from"] = carried.AccountId, ["ok"] = false, ["why"] = why });
        KeepCarriedInRunMarker(c);
    }

    private async Task DetachCarriedAsync(ConversationState c, CarriedSession carried, int generation)
    {
        carried.Detaching = true;
        carried.HandsOff = true;
        // 從清單消失、還沒等到結束事件的：放開之後等不到了，照「已結束」記下
        foreach (var tool in carried.Unreported.ToList())
            AddCarriedResult(c, carried, tool.StopId, EndedWithoutDetail(carried, tool));
        carried.Unreported.Clear();
        JObject? state = null;
        try
        {
            state = await carried.Session.DetachProcessAsync();
        }
        catch (Exception ex)
        {
            Log.Warn($"放開對話 {c.Meta.Id} 留守的程序失敗：{ex.Message}");
        }
        carried.Detaching = false;
        if (disposed)
            return;
        if (carried.Retired || !IsLive(c))
        {
            // 放開的途中對話被刪、帳戶被移除：那個程序沒有人要了
            if (state != null)
                DiscardDetached(state);
            return;
        }
        if (state == null)
        {
            GiveUpCarriedDetach(c, carried, carried.Session.DetachBlocker ?? "放開失敗");
            return;
        }
        carried.Detached = state;
        Journal("carry.detached", c, new JObject { ["from"] = carried.AccountId, ["ok"] = true, ["count"] = carried.Work.Count });
        // 先記成被中斷的，接回成功才拿掉（見類別說明）
        c.CarriedResults.AddRange(LostResults(carried, "Clode Myriagent 更新時，原本的程序跟著結束了").Select(r => r.Result with { Handoff = carried.Key }));
        StoreCarriedResults(c);
        SaveConversation(c, saveItems: false);
        CarriedChanged(c, endedNormally: true);
        // 放開的途中這次更新已經放棄：馬上接回
        if (generation != appDrainGeneration || !AppUpdateDraining)
            _ = ReattachCarriedAsync(c, carried, afterAppRestart: false);
    }

    /// <summary>放棄這次 app 更新（AbortAppUpdate）：放開了的留守程序就地接回，其他的回到平常的狀態</summary>
    private void ReattachCarriedAfterAbort()
    {
        foreach (var c in conversations.Values.Where(c => c.Carried.Count > 0).ToList())
        {
            foreach (var carried in c.Carried.ToList())
            {
                carried.CannotDetach = false;
                carried.DetachWaitSince = null;
                if (carried.Detaching || carried.Attaching)
                    continue;   // 有了結果時自己會接回
                if (carried.Detached != null)
                    _ = ReattachCarriedAsync(c, carried, afterAppRestart: false);
                else if (carried.HandsOff)
                {
                    carried.HandsOff = false;
                    KeepCarriedInRunMarker(c);
                }
            }
        }
    }

    // ───────────────────────────── 接回 ─────────────────────────────

    /// <summary>
    /// 接回放開的留守程序（新版啟動後、或放棄這次更新時就地）。接不回去：結束留在主機的那個程序，背景工作當成被停掉、告訴使用者與代理
    /// （<see cref="RetireCarried"/>）。對話目前的程序不受影響：這段時間照常可以送出
    /// </summary>
    private async Task ReattachCarriedAsync(ConversationState c, CarriedSession carried, bool afterAppRestart, IReadOnlyDictionary<string, string>? cards = null)
    {
        if (carried.Attaching || carried.Detached is not { } state)
            return;
        carried.Attaching = true;
        bool ok = false;
        var restoredCards = new List<(string ToolId, AgentChatItem Item)>();
        try
        {
            if (processHost != null && !carried.Retired && IsLive(c) && accounts.Find(carried.AccountId) is { } account && account.Provider == carried.Provider)
            {
                // 會話一接上就會補送放開期間的輸出：背景指令的卡片（Codex）先改回執行中
                if (afterAppRestart)
                    restoredCards = RestoreDetachedCards(c, cards);
                // 會話以放開時記下的狀態為準，設定只補「這個帳戶」的部分（登入資料夾、共用設定）
                ok = await carried.Session.AttachProcessAsync(state, BuildSessionSettings(c, historyRecap: null, account) with { ProcessHost = processHost });
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"接回對話 {c.Meta.Id} 留守的程序失敗：{ex.Message}");
        }
        if (!ok)
            await DiscardDetachedAsync(state);
        carried.Attaching = false;
        if (disposed || carried.Retired || !IsLive(c))
            return;
        Log.Info(ok ? $"已接回對話 {c.Meta.Id} 留守的程序（帳戶 {carried.AccountId}），背景工作沒有中斷" : $"對話 {c.Meta.Id} 留守的程序（帳戶 {carried.AccountId}）接不回去");
        Journal("carry.attach", c, new JObject { ["from"] = carried.AccountId, ["ok"] = ok, ["afterAppRestart"] = afterAppRestart, ["count"] = carried.Work.Count });
        ForgetHandoffResults(c, carried);
        carried.Detached = null;
        carried.HandsOff = false;
        carried.CannotDetach = false;
        if (!ok)
        {
            foreach (var (toolId, item) in restoredCards)
            {
                c.BackgroundToolItems.Remove(toolId);
                if (item.Status == AgentItemStatus.Running)
                {
                    item.Status = AgentItemStatus.Cancelled;
                    MarkItemDirty(c, item);
                }
            }
            RetireCarried(c, carried, "attachFailed", lostWhy: "Clode Myriagent 更新後接不回原本的程序，已結束它");
            return;
        }
        SaveConversation(c, saveItems: false);
        try
        {
            carried.Session.SetWatched(false);   // 沒有人在看它的串流（同開始留守時）
        }
        catch (Exception ex)
        {
            Log.Warn($"調整留守的程序失敗：{ex.Message}");
        }
        KeepCarriedInRunMarker(c);
        MarkHeaderDirty(c);
        MarkListDirty();
        MarkAccountsDirty();
        ContinueAfterCarried(c);   // 放開期間跑完的（接上時補送進來的）
    }

    /// <summary>放開時先記成被中斷的結果拿掉（接回有結果了）</summary>
    private static void ForgetHandoffResults(ConversationState c, CarriedSession carried)
    {
        if (c.CarriedResults.RemoveAll(r => r.Handoff == carried.Key) > 0)
            StoreCarriedResults(c);
    }

    /// <summary>
    /// 這個結果可以交給代理了：放開時先記的要等接回有結果（接回成功就拿掉了）。新版啟動後、接回開始之前（主視窗還沒就緒）也先不交；
    /// 沒有對應的留守程序的（上一版當掉、resume.json 讀不到）就是真的被中斷了
    /// </summary>
    private bool CarriedResultReady(ConversationState c, CarriedResult result)
        => result.Handoff == null || (attachDetachedDone && !c.Carried.Any(k => k.Key == result.Handoff));

    /// <summary>留守的背景工作又會跟著 app 結束了（接回來了、這次不放開了）：閒置的對話重新寫等背景工作的 running.json</summary>
    private void KeepCarriedInRunMarker(ConversationState c)
    {
        // 上次中斷的一輪還沒處理的不動（新版啟動時，那份快照正要拿來接續）
        if (!c.Running && c.InterruptedTurn == null && !c.RunMarkerFrozen && !c.RunMarkerStoppedByApp && CarriedStoppedByExit(c).Any())
            c.RunMarkerWaitingBackground = true;
        RefreshRunMarker(c);
    }

    // ───────────────────────────── resume.json ─────────────────────────────

    /// <summary>放開了的留守程序（BuildAppResume 寫進 resume.json 的 Carried）</summary>
    private static IEnumerable<ResumeCarried> DetachedCarried(ConversationState c)
        => c.Carried.Where(k => !k.Retired && k.Detached != null).Select(k => new ResumeCarried
        {
            Id = c.Meta.Id,
            Key = k.Key,
            Provider = k.Provider,
            AccountId = k.AccountId,
            AccountLabel = k.AccountLabel,
            Model = k.Model,
            AutoApprove = k.AutoApprove,
            Briefed = k.Briefed,
            CarriedAt = UnixMilliseconds(k.CarriedAt),
            Since = k.Since is { } since ? UnixMilliseconds(since) : null,
            Count = k.Work.Count,
            Tools = k.Work.Tools.ToList(),
            ToolIds = k.Work.ToolIds?.ToList(),
            Starts = k.Starts.Select(UnixMilliseconds).ToList(),
            Labels = new Dictionary<string, string>(k.Labels, StringComparer.Ordinal),
            Reported = k.Reported.ToList(),
            StoppedByUser = k.StoppedByUser.ToList(),
            AllStopped = k.AllStopped,
            Cards = DetachedCards(c).Where(card => k.Work.ToolIds?.Contains(card.Key) == true).ToDictionary(card => card.Key, card => card.Value, StringComparer.Ordinal),
            Subagents = PendingSubagentCards(c),
            State = k.Detached,
        });

    /// <summary>新版啟動後接回上一版放開的留守程序（BeginAttachDetached）：先放回 c.Carried（標頭照樣算它的背景工作），再接上程序</summary>
    private Task? AttachCarried(ResumeCarried entry)
    {
        if (entry.State is not { } state)
            return null;
        if (!conversations.TryGetValue(entry.Id, out var c) || c.IsDraft || c.IsReplica)
        {
            DiscardDetached(state);
            return null;
        }
        var carried = new CarriedSession
        {
            Key = entry.Key,
            Session = NewSession(c, entry.Provider),
            AccountId = entry.AccountId,
            AccountLabel = string.IsNullOrEmpty(entry.AccountLabel) ? accounts.Find(entry.AccountId)?.Label ?? "原帳戶" : entry.AccountLabel,
            Provider = entry.Provider,
            Model = entry.Model,
            AutoApprove = entry.AutoApprove,
            CarriedAt = FromUnixMilliseconds(entry.CarriedAt),
            Work = new AgentBackgroundWorkEvent(entry.Count, entry.Tools, entry.ToolIds),
            Starts = entry.Starts.Count == entry.Tools.Count
                ? entry.Starts.Select(FromUnixMilliseconds).ToList()
                : entry.Tools.Select(_ => FromUnixMilliseconds(entry.Since ?? entry.CarriedAt)).ToList(),
            Since = entry.Since is { } since ? FromUnixMilliseconds(since) : null,
            Briefed = entry.Briefed,
            AllStopped = entry.AllStopped,
            HandsOff = true,
            Detached = state,
        };
        foreach (var (stopId, label) in entry.Labels)
            carried.Labels[stopId] = label;
        carried.Reported.UnionWith(entry.Reported);
        carried.StoppedByUser.UnionWith(entry.StoppedByUser);
        c.Carried.Add(carried);
        if (entry.Subagents is { Count: > 0 } subagents)
        {
            c.SubagentCards ??= new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (toolId, itemId) in subagents.Where(kv => !string.IsNullOrEmpty(kv.Value)))
                c.SubagentCards.TryAdd(toolId, itemId);
        }
        MarkHeaderDirty(c);
        MarkListDirty();
        return ReattachCarriedAsync(c, carried, afterAppRestart: true, entry.Cards);
    }

    private static DateTime FromUnixMilliseconds(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
}
