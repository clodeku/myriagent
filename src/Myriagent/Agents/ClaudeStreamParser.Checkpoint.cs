namespace Myriagent.Agents;

/// <summary>
/// Claude 解析器在「一輪的 result 之後」的跨輪狀態（代理主機 H2，設計 docs/plans/2026-11-26-agent-host.md 第 10 節）：
/// 接回程序時，新的解析器從這份狀態起、把檢查點之後的 stdout 重播一遍，就回到放開當下的狀態——一輪之內的狀態（訊息區塊、工具、用量）
/// 都由重播重建，不必一項一項帶。一輪太長時檢查點會在中途往前移，那時連一輪之內的狀態也記（<see cref="Turn"/>）。
/// 寫進 resume.json：只加欄位，舊版忽略不認得的。
/// 新增「跨過 result 還要用」的解析器欄位時要加進來（沒加的後果：接回後那一項從空的開始）
/// </summary>
internal sealed class ClaudeParserCheckpoint
{
    /// <summary>存活的背景工作（task_id，依加入順序）、各是哪個工具開始的、種類</summary>
    public List<string> BackgroundTasks { get; set; } = new();

    public Dictionary<string, AgentBackgroundTool> TaskTools { get; set; } = new();

    public Dictionary<string, string> TaskTypes { get; set; } = new();

    /// <summary>前景指令的 task_id（結束時的通知不算背景工作完成）</summary>
    public List<string> ForegroundTasks { get; set; } = new();

    /// <summary>子代理自己開始、還沒結束的工作（task_id；舊版寫的沒有）</summary>
    public List<string> SubagentTasks { get; set; } = new();

    /// <summary>待辦清單（TaskCreate／TaskUpdate 累積的，依建立順序）</summary>
    public List<ClaudeTodoCheckpoint> Todos { get; set; } = new();

    /// <summary>上一則 result 的 modelUsage（程序的累計）；null＝這個程序還沒有基準，空的＝新的 session 從 0 起算</summary>
    public Dictionary<string, long[]>? LastModelUsage { get; set; }

    public string? ContextModel { get; set; }

    public long? LastContextTokens { get; set; }

    public string? ReplyModel { get; set; }

    /// <summary>主對話畫了卡的 Agent 工具（背景子代理的過程在一輪結束後還會接在它們的輸出）</summary>
    public List<string> AgentCards { get; set; } = new();

    public Dictionary<string, string> SubagentRoots { get; set; } = new();

    public Dictionary<string, ClaudeSubagentLogCheckpoint> SubagentLogs { get; set; } = new();

    /// <summary>結論還沒到（或回報過）的子代理卡片、子代理 → 開始它的 Agent 工具、在背景跑的 Agent 工具（2026-12-22 起，舊版寫的沒有）</summary>
    public Dictionary<string, bool> ReportCards { get; set; } = new();

    public Dictionary<string, string> AgentTasks { get; set; } = new();

    public List<string> FollowedAgents { get; set; } = new();

    public bool ApiKeyNoticeShown { get; set; }

    /// <summary>已經提示過的「自動模式沒辦法檢查」的動作（依提示的順序；接回後同一個動作不再提示一次）</summary>
    public List<string> UncheckedReported { get; set; } = new();

    /// <summary>
    /// 一輪之內的狀態（2027-01-01 起）：檢查點記在一輪中途時才有；null＝記在一輪的 result 之後（一輪之內的狀態由重播重建）。
    /// 讀不懂這個欄位的舊版接不回這種檢查點（會話的狀態另外用新的 Version 擋下）
    /// </summary>
    public ClaudeParserTurnCheckpoint? Turn { get; set; }
}

/// <summary>
/// 解析器其餘的全部狀態（一輪中途的檢查點用）：還原之後和沒有中斷過的解析器完全一樣。
/// 解析器新增欄位時不是加在 <see cref="ClaudeParserCheckpoint"/> 就是加在這裡（ClaudeParserCheckpointTests 以反射逐欄擋下漏掉的）
/// </summary>
internal sealed class ClaudeParserTurnCheckpoint
{
    public List<string> RunningTools { get; set; } = new();

    public List<string> FinishedTools { get; set; } = new();

    public List<string> CardToolIds { get; set; } = new();

    public List<string> NotifiedToolIds { get; set; } = new();

    public Dictionary<string, string> MessageBlocks { get; set; } = new();

