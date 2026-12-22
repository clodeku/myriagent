using Myriagent.Agents;
using Myriagent.Core;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 閒置對話的紀錄從記憶體放掉（<see cref="ItemsUnloadRules"/>；2026-12-17）：以前紀錄一載入就留到 app 結束，開著上百個分頁、
/// 每個都讀過的 app 光是紀錄就佔好幾 GB。
/// <list type="bullet">
/// <item>每次維護（30 秒）看一遍：沒人看、停下 30 分鐘、沒有任何還在進行的事、磁碟上的檔是最新的、檔案有 1 MB 以上的對話，
/// 清單換成空的、<c>ItemsLoaded</c> 改回 false——和 app 剛啟動、還沒開過這個對話時同一個狀態，之後要用照原本的方式再讀
/// （<see cref="EnsureItems"/>：送出、遠端指令、往上捲；開分頁走背景讀）</item>
/// <item>放掉之前記下每一項的建立順序（<c>Seq</c>），讀回來時沿用：開著的分頁還是放掉之前那一份，網頁靠 Seq 分辨新項目與還沒載入的較早項目</item>
/// <item>標頭裡從項目算出來的欄位（最近的指令、Codex 有沒有計畫）放掉之前記下來，沒載入的期間照記下的送</item>
/// <item>分頁又顯示出來時先在背景讀回來（4 MB 以上的，<see cref="WhenItemsLoaded"/>），使用者接著操作時不必在 UI 執行緒等</item>
/// </list>
/// 中樞預設不放（測試照舊一直留著），只有 <c>AppController</c> 以 <see cref="EnableItemsUnload"/> 打開；診斷時 <c>MYRIAGENT_AGENT_KEEP_ITEMS=1</c> 這次執行不放
/// </summary>
internal sealed partial class AgentHub
{
    private sealed partial class ConversationState
    {
        /// <summary>最後一次顯示在畫面上、執行中或載入紀錄的時間（放不放掉看它與 <see cref="LastActivity"/> 較晚的那個）</summary>
        public DateTime ItemsTouchedAt = DateTime.Now;

        /// <summary>放掉紀錄時每一項的建立順序（照清單順序）：讀回來時沿用；null＝沒有放掉過（或已經讀回來）</summary>
        public long[]? UnloadedSeqs;

        /// <summary>放掉紀錄時標頭的「最近的指令」（<see cref="RenderLastPrompt"/>）：沒載入的期間照它送</summary>
        public JObject? UnloadedLastPrompt;

        /// <summary>放掉紀錄時 Codex 的標頭有沒有可以執行的計畫：沒載入的期間照它送</summary>
        public bool UnloadedHasPlan;
    }

    /// <summary>
    /// 一次放掉這麼多（MB，items.json 的合計）就請執行階段在背景回收一次：放掉的紀錄都在第 2 代，等它自己回收可能要好幾個小時。
    /// 背景回收不停住 UI 執行緒，每 30 秒的維護最多一次
    /// </summary>
    private const double CollectAfterReleasedMb = 256;

    private bool itemsUnloadEnabled;

    /// <summary>沒人看、沒有動靜這麼久才放（測試調短）</summary>
    internal TimeSpan ItemsUnloadIdle { get; set; } = ItemsUnloadRules.Idle;

    /// <summary>items.json 小於這個大小的不放（測試調成 0）</summary>
    internal long ItemsUnloadMinBytes { get; set; } = ItemsUnloadRules.MinBytes;

    /// <summary>這次執行放掉過幾次（測試與記錄）</summary>
    internal int ItemsUnloadedCount { get; private set; }

    /// <summary>打開「閒置對話的紀錄從記憶體放掉」（AppController 在主視窗第一次就緒之後呼叫；中樞測試要測時自己打開）</summary>
    public void EnableItemsUnload()
    {
        if (disposed)
            return;
        if (Environment.GetEnvironmentVariable("MYRIAGENT_AGENT_KEEP_ITEMS") == "1")
        {
            Log.Info("MYRIAGENT_AGENT_KEEP_ITEMS=1：這次執行不把閒置對話的紀錄從記憶體放掉");
            return;
        }
        itemsUnloadEnabled = true;
    }

