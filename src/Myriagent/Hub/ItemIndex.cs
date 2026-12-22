using Myriagent.Agents;

namespace Myriagent.Hub;

/// <summary>
/// 一個對話的項目清單的索引（2026-12-09）：依 id 找項目、等使用者回應的卡片。以前這些都是把整個清單掃一遍——
/// 「等你回應」每次會話事件、每秒的維護對每個對話各掃一次，畫面更新每 50 ms 依 id 掃一次；對話長到幾萬項、開著上百個分頁時，
/// UI 執行緒忙碌的時間將近一半花在這裡（實機：115 個載入的對話共 50 多萬項）。
/// <para>
/// 清單本身不知道自己被改了（<c>List&lt;T&gt;</c>），所以索引每次使用前自己對：清單物件沒換、已經看過的那一段最後一項還是同一個物件，
/// 就只看後面新加的（對話幾乎都是在尾端加項目）；否則整份重建。移除、插入、清空重放都會讓「看過的最後一項」換掉而被發現；
/// 只有就地換掉中間某一項（<c>Items[i] = 新物件</c>）發現不了，那種地方要自己呼叫 <see cref="Reset"/>。
/// 項目的 id 在放進清單之後不會再改（改了的話依 id 找會退回整份掃描，結果照樣正確）。只在 UI 執行緒使用
/// </para>
/// </summary>
internal sealed class ItemIndex
{
    /// <summary>測試：每次查詢都和整份掃描的結果比對，不一樣就丟例外（測試組件在啟動時打開）</summary>
    internal static bool Verify { get; set; }

    private Cursor idCursor;
    private Cursor cardCursor;
    private Cursor runningCursor;
    private Cursor planCursor;

    /// <summary>id → 在清單裡的位置（同一個 id 有兩個時是前面那個，同 FirstOrDefault）</summary>
    private Dictionary<string, int>? positions;

    /// <summary>清單裡有重複的 id（不應該；壞掉的紀錄）：要「每一個」的查詢退回整份掃描</summary>
    private bool duplicates;

    /// <summary>可能等使用者回應的項目（卡片，以及看到時就是等待中的其他項目），照清單的順序</summary>
    private readonly List<AgentChatItem> cards = new();

    /// <summary>
    /// 看到的當下是執行中的項目，加上之後又改成執行中的（<see cref="NoteRunning"/>）；已經結束的留著沒關係，查詢時再看狀態
    /// </summary>
    private readonly HashSet<AgentChatItem> running = new(ReferenceEqualityComparer.Instance);

    /// <summary>計畫的工具卡（Codex 規劃模式的 plan；種類建立之後不改）</summary>
    private readonly List<AgentChatItem> plans = new();

    /// <summary><see cref="running"/> 裡結束的項目多到這個數才清一次</summary>
    private const int RunningPruneAt = 512;

    /// <summary>清單被改過（移除、插在中間、重排）：下次使用時整份重建</summary>
    public void Reset()
    {
        idCursor = default;
        cardCursor = default;
        runningCursor = default;
        planCursor = default;
    }

    /// <summary>
    /// 清單整個從記憶體放掉（閒置的對話放掉紀錄，AgentHub.ItemsUnload.cs）：連位置表與卡片清單一起放開，
    /// 不然它們握著的 id 字串、卡片項目與上一份清單要等下次使用才會被換掉
    /// </summary>
    public void Release()
    {
        Reset();
        positions = null;
        duplicates = false;
        cards.Clear();
        cards.TrimExcess();
        running.Clear();
        running.TrimExcess();
        plans.Clear();
        plans.TrimExcess();
    }

    /// <summary>
    /// 就地換掉一項（<c>items[index] = item</c>；複本每次串流更新都是換掉同一個 id 的那一項）：索引跟著改，不必整份重建
    /// </summary>
    public void Replace(List<AgentChatItem> items, int index, AgentChatItem item)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(item);
        var old = items[index];
        items[index] = item;

        if (ReferenceEquals(idCursor.Source, items) && index < idCursor.Scanned)
        {
            if (old is not null && string.Equals(old.Id, item.Id, StringComparison.Ordinal))
                idCursor = idCursor.Replaced(index, item);
            else
                idCursor = default;
        }