    public Dictionary<string, string> StreamOnlyTools { get; set; } = new();

    public Dictionary<string, string> NotifiedReports { get; set; } = new();

    public Dictionary<string, AgentBackgroundTool> OpenCardTools { get; set; } = new();

    /// <summary>全部工作的登記（跨輪的那一份只帶背景清單上的；前景跑到一半、之後才移到背景的也要認得）</summary>
    public Dictionary<string, AgentBackgroundTool> TaskTools { get; set; } = new();

    public Dictionary<string, string> TaskTypes { get; set; } = new();

    public List<string> SubagentTasks { get; set; } = new();

    public string? LastToolResultId { get; set; }

    public string? LastStopReason { get; set; }

    public Dictionary<string, long[]> MessageUsage { get; set; } = new();

    public Dictionary<string, string?> MessageModels { get; set; } = new();

    public Dictionary<string, long[]> Counted { get; set; } = new();

    public List<string> StreamedMessageIds { get; set; } = new();

    public List<ClaudeBlockCheckpoint> Blocks { get; set; } = new();

    public List<string> StartedToolIds { get; set; } = new();

    public Dictionary<string, string> ToolNames { get; set; } = new();

    public Dictionary<string, string> ToolFilePaths { get; set; } = new();

    /// <summary>還在等 TaskCreate 結果給編號的待辦（Id 是 tool_use_id；照順序）</summary>
    public List<ClaudeTodoCheckpoint> PendingTodos { get; set; } = new();

    public List<string> PlanToolIds { get; set; } = new();

    public string CurrentMessageId { get; set; } = string.Empty;

    public int SyntheticBlockCounter { get; set; }

    public bool RetryNoticeShown { get; set; }

    public bool InterruptMarkerSeen { get; set; }

    public bool RateLimitRejected { get; set; }

    /// <summary>毫秒（Unix 時間）：日期字串經 JObject 讀寫會被換成別的格式</summary>
    public long? RateLimitRejectedResetsAtMs { get; set; }

    public string? RateLimitRejectedType { get; set; }

    public string? RateLimitRejectedText { get; set; }

    public string? UsageLimitText { get; set; }

    public bool QuotaExhaustedReported { get; set; }

    public bool RateLimitErrorNotQuota { get; set; }

    public bool OverloadedThisTurn { get; set; }

    public bool LoginLostReported { get; set; }

    /// <summary>最近的工具呼叫（照看到的順序）</summary>
    public List<KeyValuePair<string, string>> RecentActions { get; set; } = new();

    public List<string> SubagentToolIds { get; set; } = new();
}

/// <summary>串流中的一個區塊（content_block_start 到 stop）</summary>
internal sealed class ClaudeBlockCheckpoint
{
    public int Index { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string BlockId { get; set; } = string.Empty;

    public string? ToolUseId { get; set; }

    public string? ToolName { get; set; }

    public bool Open { get; set; }

    public string Text { get; set; } = string.Empty;
}

internal sealed class ClaudeTodoCheckpoint
{
    public string Id { get; set; } = string.Empty;

    public string Content { get; set; } = string.Empty;

    public string ActiveForm { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;
}

internal sealed class ClaudeSubagentLogCheckpoint
{
    public List<string> Lines { get; set; } = new();

    public int Total { get; set; }
}

internal sealed partial class ClaudeStreamParser
{
    /// <summary>
    /// 現在的狀態。會話在每則 result 處理完之後叫（這時一輪之內的狀態都收尾了，只記跨輪的）；<paramref name="midTurn"/>＝一輪中途也能記：
    /// 連同一輪之內的全部狀態（任何一行處理完之後都可以），在讀取執行緒上叫
    /// </summary>
    public ClaudeParserCheckpoint ExportCheckpoint(bool midTurn = false)
    {
        var background = ExportBackground();
        return new ClaudeParserCheckpoint
        {
            BackgroundTasks = background.Tasks,
            TaskTools = background.Tools,
            TaskTypes = background.Types,
            ForegroundTasks = foregroundTasks.ToList(),
            SubagentTasks = subagentTasks.Where(id => foregroundTasks.Contains(id) || backgroundTasks.Contains(id)).ToList(),
            Todos = tasks.Select(kv => new ClaudeTodoCheckpoint { Id = kv.Key, Content = kv.Value.Content, ActiveForm = kv.Value.ActiveForm, Status = kv.Value.Status }).ToList(),
            LastModelUsage = CloneUsage(lastModelUsage),
            ContextModel = contextModel,
            LastContextTokens = lastContextTokens,
            ReplyModel = replyModel,
            AgentCards = agentCardIds.ToList(),
            SubagentRoots = new Dictionary<string, string>(subagentRoots, StringComparer.Ordinal),
            SubagentLogs = subagentLogs.ToDictionary(kv => kv.Key, kv => new ClaudeSubagentLogCheckpoint { Lines = kv.Value.Lines.ToList(), Total = kv.Value.Total }, StringComparer.Ordinal),
            ReportCards = new Dictionary<string, bool>(reportCards, StringComparer.Ordinal),
            AgentTasks = new Dictionary<string, string>(agentTasks, StringComparer.Ordinal),
            FollowedAgents = followedAgents.ToList(),
            ApiKeyNoticeShown = ApiKeyNoticeShown,
            UncheckedReported = uncheckedOrder.ToList(),
            Turn = midTurn ? ExportTurn() : null,
        };
    }