    /// <summary>測試用：這個對話現在為什麼不能放掉紀錄（null＝可以；不看檔案大小）</summary>
    internal string? ItemsUnloadBlockerForTests(string conversationId, DateTime now)
        => conversations.TryGetValue(conversationId, out var c) ? ItemsUnloadRules.Blocker(UnloadFactsOf(c), now, ItemsUnloadIdle) : "missing";

    /// <summary>測試用：這個對話還有沒送給畫面的項目更新（背景分頁節流中）</summary>
    internal bool ItemsFlushPendingForTests(string conversationId) => dirtyItems.ContainsKey(conversationId);

    /// <summary>測試用：這個對話的紀錄是被放掉的（不是還沒讀過）</summary>
    internal bool ItemsUnloadedForTests(string conversationId) => conversations.TryGetValue(conversationId, out var c) && c.UnloadedSeqs is not null;

    /// <summary>顯示在畫面上、執行中：記下時間；被放掉過的分頁顯示出來時先在背景讀回來</summary>
    private void TouchItems(ConversationState c)
    {
        c.ItemsTouchedAt = DateTime.Now;
        if (!c.ItemsLoaded && c.UnloadedSeqs is not null && c.PendingItemsLoad is null)
            WhenItemsLoaded(c, string.Empty, static () => { });
    }

    /// <summary>每次維護：看得到、執行中的記下時間；閒置夠久的放掉紀錄</summary>
    private void TickItemsUnload(DateTime now)
    {
        if (!itemsUnloadEnabled || disposed)
            return;
        List<(string Id, int Count, long Bytes)>? released = null;
        foreach (var c in conversations.Values)
        {
            if (!c.ItemsLoaded)
                continue;
            if (c.Running || c.VisibleViewIds.Count > 0)
            {
                c.ItemsTouchedAt = now;
                continue;
            }
            if (ItemsUnloadRules.Blocker(UnloadFactsOf(c), now, ItemsUnloadIdle) is not null)
                continue;
            // 其他條件都過了才讀檔案大小（每 30 秒對每個對話讀一次屬性沒有必要）
            var size = ItemsFileSize(c);
            if (!ItemsUnloadRules.WorthUnloading(size, ItemsUnloadMinBytes))
            {
                // 小的對話不再每次都看：等它下次被碰過、又停下夠久
                c.ItemsTouchedAt = now;
                continue;
            }
            var count = c.Items.Count;
            UnloadItems(c);
            (released ??= new()).Add((c.Meta.Id, count, size ?? 0));
        }
        if (released is null)
            return;
        ItemsUnloadedCount += released.Count;
        var mb = released.Sum(r => r.Bytes) / (1024.0 * 1024);
        Log.Info($"閒置的對話紀錄從記憶體放掉：{released.Count} 個對話、{released.Sum(r => r.Count)} 項、items.json 合計 {mb:0.0} MB"
                 + $"（{string.Join("、", released.Take(5).Select(r => $"{r.Id} {r.Count} 項"))}{(released.Count > 5 ? "…" : string.Empty)}）");
        if (mb >= CollectAfterReleasedMb)
            _ = Task.Run(static () => GC.Collect(2, GCCollectionMode.Forced, blocking: false));
    }

    private ItemsUnloadFacts UnloadFactsOf(ConversationState c)
    {
        var id = c.Meta.Id;
        return new ItemsUnloadFacts(
            Loaded: c.ItemsLoaded,
            Special: c.IsDraft || c.IsReplica,
            Visible: c.VisibleViewIds.Count > 0,
            UnknownView: c.ViewIds.Any(v => !viewsReportingVisibility.Contains(v)),
            Running: c.Running,
            LiveProcess: c.Session?.HasLiveProcess == true,
            BackgroundWork: HasBackgroundWork(c),
            Programs: HasPrograms(c),
            // 以訊息作答的卡（非同步提問）不算在 WaitingCount，app 重新啟動之後也不在 RequestItems：看項目本身
            AwaitingUser: c.WaitingCount > 0 || AwaitsUser(c) || c.RequestItems.Values.Any(i => i.Status == AgentItemStatus.Waiting),
            Queued: c.Queue.Count > 0 || c.PendingAttachments.Count > 0 || c.PendingFeedback.Count > 0 || c.QueueUnread,
            Unsaved: c.ItemsUnsaved,
            Writing: itemsWriter?.IsPending(id) == true,
            Loading: c.PendingItemsLoad is not null,
            TurnState: c.BlockItems.Count > 0 || c.ToolItems.Count > 0 || c.UnapprovedTools.Count > 0 || c.MovableTools.Count > 0
                       || c.BackgroundToolItems.Count > 0 || c.PlanItem is not null || c.PausedQuestion is not null || c.SteeringMessage is not null
                       || c.ImportingCount > 0 || c.Rewinding || c.TurnDiff is { Completed: false } || c.TurnDiffFinishing is { IsCompleted: false },
            RestartInFlight: IsRestartInFlight(c),
            FlushPending: dirtyItems.ContainsKey(id),
            LastTouched: c.ItemsTouchedAt,
            LastActivity: c.LastActivity);
    }