        if (ReferenceEquals(cardCursor.Source, items) && index < cardCursor.Scanned)
        {
            var at = -1;
            for (var i = 0; i < cards.Count && old is not null; i++)
            {
                if (ReferenceEquals(cards[i], old))
                {
                    at = i;
                    break;
                }
            }

            var candidate = IsCandidate(item);
            if (at >= 0 && candidate)
            {
                cards[at] = item;
                cardCursor = cardCursor.Replaced(index, item);
            }
            else if (at < 0 && !candidate)
            {
                cardCursor = cardCursor.Replaced(index, item);
            }
            else
            {
                cardCursor = default;
            }
        }

        if (ReferenceEquals(runningCursor.Source, items) && index < runningCursor.Scanned)
        {
            if (old is not null)
                running.Remove(old);
            NoteRunning(item);
            runningCursor = runningCursor.Replaced(index, item);
        }

        if (ReferenceEquals(planCursor.Source, items) && index < planCursor.Scanned)
            planCursor = (old is not null && IsPlan(old)) || IsPlan(item) ? default : planCursor.Replaced(index, item);
    }

    /// <summary>
    /// 清單裡的一項變了（<c>MarkItemDirty</c>）：現在是執行中的記下來——已經看過的項目之後又改回執行中的（Codex 的背景指令在換版接回時、
    /// 計畫卡又開始更新）只看新加的那幾項發現不了。改了狀態卻不通知畫面的路徑不應該有；有的話測試的 <see cref="Verify"/> 會擋下
    /// </summary>
    public void NoteRunning(AgentChatItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Status == AgentItemStatus.Running)
            running.Add(item);
    }

    /// <summary>
    /// 執行中的項目，照清單的順序：同 <c>items.Where(i => i.Status == Running).ToList()</c>（一份新的清單：走訪時可以改狀態、移除項目）。
    /// 每次畫標頭、維護、判斷在等什麼都要問，很長的對話掃一遍要幾毫秒，執行中的只有幾個
    /// </summary>
    public List<AgentChatItem> Running(List<AgentChatItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (!runningCursor.Continues(items))
        {
            running.Clear();
            runningCursor = default;
        }

        for (var i = runningCursor.Scanned; i < items.Count; i++)
        {
            if (items[i] is { } added)
                NoteRunning(added);
        }

        runningCursor = Cursor.At(items);
        if (running.Count >= RunningPruneAt)
            running.RemoveWhere(static i => i.Status != AgentItemStatus.Running);

        var found = new List<(int Index, AgentChatItem Item)>();
        var scan = false;
        foreach (var item in running)
        {
            if (item.Status != AgentItemStatus.Running)
                continue;
            var index = IndexOf(items, item.Id);
            // 不在清單裡（拿掉之後事件還晚到）不算；同一個 id 有兩個（壞掉的紀錄）就整份掃
            if (index < 0)
                continue;
            if (!ReferenceEquals(items[index], item))
            {
                scan = true;
                break;
            }
            found.Add((index, item));
        }

        List<AgentChatItem> result;
        if (scan)
        {
            result = items.Where(static i => i is { Status: AgentItemStatus.Running }).ToList();
        }
        else
        {
            if (found.Count > 1)
                found.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            result = new List<AgentChatItem>(found.Count);
            foreach (var (_, item) in found)
                result.Add(item);
        }

        if (Verify && !result.SequenceEqual(items.Where(static i => i is { Status: AgentItemStatus.Running })))
            throw new InvalidOperationException("項目索引和清單對不上：執行中的項目");
        return result;
    }

    /// <summary>
    /// 等待中的項目，照清單的順序：同 <c>items.Where(i => i.Status == Waiting).ToList()</c>（一份新的清單：走訪時可以改狀態）
    /// </summary>
    public List<AgentChatItem> Waiting(List<AgentChatItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        SyncCards(items);
        var result = new List<AgentChatItem>();
        foreach (var item in cards)
        {
            if (item.Status == AgentItemStatus.Waiting)
                result.Add(item);
        }

        if (Verify && !result.SequenceEqual(items.Where(static i => i is { Status: AgentItemStatus.Waiting })))
            throw new InvalidOperationException("項目索引和清單對不上：等待中的項目");
        return result;
    }

    /// <summary>
    /// 有沒有做完、有內容的計畫工具卡（Codex 的標頭：可以執行計畫）：同
    /// <c>items.Any(i => i.Kind == Tool &amp;&amp; i.ToolKind == "plan" &amp;&amp; i.Status == Done &amp;&amp; !string.IsNullOrWhiteSpace(i.Text))</c>
    /// </summary>
    public bool HasFinishedPlan(List<AgentChatItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (!planCursor.Continues(items))
        {
            plans.Clear();
            planCursor = default;
        }

        for (var i = planCursor.Scanned; i < items.Count; i++)
        {
            if (items[i] is { } item && IsPlan(item))
                plans.Add(item);
        }

        planCursor = Cursor.At(items);
        var has = plans.Exists(IsFinishedPlan);
        if (Verify && has != items.Exists(static i => i is not null && IsPlan(i) && IsFinishedPlan(i)))
            throw new InvalidOperationException("項目索引和清單對不上：做完的計畫");
        return has;
    }

    private static bool IsPlan(AgentChatItem item) => item.Kind == AgentItemKind.Tool && item.ToolKind == "plan";

    private static bool IsFinishedPlan(AgentChatItem item) => item.Status == AgentItemStatus.Done && !string.IsNullOrWhiteSpace(item.Text);

    /// <summary>同 <c>items.Contains(item)</c>（比的是同一個物件）</summary>
    public bool Contains(List<AgentChatItem> items, AgentChatItem? item)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (item is null)
            return false;
        var index = item.Id is { } id ? IndexOf(items, id) : -1;
        // 那個 id 的第一個不是它（重複的 id、沒有 id）：整份比一次
        return index >= 0 && ReferenceEquals(items[index], item) || (index >= 0 || item.Id is null) && items.Exists(i => ReferenceEquals(i, item));
    }

    /// <summary>同 <c>items.FirstOrDefault(i => i?.Id == id)</c></summary>
    public AgentChatItem? Find(List<AgentChatItem> items, string? id)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (id is null)
            return null;
        var index = IndexOf(items, id);
        return index < 0 ? null : items[index];
    }

    /// <summary>同 <c>items.FindIndex(i => i?.Id == id)</c></summary>
    public int IndexOf(List<AgentChatItem> items, string id)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(id);
        SyncIds(items);
        int index;
        if (positions!.TryGetValue(id, out var at) && at < items.Count && items[at] is { } hit && string.Equals(hit.Id, id, StringComparison.Ordinal))
        {
            index = at;
        }
        else
        {
            // 索引裡沒有、或那個位置的項目對不上（id 被改過）：整份掃一次，結果一定正確；找得到表示索引過時了，下次重建
            index = Scan(items, id);
            if (index >= 0)
                idCursor = default;
        }

        if (Verify && index != Scan(items, id))
            throw new InvalidOperationException($"項目索引和清單對不上：{id} 索引說在 {index}、清單在 {Scan(items, id)}");
        return index;
    }

    /// <summary>
    /// 這些 id 的項目，照清單的順序（同 <c>items.Where(i => ids.Contains(i.Id))</c>；id 不重複時）。
    /// 畫面更新每 50 ms 一次、每次只有幾個 id，不必把整個清單掃一遍
    /// </summary>
    public List<AgentChatItem> FindAll(List<AgentChatItem> items, IReadOnlyCollection<string> ids)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(ids);
        SyncIds(items);
        if (duplicates)
            return ScanAll(items, ids);
        var found = new List<(int Index, AgentChatItem Item)>(ids.Count);
        foreach (var id in ids)
        {
            if (id is null)
                continue;
            var index = IndexOf(items, id);
            if (index >= 0)
                found.Add((index, items[index]));
        }

        if (found.Count > 1)
            found.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        var result = new List<AgentChatItem>(found.Count);
        foreach (var (_, item) in found)
            result.Add(item);
        if (Verify && !result.SequenceEqual(ScanAll(items, ids)))
            throw new InvalidOperationException("項目索引和清單對不上：依 id 找一批項目");
        return result;
    }

    private static List<AgentChatItem> ScanAll(List<AgentChatItem> items, IReadOnlyCollection<string> ids)
    {
        var set = ids as ISet<string> ?? new HashSet<string>(ids, StringComparer.Ordinal);
        var result = new List<AgentChatItem>();
        foreach (var item in items)
        {
            if (item?.Id is { } id && set.Contains(id))
                result.Add(item);
        }

        return result;
    }

    /// <summary>
    /// 有沒有等使用者回應的卡片（問卷、核准、計畫確認）：同
    /// <c>items.Any(i => i.Status == Waiting &amp;&amp; i.Kind is Question or Approval or PlanApproval)</c>
    /// </summary>
    public bool AwaitsUser(List<AgentChatItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        SyncCards(items);
        var awaits = false;
        foreach (var item in cards)
        {
            if (IsAwaiting(item))
            {
                awaits = true;
                break;
            }
        }

        if (Verify && awaits != items.Any(i => i is not null && IsAwaiting(i)))
            throw new InvalidOperationException("項目索引和清單對不上：等使用者回應的卡片");
        return awaits;
    }

    /// <summary>
    /// 有沒有以訊息作答、還在等使用者回答的卡片（Codex 的非同步提問、Antigravity 的計畫確認）：app 重新啟動之後照樣等著的只有這一種，
    /// 其他等待中的卡片在載入時收尾（ItemLoadRules）
    /// </summary>
    public bool AwaitsAnswer(List<AgentChatItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        SyncCards(items);
        foreach (var item in cards)
        {
            if (item.AnswerAsMessage && IsAwaiting(item))
                return true;
        }

        return false;
    }

    /// <summary>等待中的項目數（改以下一則訊息回答的不算）：同 <c>items.Count(i => i.Status == Waiting &amp;&amp; !i.AnswerAsMessage)</c></summary>
    public int WaitingCount(List<AgentChatItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        SyncCards(items);
        var count = 0;
        foreach (var item in cards)
        {
            if (IsWaiting(item))
                count++;
        }

        if (Verify && count != items.Count(i => i is not null && IsWaiting(i)))
            throw new InvalidOperationException("項目索引和清單對不上：等待中的項目數");
        return count;
    }

    private static bool IsAwaiting(AgentChatItem item)
        => item.Status == AgentItemStatus.Waiting && item.Kind is AgentItemKind.Question or AgentItemKind.Approval or AgentItemKind.PlanApproval;

    private static bool IsWaiting(AgentChatItem item) => item.Status == AgentItemStatus.Waiting && !item.AnswerAsMessage;

    /// <summary>
    /// 之後可能變成等待中的項目：卡片（種類建立之後不改；回答被取消時卡片會回到等待中），以及看到的當下就是等待中的。
    /// 其他種類的項目不會在放進清單之後才變成等待中（等待中只在建立卡片時、把卡片改回可作答時設定）
    /// </summary>
    private static bool IsCandidate(AgentChatItem item)
        => item.Kind is AgentItemKind.Question or AgentItemKind.Approval or AgentItemKind.PlanApproval || item.Status == AgentItemStatus.Waiting;

    private static int Scan(List<AgentChatItem> items, string id)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is { } item && string.Equals(item.Id, id, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private void SyncIds(List<AgentChatItem> items)
    {
        if (positions is null || !idCursor.Continues(items))
        {
            // 一次開夠大：八萬項的紀錄剛載入時不必一路長大、重排
            positions = new Dictionary<string, int>(items.Count, StringComparer.Ordinal);
            duplicates = false;
            idCursor = default;
        }

        for (var i = idCursor.Scanned; i < items.Count; i++)
        {
            if (items[i]?.Id is { } id && !positions.TryAdd(id, i))
                duplicates = true;
        }

        idCursor = Cursor.At(items);
    }

    private void SyncCards(List<AgentChatItem> items)
    {
        if (!cardCursor.Continues(items))
        {
            cards.Clear();
            cardCursor = default;
        }

        for (var i = cardCursor.Scanned; i < items.Count; i++)
        {
            if (items[i] is { } item && IsCandidate(item))
                cards.Add(item);
        }

        cardCursor = Cursor.At(items);
    }

    /// <summary>看到清單的哪裡：清單物件、看過幾項、看過的最後一項</summary>
    private readonly record struct Cursor(List<AgentChatItem>? Source, int Scanned, AgentChatItem? Boundary)
    {
        public static Cursor At(List<AgentChatItem> items) => new(items, items.Count, items.Count > 0 ? items[^1] : null);

        /// <summary>還是同一個清單、看過的那一段沒被動過（最後一項還是同一個物件）：可以只看後面新加的</summary>
        public bool Continues(List<AgentChatItem> items)
            => ReferenceEquals(Source, items) && Scanned <= items.Count && (Scanned == 0 || ReferenceEquals(items[Scanned - 1], Boundary));

        /// <summary>看過的那一段裡第 index 項被換成 item：換的是最後一項時邊界跟著換</summary>
        public Cursor Replaced(int index, AgentChatItem item) => index == Scanned - 1 ? this with { Boundary = item } : this;
    }
}