    private ClaudeParserTurnCheckpoint ExportTurn() => new()
    {
        RunningTools = runningTools.ToList(),
        FinishedTools = finishedTools.ToList(),
        CardToolIds = cardToolIds.ToList(),
        NotifiedToolIds = notifiedToolIds.ToList(),
        MessageBlocks = new Dictionary<string, string>(messageBlocks, StringComparer.Ordinal),
        StreamOnlyTools = new Dictionary<string, string>(streamOnlyTools, StringComparer.Ordinal),
        NotifiedReports = new Dictionary<string, string>(notifiedReports, StringComparer.Ordinal),
        OpenCardTools = new Dictionary<string, AgentBackgroundTool>(openCardTools, StringComparer.Ordinal),
        TaskTools = new Dictionary<string, AgentBackgroundTool>(taskTools, StringComparer.Ordinal),
        TaskTypes = new Dictionary<string, string>(taskTypes, StringComparer.Ordinal),
        SubagentTasks = subagentTasks.ToList(),
        LastToolResultId = LastToolResultId,
        LastStopReason = LastStopReason,
        MessageUsage = CloneUsage(messageUsage)!,
        MessageModels = new Dictionary<string, string?>(messageModels, StringComparer.Ordinal),
        Counted = ExportCounted(),
        StreamedMessageIds = streamedMessageIds.ToList(),
        Blocks = blocks.Select(kv => new ClaudeBlockCheckpoint
        {
            Index = kv.Key,
            Kind = kv.Value.Kind,
            BlockId = kv.Value.BlockId,
            ToolUseId = kv.Value.ToolUseId,
            ToolName = kv.Value.ToolName,
            Open = kv.Value.Open,
            Text = kv.Value.Buffer.ToString(),
        }).ToList(),
        StartedToolIds = startedToolIds.ToList(),
        ToolNames = new Dictionary<string, string>(toolNames, StringComparer.Ordinal),
        ToolFilePaths = new Dictionary<string, string>(toolFilePaths, StringComparer.Ordinal),
        PendingTodos = pendingTaskCreates.Select(kv => new ClaudeTodoCheckpoint { Id = kv.Key, Content = kv.Value.Content, ActiveForm = kv.Value.ActiveForm, Status = kv.Value.Status }).ToList(),
        PlanToolIds = planToolIds.ToList(),
        CurrentMessageId = currentMessageId,
        SyntheticBlockCounter = syntheticBlockCounter,
        RetryNoticeShown = retryNoticeShown,
        InterruptMarkerSeen = interruptMarkerSeen,
        RateLimitRejected = rateLimitRejected,
        RateLimitRejectedResetsAtMs = rateLimitRejectedResetsAt?.ToUnixTimeMilliseconds(),
        RateLimitRejectedType = rateLimitRejectedType,
        RateLimitRejectedText = rateLimitRejectedText,
        UsageLimitText = usageLimitText,
        QuotaExhaustedReported = quotaExhaustedReported,
        RateLimitErrorNotQuota = rateLimitErrorNotQuota,
        OverloadedThisTurn = overloadedThisTurn,
        LoginLostReported = loginLostReported,
        RecentActions = recentActionOrder.Where(recentActions.ContainsKey).Select(id => KeyValuePair.Create(id, recentActions[id])).ToList(),
        SubagentToolIds = subagentToolOrder.ToList(),
    };