    /// <summary>
    /// 放掉一個對話的紀錄（UI 執行緒；條件由 <see cref="ItemsUnloadRules.Blocker"/> 判斷過）：記下建立順序與標頭要用的欄位，
    /// 清單換成空的、索引與一輪結束後還留著的參照一起放開
    /// </summary>
    private void UnloadItems(ConversationState c)
    {
        var items = c.Items;
        var seqs = new long[items.Count];
        for (var i = 0; i < items.Count; i++)
            seqs[i] = items[i].Seq;
        c.UnloadedLastPrompt = RenderLastPrompt(c);
        c.UnloadedHasPlan = c.Meta.Provider == AgentProvider.Codex && CodexHasPlan(c);
        c.UnloadedSeqs = seqs;
        c.Items = new List<AgentChatItem>();
        c.ItemsLoaded = false;
        // 磁碟上已經是最新的（沒有還沒存、排著或正在寫的），存檔快照跟著放開；讀回來時再準備一份
        c.SaveCache = null;
        c.Index.Release();
        // Ord 的配發要等下次載入時照檔案重新準備（同 app 剛啟動；SnapshotItems 在沒載入時交給引擎讀檔）
        c.OrdsReady = false;
        c.StreamFlushedAtMs.Clear();
        // 一輪結束後還握著舊項目的參照：已經回答過的、以訊息回答的卡片（程序已經關了，請求的鍵在新程序沒有意義）、上一輪的變更彙整卡
        c.RequestItems.Clear();
        if (c.TurnDiff is { Completed: true })
            c.TurnDiff = null;
    }

    /// <summary>
    /// 讀回被放掉的紀錄時沿用的建立順序（<see cref="ApplyLoadedItems"/>）：筆數對得上才沿用（<see cref="ItemsUnloadRules.ReusableSeqs"/>），
    /// 對不上時記一筆並讓開著的分頁整個重新載入（重新編號之後網頁手上的 Seq 對不上）
    /// </summary>
    private long[]? TakeUnloadedSeqs(ConversationState c, int loadedCount, JsonReadStatus status)
    {
        var saved = c.UnloadedSeqs;
        c.UnloadedSeqs = null;
        c.UnloadedLastPrompt = null;
        c.UnloadedHasPlan = false;
        c.ItemsTouchedAt = DateTime.Now;
        if (saved is null)
            return null;
        Log.Info($"讀回對話 {c.Meta.Id} 被放掉的紀錄（{loadedCount} 項）");
        var reuse = ItemsUnloadRules.ReusableSeqs(saved, loadedCount, status == JsonReadStatus.Ok);
        if (reuse is null)
        {
            Log.Warn($"對話 {c.Meta.Id} 放掉紀錄時有 {saved.Length} 項、讀回來 {loadedCount} 項（{status}）：重新編號、開著的分頁重新載入");
            var id = c.Meta.Id;
            host.BeginInvoke(() =>
            {
                if (disposed || !conversations.TryGetValue(id, out var live) || !ReferenceEquals(live, c))
                    return;
                foreach (var view in ViewsOf(c).ToList())
                    PostConversation(view, c, null, reload: true);
            });
        }
        return reuse;
    }

    /// <summary>Codex 的標頭：這個對話有沒有可以執行的計畫（做完、有內容的計畫工具卡）；紀錄被放掉的期間照放掉時記下的</summary>
    private static bool CodexHasPlan(ConversationState c)
        => c.ItemsLoaded
            ? c.Index.HasFinishedPlan(c.Items)
            : c.UnloadedHasPlan;
}
