using System.Text;
using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Cli;
using Myriagent.Core;
using Myriagent.Usage;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 留守的程序（2026-12-06 使用者要求：換帳戶、換模型時原本的工作連背景工作都要繼續，不要被「還有背景工作在跑」擋住）。
/// 換帳戶會換掉 CLI 程序（新帳戶開新的 CLI 程序，帶著完整的紀錄或附前文節錄），以前舊程序一關、背景工作就跟著停，所以閒置時換要先問「現在換（停掉背景工作）
/// 還是等背景工作結束」。現在舊程序還有背景工作時不關，留在 <see cref="ConversationState.Carried"/> 把背景工作跑完：
/// <list type="bullet">
/// <item>它的事件不進 OnSessionEvent，由 <see cref="OnCarriedEvent"/> 只處理背景工作相關的；背景工作完成時 CLI 自己開的一輪一開始就停下
/// （system/init 一到就 interrupt，那一輪的用量是 0），結果由這裡交給現在的代理</item>
/// <item>結果（<see cref="CarriedResult"/>）：Claude 取 task_notification 的摘要（背景子代理的是它的回報）與輸出檔尾端、Codex 取指令的結束碼與輸出，
/// 其他代理只知道結束了。對話閒置時隱藏送出交給代理（<see cref="ContinueAfterCarried"/>），執行中等這一輪結束，或附在下一則送出的訊息後面</item>
/// <item>背景工作都結束（或程序沒了、CLI 要更新、對話被刪）就結束這個程序（<see cref="RetireCarried"/>）</item>
/// </list>
/// 留守的背景工作照樣算這個對話的背景工作（標頭與清單、running.json、app 更新的等待），可以看詳細、可以停止。
/// app 更新時和對話目前的程序一樣放開、由新版接回（AgentHub.CarriedDetach.cs；放不開的照「放不開的背景工作」一直等、強制更新會停掉它們）。沒做的：
/// 留守的程序要求核准或提問時一律自動拒絕（完全自動的對話自動允許）
/// </summary>
internal sealed partial class AgentHub
{
    /// <summary>一個留守的舊程序</summary>
    private sealed partial class CarriedSession
    {
        public required IAgentSession Session { get; init; }

        /// <summary>它的帳戶（背景工作繼續用這個帳戶的額度；用量記在它名下）</summary>
        public required string AccountId { get; init; }

        public required string AccountLabel { get; init; }

        public required AgentProvider Provider { get; init; }

        /// <summary>換走當時對話選的模型（用量不知道模型時記它）</summary>
        public string? Model { get; init; }

        /// <summary>換走當時對話是完全自動：留守的程序要求核准時自動允許（其他模式自動拒絕）</summary>
        public bool AutoApprove { get; init; }

        public required DateTime CarriedAt { get; init; }

        /// <summary>最近一次回報的背景工作（開始留守時是換走當時的）</summary>
        public required AgentBackgroundWorkEvent Work;

        /// <summary>Work.Tools 各自的開始時間（同順序）與這個程序開始有背景工作的時間</summary>
        public List<DateTime> Starts = new();
        public DateTime? Since;

        /// <summary>已經告訴過接手的代理「還有背景工作在原本的程序裡跑」（換了帳戶、開了新的 CLI 對話就再說一次）</summary>
        public bool Briefed;

        /// <summary>背景工作的清單沒變、連續停下它自己開的一輪幾次（CarriedWorkRules.MaxInterrupts）</summary>
        public int Interrupts;

        /// <summary>背景工作都結束了，等一下就結束程序（緊跟在後面的結束事件還收得到）</summary>
        public bool Draining;

        /// <summary>已經收掉（之後到的事件不處理）</summary>
        public bool Retired;

        /// <summary>使用者按了停止的背景工作（StopId）；AllStopped＝全部</summary>
        public readonly HashSet<string> StoppedByUser = new(StringComparer.Ordinal);
        public bool AllStopped;

        /// <summary>看過的背景工作的標題（StopId → 「執行指令：npm test」）：結束事件比清單晚到時還找得到標題</summary>
        public readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal);

        /// <summary>已經有結果的背景工作（StopId）</summary>
        public readonly HashSet<string> Reported = new(StringComparer.Ordinal);

        /// <summary>從清單消失、還沒收到結束事件的背景工作（Codex 的結束事件比清單晚到）：收掉時還沒有結果的只回報「已結束」</summary>
        public readonly List<AgentBackgroundTool> Unreported = new();