    private void RestoreTurn(ClaudeParserTurnCheckpoint turn)
    {
        AddAll(runningTools, turn.RunningTools);
        AddAll(finishedTools, turn.FinishedTools);
        AddAll(cardToolIds, turn.CardToolIds);
        AddAll(notifiedToolIds, turn.NotifiedToolIds);
        AddAll(messageBlocks, turn.MessageBlocks);
        AddAll(streamOnlyTools, turn.StreamOnlyTools);
        AddAll(notifiedReports, turn.NotifiedReports);
        AddAll(openCardTools, turn.OpenCardTools);
        AddAll(taskTools, turn.TaskTools);
        AddAll(taskTypes, turn.TaskTypes);
        AddAll(subagentTasks, turn.SubagentTasks);
        LastToolResultId = turn.LastToolResultId;
        LastStopReason = turn.LastStopReason;
        AddAll(messageUsage, turn.MessageUsage);
        foreach (var (id, model) in turn.MessageModels ?? new Dictionary<string, string?>())
            messageModels[id] = model;
        RestoreCounted(turn.Counted);
        AddAll(streamedMessageIds, turn.StreamedMessageIds);
        foreach (var block in turn.Blocks ?? new List<ClaudeBlockCheckpoint>())
        {
            if (block == null)
                continue;
            var restored = new BlockState
            {
                Kind = block.Kind ?? string.Empty,
                BlockId = block.BlockId ?? string.Empty,
                ToolUseId = block.ToolUseId,
                ToolName = block.ToolName,
                Open = block.Open,
            };
            restored.Buffer.Append(block.Text);
            blocks[block.Index] = restored;
        }
        AddAll(startedToolIds, turn.StartedToolIds);
        AddAll(toolNames, turn.ToolNames);
        AddAll(toolFilePaths, turn.ToolFilePaths);
        foreach (var todo in turn.PendingTodos ?? new List<ClaudeTodoCheckpoint>())
        {
            if (todo is { Id.Length: > 0 })
                pendingTaskCreates[todo.Id] = new TaskEntry(todo.Content ?? string.Empty, todo.ActiveForm ?? string.Empty, todo.Status ?? string.Empty);
        }
        AddAll(planToolIds, turn.PlanToolIds);
        currentMessageId = turn.CurrentMessageId ?? string.Empty;
        syntheticBlockCounter = turn.SyntheticBlockCounter;
        retryNoticeShown = turn.RetryNoticeShown;
        interruptMarkerSeen = turn.InterruptMarkerSeen;
        rateLimitRejected = turn.RateLimitRejected;
        rateLimitRejectedResetsAt = turn.RateLimitRejectedResetsAtMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        rateLimitRejectedType = turn.RateLimitRejectedType;
        rateLimitRejectedText = turn.RateLimitRejectedText;
        usageLimitText = turn.UsageLimitText;
        quotaExhaustedReported = turn.QuotaExhaustedReported;
        rateLimitErrorNotQuota = turn.RateLimitErrorNotQuota;
        overloadedThisTurn = turn.OverloadedThisTurn;
        loginLostReported = turn.LoginLostReported;
        foreach (var (id, action) in turn.RecentActions ?? new List<KeyValuePair<string, string>>())
        {
            if (!string.IsNullOrEmpty(id) && recentActions.TryAdd(id, action ?? string.Empty))
                recentActionOrder.Enqueue(id);
        }
        foreach (var id in turn.SubagentToolIds ?? new List<string>())
            RememberSubagentTool(id);
    }

    private static void AddAll(HashSet<string> target, IEnumerable<string>? source)
    {
        foreach (var value in source ?? Enumerable.Empty<string>())
        {
            if (!string.IsNullOrEmpty(value))
                target.Add(value);
        }
    }

    private static void AddAll<T>(Dictionary<string, T> target, IReadOnlyDictionary<string, T>? source)
        where T : class
    {
        foreach (var (key, value) in source ?? new Dictionary<string, T>())
        {
            if (!string.IsNullOrEmpty(key) && value != null)
                target[key] = value;
        }
    }

    /// <summary>從檢查點建立解析器（接回程序）：之後把檢查點之後的 stdout 一行一行交給 Parse 重播，再讀新的</summary>
    public static ClaudeStreamParser FromCheckpoint(ClaudeParserCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var parser = new ClaudeStreamParser { ApiKeyNoticeShown = checkpoint.ApiKeyNoticeShown };
        parser.RestoreBackground(checkpoint.BackgroundTasks, checkpoint.TaskTools, checkpoint.TaskTypes);
        // RestoreBackground 為了和 H1 的格式一致把工具的 TaskId／StopId 清掉；BackgroundTools 回報時會照 task_id 補回
        foreach (var id in checkpoint.ForegroundTasks ?? new List<string>())
        {
            if (!string.IsNullOrEmpty(id))
                parser.foregroundTasks.Add(id);
        }
        foreach (var id in checkpoint.SubagentTasks ?? new List<string>())
        {
            if (!string.IsNullOrEmpty(id))
                parser.subagentTasks.Add(id);
        }
        foreach (var todo in checkpoint.Todos ?? new List<ClaudeTodoCheckpoint>())
        {
            if (todo is { Id.Length: > 0 })
                parser.tasks[todo.Id] = new TaskEntry(todo.Content ?? string.Empty, todo.ActiveForm ?? string.Empty, todo.Status ?? string.Empty);
        }
        parser.lastModelUsage = CloneUsage(checkpoint.LastModelUsage);
        parser.contextModel = checkpoint.ContextModel;
        parser.lastContextTokens = checkpoint.LastContextTokens;
        parser.replyModel = checkpoint.ReplyModel;
        foreach (var id in checkpoint.AgentCards ?? new List<string>())
        {
            if (!string.IsNullOrEmpty(id))
                parser.agentCardIds.Add(id);
        }
        foreach (var (child, root) in checkpoint.SubagentRoots ?? new Dictionary<string, string>())
        {
            if (!string.IsNullOrEmpty(child) && !string.IsNullOrEmpty(root))
                parser.subagentRoots[child] = root;
        }
        foreach (var (card, log) in checkpoint.SubagentLogs ?? new Dictionary<string, ClaudeSubagentLogCheckpoint>())
        {
            if (string.IsNullOrEmpty(card) || log == null)
                continue;
            var restored = new SubagentLog { Total = log.Total };
            foreach (var line in log.Lines ?? new List<string>())
                restored.Lines.Enqueue(line);
            parser.subagentLogs[card] = restored;
        }
        foreach (var (card, reported) in checkpoint.ReportCards ?? new Dictionary<string, bool>())
        {
            if (!string.IsNullOrEmpty(card))
                parser.reportCards[card] = reported;
        }
        foreach (var (task, card) in checkpoint.AgentTasks ?? new Dictionary<string, string>())
        {
            if (!string.IsNullOrEmpty(task) && !string.IsNullOrEmpty(card))
                parser.agentTasks[task] = card;
        }
        foreach (var card in checkpoint.FollowedAgents ?? new List<string>())
        {
            if (!string.IsNullOrEmpty(card))
                parser.followedAgents.Add(card);
        }
        foreach (var key in checkpoint.UncheckedReported ?? new List<string>())
        {
            if (!string.IsNullOrEmpty(key))
                parser.RememberUnchecked(key);
        }
        if (checkpoint.Turn is { } turn)
            parser.RestoreTurn(turn);
        return parser;
    }

    /// <summary>
    /// 上一則 result 之後已記過的 token（放開程序當下的值）：含子代理逐字稿讀到的（AddSubagentUsage）——那部分不在 stdout 裡，重播重建不出來；
    /// 接回的解析器重播完以它為準，這一輪的 result 才不會把已記過的再補一次
    /// </summary>
    public Dictionary<string, long[]> ExportCounted() => CloneUsage(countedSinceResult) ?? new Dictionary<string, long[]>(StringComparer.Ordinal);

    public void RestoreCounted(IReadOnlyDictionary<string, long[]>? counted)
    {
        if (counted == null)
            return;
        countedSinceResult.Clear();
        foreach (var (model, fields) in counted)
        {
            if (!string.IsNullOrEmpty(model) && fields != null)
                countedSinceResult[model] = (long[])fields.Clone();
        }
    }

    private static Dictionary<string, long[]>? CloneUsage(IReadOnlyDictionary<string, long[]>? usage)
        => usage?.Where(kv => kv.Value != null).ToDictionary(kv => kv.Key, kv => (long[])kv.Value.Clone(), StringComparer.Ordinal);
}