        /// <summary>工具結束時的輸出（Codex：工具卡 id → 輸出）</summary>
        public readonly Dictionary<string, string?> ToolOutputs = new(StringComparer.Ordinal);
    }

    private sealed partial class ConversationState
    {
        /// <summary>留守的舊程序（換帳戶時還有背景工作在跑的；通常沒有或只有一個，最多 CarriedWorkRules.MaxCarried）。只在記憶體</summary>
        public readonly List<CarriedSession> Carried = new();

        /// <summary>
        /// 留守的背景工作的結果，還沒交給代理的（對話執行中、排隊暫停時先留著）。改動之後要 <see cref="StoreCarriedResults"/>：
        /// 跟著 meta.json 存（app 換版、重開之後照樣交給代理）
        /// </summary>
        public readonly List<CarriedResult> CarriedResults = new();
    }

    /// <summary>
    /// 換帳戶時把還有背景工作的舊程序留下來（預設開）。測試關掉它來驗「留不住」時的流程（先問、等背景工作結束，或停掉並告訴新帳戶）——
    /// 實際上留不住的情況（app 或這種 CLI 正要換版、已經留了 MaxCarried 個）在測試裡不好安排
    /// </summary>
    internal bool CarryOnAccountSwitch { get; set; } = true;

    /// <summary>背景工作都結束之後隔多久才結束留守的程序（緊跟在清單之後的結束事件要收得到；測試調短）</summary>
    internal TimeSpan CarriedRetireDelay { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <summary>讀輸出檔尾端（路徑、最多幾個位元組）→（位元組、是不是只讀了尾端）；讀不到回 null。測試可換掉</summary>
    internal Func<string, int, (byte[] Bytes, bool Truncated)?> CarriedOutputReader { get; set; } = ReadOutputTail;

    /// <summary>輸出檔不是 UTF-8 時用的字碼頁（主控台的；測試可換掉）</summary>
    internal Func<Encoding?> CarriedOutputFallback { get; set; } = ConsoleEncoding;

    // ───────────────────────────── 判斷 ─────────────────────────────

    /// <summary>還有背景工作在跑的留守程序</summary>
    private static IEnumerable<CarriedSession> LiveCarried(ConversationState c) => c.Carried.Where(k => !k.Retired && k.Work.Count > 0);

    private static bool HasCarriedWork(ConversationState c) => c.Carried.Count > 0 && LiveCarried(c).Any();

    /// <summary>這個對話有沒有背景工作在跑：目前的程序的（BackgroundOf）或留守的程序的。畫面、running.json、通知都看它</summary>
    private static bool HasBackgroundWork(ConversationState c) => BackgroundOf(c) != null || HasCarriedWork(c);

    /// <summary>這個對話的背景工作數（目前的程序＋留守的）</summary>
    private static int BackgroundWorkCount(ConversationState c) => (BackgroundOf(c)?.Count ?? 0) + LiveCarried(c).Sum(k => k.Work.Count);

    /// <summary>
    /// 留守的程序還在跑的背景工作（running.json、接續訊息列出的）：已經有結果的不算（Claude 的結束通知比清單早到，清單還沒更新）
    /// </summary>
    /// <param name="stoppedByExit">只列跟著 app 結束的（要由新版接回的不算；running.json）</param>
    private static IEnumerable<AgentBackgroundTool> CarriedTools(ConversationState c, bool stoppedByExit = false)
        => (stoppedByExit ? CarriedStoppedByExit(c) : LiveCarried(c)).SelectMany(k => k.Work.Tools.Where(t => string.IsNullOrEmpty(t.StopId) || !k.Reported.Contains(t.StopId)));

    /// <summary>留守的程序還在跑的背景工作數（對不到工具的也算；已經有結果、清單還沒更新的不算）</summary>
    private static int CarriedRunningCount(ConversationState c)
        => LiveCarried(c).Sum(k => Math.Max(0, k.Work.Count - k.Work.Tools.Count(t => !string.IsNullOrEmpty(t.StopId) && k.Reported.Contains(t.StopId))));

    /// <summary>
    /// 現在換帳戶的話，目前的程序能不能留守（還有背景工作、程序活著、不在換版途中、還沒留守太多個）。不能的照舊：
    /// 換帳戶會停掉背景工作，閒置時先問使用者
    /// </summary>
    private bool CanCarry(ConversationState c)
        => CarryOnAccountSwitch && !disposed && !c.IsReplica && !c.IsDraft && c.Meta.Ephemeral != true && c.Session is { HasLiveBackgroundWork: true } && LiveProcess(c)
           && !IsRestartInFlight(c) && c.Carried.Count(k => !k.Retired) < CarriedWorkRules.MaxCarried
           // 這種 CLI 正要換檔（更新屏障排空中）：留著舊程序會擋住更新。還在等背景工作的屏障照樣留守（它本來就等背景工作）
           && !(barriers.TryGetValue(c.Meta.Provider, out var barrier) && barrier is { AppUpdate: false, WaitingBackground: false });

    // ───────────────────────────── 開始留守 ─────────────────────────────

    /// <summary>
    /// 換帳戶（ApplyAccountChange，關掉舊程序之前）：舊程序還有背景工作就留守。回 true＝留下了（呼叫端不要 Dispose，只把 c.Session 清掉）
    /// </summary>
    private bool TryCarrySession(ConversationState c, AgentAccount to)
    {
        if (!CanCarry(c))
            return false;
        var session = c.Session!;
        var tools = session.LiveBackgroundTools;
        var work = BackgroundOf(c) ?? new AgentBackgroundWorkEvent(Math.Max(1, tools.Count), tools);
        var from = accounts.Find(c.Meta.AccountId);
        var now = DateTime.Now;
        var carried = new CarriedSession
        {
            Session = session,
            AccountId = c.Meta.AccountId,
            AccountLabel = from?.Label ?? "原帳戶",
            Provider = c.Meta.Provider,
            Model = c.Meta.Model,
            AutoApprove = c.Meta.PermissionMode == AgentPermissionMode.FullAccess,
            CarriedAt = now,
            Work = work,
            Starts = ReferenceEquals(c.BackgroundWorkSession, session) && c.BackgroundStarts.Count == work.Tools.Count
                ? c.BackgroundStarts.ToList()
                : work.Tools.Select(_ => now).ToList(),
            Since = c.BackgroundSince ?? now,
        };
        RememberCarriedLabels(carried, work.Tools);
        c.Carried.Add(carried);
        Log.Info($"對話 {c.Meta.Id} 換到帳戶 {to.Id}：帳戶 {carried.AccountId} 的程序還有 {work.Count} 個背景工作，留著跑完");
        Journal("carry.start", c, new JObject
        {
            ["from"] = carried.AccountId,
            ["to"] = to.Id,
            ["instance"] = c.Restart.Instance,
            ["count"] = work.Count,
            ["tools"] = work.Tools.Count > 0 ? BackgroundJournalRules.Tools(work.Tools) : null,
            ["carried"] = c.Carried.Count,
        });

        // 還在等回應的卡片是舊程序問的：留守的程序沒辦法等人回應（卡片在新程序啟動時會作廢），先替它回掉
        foreach (var item in c.RequestItems.Values.Where(i => i.Status == AgentItemStatus.Waiting && !i.AnswerAsMessage && i.RequestKey != null).ToList())
        {
            _ = AnswerCarriedRequestAsync(carried, item.RequestKey!, isQuestion: item.Kind == AgentItemKind.Question, plan: item.Kind == AgentItemKind.PlanApproval);
            item.Status = AgentItemStatus.Cancelled;
            MarkItemDirty(c, item);
        }
        // 沒有人在看它的串流；Remote Control 屬於原帳戶的工作階段，不能再從手機送訊息進這個程序
        try
        {
            session.SetWatched(false);
            if (session.HasRemoteControl)
                _ = QuietlyAsync(session.SetRemoteControlAsync(null), "關掉留守程序的 Remote Control");
        }
        catch (Exception ex)
        {
            Log.Warn($"調整留守的程序失敗：{ex.Message}");
        }
        return true;
    }

    private static void RememberCarriedLabels(CarriedSession carried, IReadOnlyList<AgentBackgroundTool> tools)
    {
        foreach (var tool in tools)
        {
            if (!string.IsNullOrEmpty(tool.StopId))
                carried.Labels[tool.StopId] = CarriedWorkRules.Label(tool);
        }
    }

    private static async Task QuietlyAsync(Task task, string what)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            Log.Warn($"{what}失敗：{ex.Message}");
        }
    }

    // ───────────────────────────── 留守程序的事件 ─────────────────────────────

    /// <summary>會話事件的分派（EnsureSession 的訂閱）：這個會話是不是這個對話留守的</summary>
    private static CarriedSession? FindCarried(ConversationState c, IAgentSession session)
    {
        foreach (var carried in c.Carried)
        {
            if (ReferenceEquals(carried.Session, session))
                return carried;
        }
        return null;
    }

    /// <summary>
    /// 留守的程序的事件：只處理背景工作的清單與結束、工具卡的輸出與結束、用量，以及要擋下的事（它自己開的一輪、核准與提問）。
    /// 其他的（回覆的文字、狀態、模型清單…）都是它自己開的那一輪的，不畫、不存
    /// </summary>
    private void OnCarriedEvent(ConversationState c, CarriedSession carried, AgentEvent ev)
    {
        if (carried.Retired)
            return;
        switch (ev)
        {
            case AgentBackgroundWorkEvent work:
                OnCarriedWork(c, carried, work);
                break;

            case AgentTaskLifecycleEvent { Ended: true, Backgrounded: not false } task:
                OnCarriedTaskEnded(c, carried, task);
                break;

            case AgentBackgroundCommandFinishedEvent finished:
                OnCarriedCommandFinished(c, carried, finished);
                break;

            case AgentSubagentReportEvent report:
                OnSubagentReport(c, report);
                break;

            case AgentToolOutputEvent output:
                if (c.BackgroundToolItems.TryGetValue(output.ToolId, out var outputItem))
                {
                    EnsureItems(c);
                    outputItem.Output = AgentHubRules.AppendToolOutput(outputItem.Output, output.Delta);
                    MarkItemDirty(c, outputItem);
                }
                break;

            case AgentToolCompletedEvent done:
                // 背景指令的工具卡（Codex：換走時還在執行中的那幾張）照常結束；輸出留著給結果用
                carried.ToolOutputs[done.ToolId] = done.Output;
                if (c.BackgroundToolItems.Remove(done.ToolId, out var card))
                {
                    EnsureItems(c);
                    card.Status = done.Status;
                    if (done.Output != null)
                        card.Output = AgentHubRules.TrimToolOutput(done.Output);
                    MarkItemDirty(c, card);
                    SaveConversation(c, saveItems: true);
                }
                break;

            case AgentIdleTurnStartedEvent:
            case AgentTurnStartedByCliEvent:
            case AgentRemoteUserMessageEvent { StartsTurn: true }:
                // 背景工作完成時 CLI 自己開一輪告訴「原本的」模型：不讓它做（原帳戶可能已經沒額度，對話也已經交給別的帳戶），馬上停下
                InterruptCarriedTurn(c, carried);
                break;

            case AgentApprovalEvent approval:
                OnCarriedRequest(c, carried, approval.RequestKey, isQuestion: false, plan: approval.IsPlan, $"{approval.ToolName}：{approval.Title}");
                break;

            case AgentQuestionEvent question:
                OnCarriedRequest(c, carried, question.RequestKey, isQuestion: true, plan: false, question.Questions.FirstOrDefault()?.Text);
                break;

            case AgentTokenUsageEvent tokens:
                // 背景的子代理繼續用原帳戶的額度：記在原帳戶名下（這一輪的即時數字不動）
                RecordTokens(carried.AccountId, tokens.Delta);
                RecordSegmentTokens(carried.AccountId, tokens.Model ?? UsageSegmentRules.ModelOfConversation(carried.Model), tokens.Delta, tokens.CacheWriteTokens);
                break;

            case AgentRateLimitEvent rate:
                accounts.ReportSessionRateLimit(carried.AccountId, rate.Provider, rate.Raw);
                break;

            case AgentProcessExitedEvent:
                // 程序自己結束（當掉、被結束）：還在跑的背景工作跟著沒了
                RetireCarried(c, carried, "processExit", lostWhy: "原本的程序意外結束");
                break;
        }
    }

    /// <summary>留守的程序回報背景工作的清單變了：更新畫面；都結束了就準備結束程序</summary>
    private void OnCarriedWork(ConversationState c, CarriedSession carried, AgentBackgroundWorkEvent work)
    {
        var previous = carried.Work;
        var now = DateTime.Now;
        carried.Starts = BackgroundWorkRules.Starts(previous.Tools, carried.Starts, work.Tools, now);
        carried.Work = work;
        carried.Interrupts = 0;
        RememberCarriedLabels(carried, work.Tools);
        Journal("carry.work", c, new JObject
        {
            ["from"] = carried.AccountId,
            ["count"] = work.Count,
            ["was"] = previous.Count,
            ["tools"] = work.Tools.Count > 0 ? BackgroundJournalRules.Tools(work.Tools) : null,
        });

        // 從清單消失的：已經有結果的（Claude 的結束通知比清單早到）不管；其他的先記著，等它的結束事件（Codex 的比清單晚到），
        // 沒有結束事件的代理（Grok、Antigravity）現在就回報「已結束」
        bool added = false;
        foreach (var tool in CarriedWorkRules.Ended(previous.Tools, work.Tools))
        {
            if (!string.IsNullOrEmpty(tool.StopId) && carried.Reported.Contains(tool.StopId))
                continue;
            if (HasFinishEvents(carried.Provider))
                carried.Unreported.Add(tool);
            else
                added |= AddCarriedResult(c, carried, tool.StopId, EndedWithoutDetail(carried, tool));
        }

        if (work.Count < 1 && !carried.Draining)
        {
            // 都結束了：等一下再結束程序（緊跟在後面的結束事件要收得到；Claude 這時自己開的一輪照樣一開始就停下）
            carried.Draining = true;
            var delay = CarriedRetireDelay;
            var id = c.Meta.Id;
            _ = Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay).ContinueWith(_ => host.BeginInvoke(() =>
            {
                if (!disposed && conversations.TryGetValue(id, out var live) && ReferenceEquals(live, c))
                    RetireCarried(c, carried, "done");
            }), TaskScheduler.Default);
        }
        CarriedChanged(c, endedNormally: true);
        if (added)
            ContinueAfterCarried(c);
    }

    /// <summary>有明確的「背景工作結束」事件的代理（結果等那個事件）；其他的只能從清單少了哪些知道</summary>
    private static bool HasFinishEvents(AgentProvider provider) => provider switch
    {
        AgentProvider.Claude or AgentProvider.Codex => true,
        AgentProvider.Antigravity or AgentProvider.Grok => false,
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "不認得的代理種類"),
    };

    /// <summary>只知道結束了、沒有結果內容的背景工作</summary>
    private static CarriedResult EndedWithoutDetail(CarriedSession carried, AgentBackgroundTool tool)
    {
        bool stopped = carried.AllStopped || (!string.IsNullOrEmpty(tool.StopId) && carried.StoppedByUser.Contains(tool.StopId));
        return new CarriedResult(CarriedWorkRules.Label(tool), stopped ? CarriedOutcome.Stopped : CarriedOutcome.Completed,
            Summary: stopped ? null : "原本的程序只回報它結束了，沒有附結果；需要結果時請自己確認它產生的檔案或狀態。", Why: stopped ? "使用者按了停止" : null, Quiet: stopped);
    }

    /// <summary>Claude 的背景工作結束（task_notification）：摘要（背景子代理的是它的回報）與輸出檔的尾端就是結果</summary>
    private void OnCarriedTaskEnded(ConversationState c, CarriedSession carried, AgentTaskLifecycleEvent task)
    {
        // 子代理自己開的背景指令：結果 CLI 已經交給那個子代理（它還在原本的程序裡接著做），主對話要等的是子代理的回報。
        // 常派背景子代理的對話以前會一直為了這種中間指令把代理隱藏叫起來
        if (task.FromSubagent)
        {
            Journal("carry.subagentTask", c, new JObject { ["from"] = carried.AccountId, ["taskId"] = task.TaskId, ["status"] = task.Status, ["summary"] = BackgroundJournalRules.Clip(task.Summary) });
            return;
        }
        var tool = carried.Work.Tools.FirstOrDefault(t => t.StopId == task.TaskId);
        // 不在清單裡的（沒對到工具的背景工作）：清單的數量比對到工具的多才可能是它
        if (tool == null && !carried.Labels.ContainsKey(task.TaskId) && carried.Work.Count <= carried.Work.Tools.Count)
            return;
        var label = tool != null ? CarriedWorkRules.Label(tool)
            : carried.Labels.TryGetValue(task.TaskId, out var known) ? known
            : SubagentCountRules.IsSubagentTask(task.TaskType) ? "背景子代理" : "背景工作";
        bool stoppedByUser = carried.AllStopped || carried.StoppedByUser.Contains(task.TaskId);
        var outcome = stoppedByUser ? CarriedOutcome.Stopped : CarriedWorkRules.OutcomeOf(task.Status);
        string? output = null;
        string? outputFile = null;
        // 輸出檔只認本機磁碟的路徑（UNC 不碰）；背景子代理的是空檔、結果在摘要裡
        if (!task.SummaryIsReport && AgentAttachmentRules.IsLocalDrivePath(task.OutputFile))
        {
            outputFile = task.OutputFile;
            output = ReadCarriedOutput(task.OutputFile!);
        }
        // 清單接著才到（OnCarriedWork）：列「還在跑的」時已經有結果的不算（CarriedTools）
        if (AddCarriedResult(c, carried, task.TaskId, new CarriedResult(label, outcome, CarriedWorkRules.ClipHead(task.Summary, CarriedWorkRules.MaxSummaryChars),
                output, output != null ? outputFile : null, task.SummaryIsReport, Why: stoppedByUser ? "使用者按了停止" : null, Quiet: stoppedByUser)))
            ContinueAfterCarried(c);
    }

    /// <summary>Codex 的背景指令結束（工具卡的結束與清單都已經到了）：結束碼、執行多久與輸出就是結果</summary>
    private void OnCarriedCommandFinished(ConversationState c, CarriedSession carried, AgentBackgroundCommandFinishedEvent finished)
    {
        carried.Unreported.RemoveAll(t => t.StopId == finished.ToolId);
        bool stoppedByUser = finished.StoppedByUser || carried.AllStopped || carried.StoppedByUser.Contains(finished.ToolId);
        var label = carried.Labels.TryGetValue(finished.ToolId, out var known) ? known
            : string.IsNullOrWhiteSpace(finished.Title) ? "背景指令" : "執行指令：" + TextRules.FirstLine(finished.Title);
        carried.ToolOutputs.TryGetValue(finished.ToolId, out var output);
        var result = new CarriedResult(label, stoppedByUser ? CarriedOutcome.Stopped : CarriedWorkRules.OutcomeOf(finished.Status),
            BackgroundWorkRules.Describe(finished), CarriedWorkRules.ClipTail(output?.Trim(), CarriedWorkRules.MaxOutputChars),
            Why: stoppedByUser ? "使用者按了停止" : null, Quiet: stoppedByUser);
        if (AddCarriedResult(c, carried, finished.ToolId, result))
            ContinueAfterCarried(c);
    }

    /// <summary>記下一個結果（同一個背景工作只記一次）；回 true＝記下了</summary>
    private bool AddCarriedResult(ConversationState c, CarriedSession carried, string? stopId, CarriedResult result)
    {
        if (!string.IsNullOrEmpty(stopId) && !carried.Reported.Add(stopId))
            return false;
        c.CarriedResults.Add(result);
        StoreCarriedResults(c);
        SaveConversation(c, saveItems: false);
        Journal("carry.result", c, new JObject
        {
            ["from"] = carried.AccountId,
            ["label"] = BackgroundJournalRules.Clip(result.Label),
            ["outcome"] = result.Outcome.ToString(),
            ["why"] = result.Why,
            ["quiet"] = result.Quiet ? true : null,
            ["summaryChars"] = result.Summary?.Length,
            ["outputChars"] = result.Output?.Length,
            ["sec"] = BackgroundJournalRules.Seconds(DateTime.Now - carried.CarriedAt),
        });
        return true;
    }

    private string? ReadCarriedOutput(string path)
    {
        try
        {
            if (CarriedOutputReader(path, CarriedWorkRules.OutputTailBytes) is not { } read)
                return null;
            return CarriedWorkRules.ClipTail(CarriedWorkRules.DecodeTail(read.Bytes, read.Truncated, CarriedOutputFallback()), CarriedWorkRules.MaxOutputChars);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Log.Warn($"讀背景工作的輸出檔失敗：{ex.Message}");
            return null;
        }
    }

    /// <summary>輸出檔的尾端（CLI 可能還開著它：共用讀寫）；不存在或是空的回 null</summary>
    private static (byte[] Bytes, bool Truncated)? ReadOutputTail(string path, int maxBytes)
    {
        if (!File.Exists(path))
            return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        if (length <= 0)
            return null;
        bool truncated = length > maxBytes;
        if (truncated)
            stream.Seek(-maxBytes, SeekOrigin.End);
        var buffer = new byte[(int)Math.Min(length, maxBytes)];
        int read = 0;
        while (read < buffer.Length)
        {
            int n = stream.Read(buffer, read, buffer.Length - read);
            if (n <= 0)
                break;
            read += n;
        }
        return (read == buffer.Length ? buffer : buffer[..read], truncated);
    }

    /// <summary>主控台的字碼頁（背景指令的輸出不是 UTF-8 時；繁中 Windows 是 Big5）；拿不到回 null</summary>
    private static Encoding? ConsoleEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>留守的程序自己開了一輪：停下。清單沒變卻一直開（CarriedWorkRules.MaxInterrupts）就收掉這個程序</summary>
    private void InterruptCarriedTurn(ConversationState c, CarriedSession carried)
    {
        carried.Interrupts++;
        if (carried.Interrupts > CarriedWorkRules.MaxInterrupts)
        {
            Log.Warn($"對話 {c.Meta.Id} 留守的程序（帳戶 {carried.AccountId}）一直自己開新的一輪，收掉它");
            RetireCarried(c, carried, "interruptLimit", lostWhy: "原本的程序一直自己開新的一輪，已結束它");
            return;
        }
        Journal("carry.interrupt", c, new JObject { ["from"] = carried.AccountId, ["n"] = carried.Interrupts, ["count"] = carried.Work.Count });
        _ = QuietlyAsync(carried.Session.InterruptAsync(), "停下留守程序自己開的一輪");
    }

    /// <summary>留守的程序要求核准或提問：沒辦法等人回應。完全自動的對話自動允許核准，其他一律拒絕並在對話加一則提示</summary>
    private void OnCarriedRequest(ConversationState c, CarriedSession carried, string requestKey, bool isQuestion, bool plan, string? what)
    {
        bool allow = carried.AutoApprove && !isQuestion && !plan;
        _ = AnswerCarriedRequestAsync(carried, requestKey, isQuestion, plan);
        Journal("carry.request", c, new JObject
        {
            ["from"] = carried.AccountId,
            ["kind"] = isQuestion ? "question" : plan ? "plan" : "approval",
            ["allowed"] = allow,
            ["what"] = BackgroundJournalRules.Clip(what),
        });
        if (allow)
            return;
        EnsureItems(c);
        AddItem(c, new AgentChatItem { Kind = AgentItemKind.Notice, Text = CarriedWorkRules.DeclinedRequestNotice(isQuestion ? null : what), NoticeKind = AgentNoticeKind.BackgroundTask });
        SaveConversation(c, saveItems: true);
    }

    private static async Task AnswerCarriedRequestAsync(CarriedSession carried, string requestKey, bool isQuestion, bool plan)
    {
        try
        {
            if (isQuestion)
                await carried.Session.DeclineQuestionAsync(requestKey);
            else if (plan)
                await carried.Session.RespondPlanAsync(requestKey, AgentPlanChoice.KeepPlanning, CarriedWorkRules.DeclinedFeedback);
            else if (carried.AutoApprove)
                await carried.Session.RespondApprovalAsync(requestKey, AgentApprovalChoice.Allow, null);
            else
                await carried.Session.RespondApprovalAsync(requestKey, AgentApprovalChoice.Deny, CarriedWorkRules.DeclinedFeedback);
        }
        catch (Exception ex)
        {
            Log.Warn($"回應留守程序的請求失敗：{ex.Message}");
        }
    }

    // ───────────────────────────── 結束留守 ─────────────────────────────

    /// <summary>
    /// 收掉一個留守的程序：背景工作都結束了（done），或程序沒了、CLI 要更新、帳戶被移除、一直自己開一輪（lostWhy：還在跑的背景工作跟著停了，
    /// 記成結果不明、告訴使用者與代理）。對話被刪、app 結束不經這裡（DisposeCarried：只關程序）
    /// </summary>
    private void RetireCarried(ConversationState c, CarriedSession carried, string how, string? lostWhy = null, bool checkBarrier = true)
    {
        if (carried.Retired)
            return;
        carried.Retired = true;
        c.Carried.Remove(carried);
        // 程序放開在代理主機上的（app 更新的交棒途中帳戶被移除…）：那個程序沒有人要了；正在接回的由 ReattachCarriedAsync 收掉
        ForgetHandoffResults(c, carried);
        if (carried.Detached is { } detached && !carried.Attaching)
            DiscardDetached(detached);
        carried.Detached = null;
        bool results = false;
        // 從清單消失、一直沒等到結束事件的：只知道結束了
        foreach (var tool in carried.Unreported.ToList())
            results |= AddCarriedResult(c, carried, tool.StopId, EndedWithoutDetail(carried, tool));
        carried.Unreported.Clear();

        var live = carried.Work.Count > 0 ? carried.Work : null;
        if (live != null && lostWhy != null)
        {
            results |= AddLostWork(c, carried, lostWhy);
            if (IsLive(c))
            {
                EnsureItems(c);
                AddItem(c, new AgentChatItem
                {
                    Kind = AgentItemKind.Notice,
                    Text = CarriedWorkRules.LostNotice(BackgroundWorkRules.Labels(live.Tools), live.Count, lostWhy),
                    NoticeKind = AgentNoticeKind.BackgroundTask,
                });
                SaveConversation(c, saveItems: true);
            }
        }
        Log.Info($"對話 {c.Meta.Id} 留守的程序（帳戶 {carried.AccountId}）結束：{how}");
        Journal("carry.end", c, new JObject
        {
            ["from"] = carried.AccountId,
            ["how"] = how,
            ["left"] = live?.Count,
            ["tools"] = live is { Tools.Count: > 0 } ? BackgroundJournalRules.Tools(live.Tools) : null,
            ["interrupts"] = carried.Interrupts > 0 ? carried.Interrupts : null,
            ["sec"] = BackgroundJournalRules.Seconds(DateTime.Now - carried.CarriedAt),
        });
        carried.Work = new AgentBackgroundWorkEvent(0, Array.Empty<AgentBackgroundTool>());
        try
        {
            carried.Session.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warn($"結束留守的程序失敗：{ex.Message}");
        }
        if (!IsLive(c))
            return;
        CarriedChanged(c, endedNormally: lostWhy == null);
        // 這種 CLI 的更新可能就在等它（CheckBarrier 自己收掉的不必再檢查一次）
        if (checkBarrier)
            CheckBarrier(carried.Provider);
        if (results)
            ContinueAfterCarried(c);
    }

    /// <summary>還沒交給代理的結果放進 meta（跟著下一次存檔寫進 meta.json）</summary>
    private static void StoreCarriedResults(ConversationState c)
        => c.Meta.CarriedResults = c.CarriedResults.Count > 0 ? c.CarriedResults.ToArray() : null;

    /// <summary>app 停了超過這麼久才重開：還沒交給代理的結果不自動送（同中斷的一輪超過 1 小時不自動接續）</summary>
    private static readonly TimeSpan CarriedResultMaxAge = TimeSpan.FromHours(1);

    /// <summary>
    /// 啟動時：上次還沒交給代理的結果放回來——剛換版、重開的照常交給代理（對話閒置時的維護、接回的那一輪結束時）；
    /// 停下很久的不為它叫醒代理，附在下一則送出的訊息後面（同使用者自己停掉的）
    /// </summary>
    private void LoadCarriedResults(ConversationState c)
    {
        if (c.Meta.CarriedResults is not { Length: > 0 } saved)
            return;
        // app 停了多久看 meta.json 最後寫入的時間（執行中的每 30 秒與結束時都會寫；UpdatedAt 是這一輪開始的時間，很長的一輪會被當成很久以前）
        bool stale;
        try
        {
            stale = DateTime.Now - File.GetLastWriteTime(store.GetMetaPath(c.Meta.Id)) > CarriedResultMaxAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stale = true;
        }
        c.CarriedResults.AddRange(saved.Where(r => r is { Label: not null }).Select(r => stale ? r with { Quiet = true } : r));
    }

    /// <summary>
    /// app 結束之前（關程序之前）：留守的程序跟著結束。從清單消失、還沒等到結束事件的照記成結束了；還在跑的——這個對話的程序已經放開、
    /// 由新版接回的（代理主機）記成被中斷：接回成功後 running.json 不再說它們被停掉，沒有別的地方會告訴代理。
    /// 其他對話照舊由 running.json（或 resume.json）請代理確認，這裡不重複記
    /// </summary>
    private void KeepCarriedOnExit()
    {
        foreach (var c in conversations.Values.Where(c => c.Carried.Count > 0 && !c.IsReplica && IsLive(c)).ToList())
        {
            bool reattached = c.Restart.Plan is { Detached: not null };
            // 放開了、由新版接回的（AgentHub.CarriedDetach.cs）不會跟著結束：放開時已經先記好接不回去時的結果
            foreach (var carried in c.Carried.Where(k => !k.Retired && k.Detached == null))
            {
                foreach (var tool in carried.Unreported)
                    AddCarriedResult(c, carried, tool.StopId, EndedWithoutDetail(carried, tool));
                carried.Unreported.Clear();
                if (reattached)
                    AddLostWork(c, carried, "Clode Myriagent 更新時，原本的程序跟著結束了");
            }
        }
    }

    /// <summary>留守的程序還在跑的背景工作都記成被中斷；回傳有沒有記下</summary>
    private bool AddLostWork(ConversationState c, CarriedSession carried, string why)
    {
        bool added = false;
        foreach (var (stopId, result) in LostResults(carried, why))
            added |= AddCarriedResult(c, carried, stopId, result);
        return added;
    }

    /// <summary>留守的程序還在跑的背景工作各自「被中斷」的結果（已經有結果的不算）</summary>
    private static List<(string? StopId, CarriedResult Result)> LostResults(CarriedSession carried, string why)
    {
        if (carried.Work.Count < 1)
            return [];
        var lost = carried.Work.Tools.Where(t => string.IsNullOrEmpty(t.StopId) || !carried.Reported.Contains(t.StopId))
            .Select(t => (t.StopId, new CarriedResult(CarriedWorkRules.Label(t), CarriedOutcome.Lost, Why: why))).ToList();
        // 沒對到工具的背景工作：至少讓代理知道有東西被停了
        if (lost.Count == 0 && carried.Work.Tools.Count == 0)
            lost.Add((null, new CarriedResult(carried.Work.Count > 1 ? $"{carried.Work.Count} 個背景工作" : "背景工作", CarriedOutcome.Lost, Why: why)));
        return lost;
    }

    /// <summary>對話被刪、帳戶被移除的對話、app 結束：留守的程序直接關掉（不記結果、不加提示）</summary>
    private void DisposeCarried(ConversationState c, string how)
    {
        if (c.Carried.Count == 0)
            return;
        foreach (var carried in c.Carried.ToList())
        {
            carried.Retired = true;
            // 對話被刪而程序正放開在代理主機上：沒有人要了（app 結束時留著給新版接回）
            if (!disposed && carried.Detached is { } detached && !carried.Attaching)
                DiscardDetached(detached);
            if (!disposed)
                Journal("carry.end", c, new JObject { ["from"] = carried.AccountId, ["how"] = how, ["left"] = carried.Work.Count > 0 ? carried.Work.Count : null });
            try
            {
                carried.Session.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn($"結束留守的程序失敗：{ex.Message}");
            }
        }
        c.Carried.Clear();
        c.CarriedResults.Clear();
    }

    /// <summary>帳戶被移除：它留守在各個對話的程序收掉（登入資料要刪了）</summary>
    private void RetireCarriedOfAccount(string accountId)
    {
        foreach (var c in conversations.Values.Where(c => c.Carried.Count > 0).ToList())
        {
            foreach (var carried in c.Carried.Where(k => k.AccountId == accountId).ToList())
                RetireCarried(c, carried, "accountRemoved", lostWhy: $"帳戶「{carried.AccountLabel}」已移除");
        }
    }

    /// <summary>CLI 更新的屏障：這種 CLI 留守的程序數（自動更新不打擾：有就先不更新）</summary>
    private int CarriedCount(AgentProvider provider) => conversations.Values.Sum(c => c.Carried.Count(k => !k.Retired && k.Provider == provider));

    /// <summary>
    /// CLI 更新的屏障排空中：留守的程序還擋不擋（同一般對話的背景工作：不停掉它，等不到就放棄這次更新；使用者按了現在中斷的不等）。
    /// app 更新的屏障不看它：app 結束時才一起關（running.json 記著，新版請代理確認）
    /// </summary>
    private int CarriedHoldingBarrier(UpdateBarrier barrier)
    {
        if (barrier.AppUpdate || barrier.Urgency == CliUpdateUrgency.Immediate)
            return 0;
        return CarriedCount(barrier.Provider);
    }

    /// <summary>CLI 要換檔了（屏障裡的對話都停好，CheckBarrier）：這種 CLI 還留守的程序收掉，背景工作跟著停、告訴代理</summary>
    private void RetireCarriedForCliUpdate(AgentProvider provider)
    {
        foreach (var c in conversations.Values.Where(c => c.Carried.Count > 0).ToList())
        {
            foreach (var carried in c.Carried.Where(k => !k.Retired && k.Provider == provider).ToList())
                RetireCarried(c, carried, "cliUpdate", lostWhy: $"{AccountRules.ProviderName(provider)} 的 CLI 要更新，原本的程序已結束", checkBarrier: false);
        }
    }

    /// <summary>留守的背景工作裡有沒有高風險的操作（部署、推送…；running.json 的 RiskOperation：被 app 結束打斷後不自動接續）</summary>
    private CliRiskMatch? FindCarriedToolRisk(ConversationState c)
    {
        foreach (var tool in CarriedTools(c, stoppedByExit: true))
        {
            if (CliRestartRules.FindRisk(tool.ToolName, tool.ToolKind, tool.Title, tool.Detail, settings.CliRestartRiskExtra, settings.CliRestartRiskDisabled) is { } risk)
                return risk;
        }
        return null;
    }

    /// <summary>留守的背景工作變了：標頭、清單、系統匣、帳戶卡與 running.json 跟著更新</summary>
    private void CarriedChanged(ConversationState c, bool endedNormally)
    {
        MarkHeaderDirty(c);
        MarkListDirty();
        MarkAccountsDirty();
        UpdateTray();
        // 等背景工作的 running.json：背景工作自己跑完的直接刪（不是跟著程序沒的，不必留著等下次啟動接續）
        if (endedNormally && !c.Running && c.RunMarkerWaitingBackground && !ExitStopsBackgroundWork(c) && !c.RunMarkerStoppedByApp && !c.RunMarkerFrozen && !disposed)
        {
            c.RunMarkerWaitingBackground = false;
            DeleteRunMarker(c);
            return;
        }
        RefreshRunMarker(c);
    }

    // ───────────────────────────── 把結果交給現在的代理 ─────────────────────────────

    /// <summary>
    /// 有還沒交給代理的結果、對話閒置：隱藏送出（提示「背景工作已結束：…，代理接著處理」）；回傳有沒有送出。
    /// 執行中、換版途中、CLI 更新中、在等提問的回答時先留著（一輪結束、維護時再試）；排隊的訊息暫停中、短時間內已自動接續太多次時不自動送，
    /// 加提示說明——結果照樣留著，附在下一則送出的訊息後面（TakeCarriedAppendix）。只有使用者自己停掉的（Quiet）不為它叫代理
    /// </summary>
    private bool ContinueAfterCarried(ConversationState c)
    {
        if (c.CarriedResults.Count == 0)
            return false;
        // app 更新放開時先記的（接回有結果之前）還不能交（CarriedResultReady）
        var results = c.CarriedResults.Where(r => CarriedResultReady(c, r)).ToList();
        if (results.All(r => r.Quiet))
            return false;
        if (disposed || c.Running || c.IsDraft || c.IsReplica || !IsLive(c) || IsRestartInFlight(c) || IsCliUpdateBlocking(c.Meta.Provider))
            return false;
        if (c.PausedQuestion is { Status: AgentItemStatus.Waiting } || c.OverloadRetryTicket != 0 || c.PendingBackgroundCheck != null)
            return false;
        // 帳戶不能用（被移除、沒登入）：送了只會失敗，留著等使用者處理
        if (accounts.Find(c.Meta.AccountId) == null)
            return false;
        bool queuePaused = c.Queue.Count > 0;
        var now = BackgroundContinueClock();
        if (queuePaused || !BackgroundWorkRules.CanAutoContinue(c.BackgroundContinueTimes, now))
        {
            // 同一批結果只說明一次（結果留著：之後維護再來時次數降下來了就照常交給代理）
            if (c.CarriedNotContinued == results.Count)
                return false;
            c.CarriedNotContinued = results.Count;
            Journal("carry.notContinued", c, new JObject { ["why"] = queuePaused ? "queuePaused" : "limit", ["results"] = results.Count });
            EnsureItems(c);
            AddItem(c, new AgentChatItem { Kind = AgentItemKind.Notice, Text = CarriedWorkRules.NotContinuedNotice(results, queuePaused), NoticeKind = AgentNoticeKind.BackgroundTask });
            SaveConversation(c, saveItems: true);
            return false;
        }
        c.CarriedResults.RemoveAll(r => CarriedResultReady(c, r));
        StoreCarriedResults(c);
        c.CarriedNotContinued = 0;
        int continues = BackgroundWorkRules.NoteAutoContinue(c.BackgroundContinueTimes, now);
        var stillRunning = BackgroundWorkRules.Labels(CarriedTools(c));
        // 還在跑的已經寫在這則裡：送出時不必再附一次說明（TakeCarriedAppendix）
        foreach (var k in LiveCarried(c))
            k.Briefed = true;
        Log.Info($"對話 {c.Meta.Id} 留守的背景工作結束（{results.Count} 個），隱藏送出交給代理（近 1 小時第 {continues} 次）");
        Journal("carry.continue", c, new JObject
        {
            ["continues"] = continues,
            ["results"] = new JArray(results.Select(r => BackgroundJournalRules.Clip(r.Label))),
            ["stillRunning"] = stillRunning.Count > 0 ? new JArray(stillRunning) : null,
        });
        _ = SendCoreAsync(c, CarriedWorkRules.ResultsText(results, stillRunning), new List<AgentAttachment>(),
            hiddenNotice: CarriedWorkRules.ResultsNotice(results), hiddenNoticeKind: AgentNoticeKind.BackgroundTask, rememberLocal: false);
        return true;
    }

    private sealed partial class ConversationState
    {
        /// <summary>已經說明過「這次沒有自動接續」的結果數（同一批不重複加提示）</summary>
        public int CarriedNotContinued;
    }

    /// <summary>送出時附在訊息後面的留守說明與結果；沒送到 CLI 時 Restore 放回去</summary>
    private sealed class CarriedAppendix
    {
        public required string Text { get; init; }

        /// <summary>有結果一起附上時對話裡的提示（只有說明時是 null）</summary>
        public string? Notice { get; init; }

        public required Action Restore { get; init; }
    }

    /// <summary>
    /// 送出之前（SendCoreAsync）：要附在這則訊息後面交給代理的——還沒交給它的結果，以及第一次送給接手的代理時「還有背景工作在原本的程序裡跑」的說明。
    /// 斜線指令（交給 CLI 處理的不能改內容）、問卷的答案不附；沒有要附的回 null
    /// </summary>
    private CarriedAppendix? TakeCarriedAppendix(ConversationState c, string text, bool isAnswer)
    {
        if (c.Carried.Count == 0 && c.CarriedResults.Count == 0)
            return null;
        if (isAnswer || !AccountSwitchRules.ReturnsBeforeSend(text) || c.IsReplica)
            return null;
        var results = c.CarriedResults.Where(r => CarriedResultReady(c, r)).ToList();
        var unbriefed = LiveCarried(c).Where(k => !k.Briefed).ToList();
        // 還在跑的（已經有結果、清單還沒更新的不算：Claude 的結束通知比清單早到）
        var running = CarriedTools(c).ToList();
        int runningCount = CarriedRunningCount(c);
        if (results.Count == 0 && (unbriefed.Count == 0 || runningCount == 0))
            return null;
        var sb = new StringBuilder();
        if (results.Count > 0)
        {
            // 結果那一段也列出還在跑的，不必另外說明
            sb.Append(CarriedWorkRules.ResultsAppendix(results, BackgroundWorkRules.Labels(running)));
            c.CarriedResults.RemoveAll(r => CarriedResultReady(c, r));
            StoreCarriedResults(c);
        }
        else
        {
            sb.Append(CarriedWorkRules.KeptBrief(running, runningCount, HistoryOf(c).Full));
        }
        foreach (var k in unbriefed)
            k.Briefed = true;
        int notContinued = c.CarriedNotContinued;
        c.CarriedNotContinued = 0;
        return new CarriedAppendix
        {
            Text = sb.ToString(),
            Notice = results.Count > 0 ? CarriedWorkRules.AttachedNotice(results) : null,
            Restore = () =>
            {
                c.CarriedResults.InsertRange(0, results);
                StoreCarriedResults(c);
                SaveConversation(c, saveItems: false);
                c.CarriedNotContinued = notContinued;
                foreach (var k in unbriefed)
                    k.Briefed = false;
            },
        };
    }

    /// <summary>換了帳戶（開新的 CLI 對話）：之前留守的也要再告訴新的代理一次</summary>
    private static void ForgetCarriedBrief(ConversationState c)
    {
        foreach (var carried in c.Carried)
            carried.Briefed = false;
    }

    /// <summary>
    /// 維護（每 30 秒）：漏掉事件的補上——程序已經沒了、背景工作已經沒了的留守程序收掉；還沒交給代理的結果，對話閒置了就交
    /// </summary>
    private void TickCarried()
    {
        foreach (var c in conversations.Values.Where(c => c.Carried.Count > 0 || c.CarriedResults.Count > 0).ToList())
        {
            foreach (var carried in c.Carried.ToList())
            {
                if (carried.Retired || carried.Draining || carried.Offline)
                    continue;
                if (!carried.Session.HasLiveProcess)
                    RetireCarried(c, carried, "processGone", lostWhy: "原本的程序意外結束");
                else if (!carried.Session.HasLiveBackgroundWork)
                    OnCarriedWork(c, carried, new AgentBackgroundWorkEvent(0, Array.Empty<AgentBackgroundTool>()));
            }
            ContinueAfterCarried(c);
        }
    }

    // ───────────────────────────── 標頭、停止、詳細 ─────────────────────────────

    /// <summary>
    /// 標頭的 background 併入留守的背景工作：數量相加、工作接在後面，留守的那幾個帶 carried（原帳戶的名稱）。沒有留守的照原本的
    /// </summary>
    private static JObject? RenderBackgroundWithCarried(ConversationState c)
    {
        var own = BackgroundOf(c);
        var carried = LiveCarried(c).ToList();
        if (carried.Count == 0)
            return own != null ? BackgroundWorkRules.View(own.Count, own.Tools, c.BackgroundStarts, c.BackgroundSince) : null;
        var tools = new List<AgentBackgroundTool>();
        var starts = new List<DateTime>();
        int count = 0;
        DateTime? since = null;
        var ownKeys = new HashSet<string>(StringComparer.Ordinal);
        if (own != null)
        {
            count += own.Count;
            since = c.BackgroundSince;
            for (int i = 0; i < own.Tools.Count; i++)
            {
                tools.Add(own.Tools[i]);
                starts.Add(i < c.BackgroundStarts.Count ? c.BackgroundStarts[i] : c.BackgroundSince ?? DateTime.Now);
                ownKeys.Add(BackgroundTaskDetailRules.Key(own.Tools[i]));
            }
        }
        var carriedKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in carried)
        {
            count += k.Work.Count;
            if (k.Since is { } s && (since == null || s < since))
                since = s;
            for (int i = 0; i < k.Work.Tools.Count; i++)
            {
                tools.Add(k.Work.Tools[i]);
                starts.Add(i < k.Starts.Count ? k.Starts[i] : k.Since ?? k.CarriedAt);
                carriedKeys.TryAdd(BackgroundTaskDetailRules.Key(k.Work.Tools[i]), k.AccountLabel);
            }
        }
        var view = BackgroundWorkRules.View(count, tools, starts, since);
        CarriedWorkRules.MarkCarried(view, carriedKeys, ownKeys);
        // 留守的有幾個（網頁算「換帳戶會停掉幾個」時扣掉它們）
        if (view != null)
            view["carriedCount"] = carried.Sum(k => k.Work.Count);
        return view;
    }

    /// <summary>留守的程序裡，這個 stopId 的背景工作（taskStop）</summary>
    private static (CarriedSession Carried, AgentBackgroundTool Tool)? FindCarriedTool(ConversationState c, string stopId)
    {
        foreach (var carried in LiveCarried(c))
        {
            if (carried.Work.Tools.FirstOrDefault(t => t.StopId == stopId) is { } tool)
                return (carried, tool);
        }
        return null;
    }

    /// <summary>留守的程序裡，這個 key 的背景工作（taskDetail）</summary>
    private static (CarriedSession Carried, int Index)? FindCarriedDetail(ConversationState c, string key)
    {
        foreach (var carried in LiveCarried(c))
        {
            int index = FindTool(carried.Work.Tools, key);
            if (index >= 0)
                return (carried, index);
        }
        return null;
    }

    /// <summary>一輪結束時不要收尾的工具卡：留守的程序還在跑的背景指令（Codex）的卡片（它不受這一輪影響）</summary>
    private static void KeepCarriedToolCards(ConversationState c, HashSet<AgentChatItem> kept)
    {
        foreach (var carried in LiveCarried(c))
        {
            if (carried.Work.ToolIds is not { Count: > 0 } ids)
                continue;
            foreach (var id in ids)
            {
                if (c.BackgroundToolItems.TryGetValue(id, out var item) && item.Status == AgentItemStatus.Running)
                    kept.Add(item);
            }
        }
    }
}
