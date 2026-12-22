using System.Collections.Concurrent;
using Myriagent.Hub;
using MyriagentHub.Rendering;
using MyriagentHub.Sync;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MyriagentHub.Realtime;

/// <summary>
/// 瀏覽器版側欄的對話搜尋（標題與內容；web-protocol 的 <c>searchConversations</c>／<c>conversationSearch</c>，規則同桌面的
/// <see cref="ConversationSearchRules"/>）。範圍是瀏覽器的對話清單（<see cref="ConversationReader.List"/>：沒刪除的、最多
/// <see cref="ConversationViewRules.MaxListItems"/> 個）；內容是各對話沒移除的使用者訊息、代理回覆與計畫確認的原文
/// （<see cref="HubItemRenderer.TryReadSearchText"/>：blob 換回、第二道 DLP，讀不到的不算），快取在記憶體。
/// <para>
/// 快取跟著對話的 <c>last_seq</c>（項目新增、修改、移除都會讓它變大）：變了的對話**只讀變了的那幾筆項目**（<c>last_seq</c> 比上次大的），
/// 再以搜得到的項目的筆數與 <c>last_seq</c> 總和核對（<see cref="ConversationReader.SearchItemsSession.Fingerprint"/>），對不上（有項目被移除、
/// 內容整批清掉、重建過）才整個對話重讀。2026-12-05 以前是 <c>last_seq</c> 一變就整個對話重讀、重新解碼：執行中的對話每次搜尋都要來一次
/// （幾千則訊息的對話一次約 250 ms），搜尋中清單有變時網頁每 1.5 秒重搜一次。
/// 伺服器啟動後先在背景把每個對話讀好（<see cref="BrowserConversationSearchWarmup"/>），第一次搜尋不必等（全部讀一遍約 2～4 秒）。
/// </para>
/// <para>
/// hub 的指令處理只登記（O(1)，同 D38）：比對在執行緒集區，全部的搜尋共用一個閘門依序執行（同時讀 sync.db 的只有一個）；
/// 同一條連線的新搜尋取消上一個（被取消的不回）。結果以 <c>conversationSearch</c> 只回給發起的連線（已送過 init 才入列，合併鍵讓排著的只留最新的）。
/// 只讀：不寫資料庫、不稽核；記錄只寫例外，不寫查詢與內容
/// </para>
/// </summary>
internal sealed class BrowserConversationSearch(BrowserGateway gateway, ConversationReader reader, IBlobStore blobs, ILogger<BrowserConversationSearch> log)
    : IDisposable
{
    /// <summary>回覆的 type（也是送出佇列的合併鍵）</summary>
    public const string ResultType = "conversationSearch";

    /// <summary>requestId 最多幾個字（網頁送 <c>cs</c>＋流水號）</summary>
    public const int MaxRequestIdLength = 64;

    /// <summary>一個唯讀交易最多讀幾個對話（讀取交易要短：全部對話一次讀完會讓 WAL 在那幾秒裡收不回去）</summary>
    internal const int ConversationsPerTransaction = 32;

    /// <summary>有讀不到內文的項目（blob 還沒到、被 DLP 擋下）的對話，隔多久整個重讀一次（blob 可能後來才到；只在這個對話有變時才重讀）</summary>
    internal static readonly TimeSpan UnreadableRetry = TimeSpan.FromMinutes(10);

    /// <summary>快取裡的一筆項目：<paramref name="Text"/> 是 null＝讀不到或沒有內文（照樣記著，筆數與總和才對得上）</summary>
    private readonly record struct CachedItem(long Seq, long Ord, string? Text);

    /// <summary>一個對話的快取。只在閘門裡改（搜尋一次一個）</summary>
    private sealed class Cached
    {
        /// <summary>上次核對時對話的 <c>last_seq</c></summary>
        public long Stamp;

        /// <summary>搜得到的項目（id → 版本、順序、內文）</summary>
        public readonly Dictionary<string, CachedItem> Items = new(StringComparer.Ordinal);

        /// <summary><see cref="Items"/> 的 <c>last_seq</c> 總和與最大值</summary>
        public long SeqSum;

        public long MaxSeq;

        /// <summary>有內文的項目依 ord 排好的原文（比對用）</summary>
        public string[] Texts = [];

        /// <summary><see cref="Items"/> 換過、<see cref="Texts"/> 還沒跟上（中途讀取失敗的話，下次沒有新的項目也要重排）</summary>
        public bool Dirty;

        /// <summary>有幾筆讀不到內文（不含本來就是空的）</summary>
        public int Unreadable;

        /// <summary>上次整個重讀的時間（<see cref="Environment.TickCount64"/>）</summary>
        public long LoadedAt;
    }

    private readonly ConcurrentDictionary<string, Cached> cache = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, CancellationTokenSource> runs = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim gate = new(1, 1);

    private int conversationReads;

    private int itemReads;

    private int disposed;

    /// <summary>測試用：整個重讀過幾次對話（快取沒有、或核對不上的）</summary>
    internal int ConversationReads => Volatile.Read(ref conversationReads);

    /// <summary>測試用：解碼過幾筆項目（整個重讀的每一筆＋只讀變了的那幾筆）</summary>
    internal int ItemReads => Volatile.Read(ref itemReads);

    /// <summary>測試用：快取裡有幾個對話</summary>
    internal int CachedCount => cache.Count;

    /// <summary>測試用：最近一次搜尋的工作（等它結束）</summary>
    internal Task LastRun { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// 開始一次搜尋（hub 的指令處理；同一條連線的上一次取消）。沒有關鍵字時立刻回空的結果
    /// </summary>
    public void Start(BrowserConnection connection, string requestId, string query)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(requestId);
        ArgumentNullException.ThrowIfNull(query);
        if (runs.TryRemove(connection.ConnectionId, out var previous))
            Cancel(previous);
        var terms = ConversationSearchRules.Terms(query);
        if (terms.Count == 0)
        {
            gateway.SendAfterInit(connection, Message(requestId, query, []));
            return;
        }
        var cts = new CancellationTokenSource();
        runs[connection.ConnectionId] = cts;
        LastRun = Task.Run(() => RunAsync(connection, requestId, query, terms, cts));
    }

    private async Task RunAsync(BrowserConnection connection, string requestId, string query, IReadOnlyList<string> terms, CancellationTokenSource cts)
    {
        List<(string ConversationId, string? Snippet)> hits;
        try
        {
            await gate.WaitAsync(cts.Token);
            try
            {
                hits = Search(terms, cts.Token);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // 不該發生（讀不到的項目只是不算）：記下來、回空的結果，網頁不會一直停在「搜尋內容中」
            log.LogError(ex, "瀏覽器的對話搜尋失敗（連線 {Connection}）", connection.ConnectionId);
            hits = [];
        }
        finally
        {
            runs.TryRemove(new KeyValuePair<string, CancellationTokenSource>(connection.ConnectionId, cts));
            cts.Dispose();
        }
        // 已被同一條連線的新搜尋取代（取消晚於比對完成）
        if (cts.IsCancellationRequested || Volatile.Read(ref disposed) != 0)
            return;
        // 協作人只找得到分享給他的對話（多人協作）
        if (connection.IsCollaborator)
            hits = hits.Where(h => gateway.CanSeeConversation(connection, h.ConversationId)).ToList();
        gateway.SendAfterInit(connection, Message(requestId, query, hits));
    }

    /// <summary>
    /// 先把清單裡每個對話的內容讀進快取（伺服器啟動後在背景做一次）：和搜尋共用閘門，有人正在搜就排在後面；之後的搜尋只讀變了的項目
    /// </summary>
    public async Task WarmAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            Refresh(reader.List().Rows, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>清單裡的每個對話：快取的內容（last_seq 變了先補上變了的項目）＋標題，照清單的順序比對</summary>
    internal List<(string ConversationId, string? Snippet)> Search(IReadOnlyList<string> terms, CancellationToken cancellationToken)
    {
        var rows = reader.List().Rows;
        Refresh(rows, cancellationToken);
        var hits = new List<(string, string?)>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var texts = cache.TryGetValue(row.ConversationId, out var cached) ? cached.Texts : [];
            if (ConversationSearchRules.Match(row.Title, texts, terms) is { } match)
                hits.Add((row.ConversationId, match.Snippet));
        }
        return hits;
    }

    /// <summary>讓快取跟上清單：last_seq 變了（或還沒讀過）的對話補上變了的項目，不在清單的對話丟掉。只在閘門裡呼叫</summary>
    private void Refresh(IReadOnlyList<ConversationListRow> rows, CancellationToken cancellationToken)
    {
        var stale = rows.Where(r => !cache.TryGetValue(r.ConversationId, out var c) || c.Stamp != r.LastSeq).ToList();
        for (var start = 0; start < stale.Count; start += ConversationsPerTransaction)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = stale.GetRange(start, Math.Min(ConversationsPerTransaction, stale.Count - start));
            reader.ReadSearch(session =>
            {
                foreach (var row in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Refresh(session, row);
                }
            });
        }

        var listed = new HashSet<string>(rows.Select(r => r.ConversationId), StringComparer.Ordinal);
        foreach (var id in cache.Keys)
        {
            if (!listed.Contains(id))
                cache.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// 一個對話跟上資料庫：有快取就只讀 <c>last_seq</c> 比上次大的項目，再核對筆數與總和；沒有快取、核對不上、
    /// 或有讀不到的項目而且隔了 <see cref="UnreadableRetry"/> 就整個重讀。戳記是讀清單時的 last_seq：項目在兩次讀之間又變了，
    /// 下次 last_seq 比它大，會再補一次
    /// </summary>
    private void Refresh(ConversationReader.SearchItemsSession session, ConversationListRow row)
    {
        var id = row.ConversationId;
        var retry = false;
        if (cache.TryGetValue(id, out var entry))
        {
            retry = entry.Unreadable > 0 && Environment.TickCount64 - entry.LoadedAt >= (long)UnreadableRetry.TotalMilliseconds;
            if (!retry)
            {
                var changed = session.Items(id, Math.Max(entry.Stamp, entry.MaxSeq));
                foreach (var item in changed)
                    Put(entry, item);
                var (count, sum) = session.Fingerprint(id);
                if (count == entry.Items.Count && sum == entry.SeqSum)
                {
                    if (entry.Dirty)
                        Rebuild(entry);
                    entry.Stamp = row.LastSeq;
                    return;
                }
            }
        }

        // 整個重讀（第一次、有項目被移除、內容被清掉或重建過、重試讀不到的）
        Interlocked.Increment(ref conversationReads);
        var fresh = new Cached { Stamp = row.LastSeq, LoadedAt = Environment.TickCount64 };
        foreach (var item in session.Items(id))
            Put(fresh, item);
        Rebuild(fresh);
        cache[id] = fresh;
    }

    /// <summary>一筆項目放進快取（同一個 id 的舊版本換掉）</summary>
    private void Put(Cached entry, ConversationReader.SearchItemRow item)
    {
        Interlocked.Increment(ref itemReads);
        if (entry.Items.TryGetValue(item.ItemId, out var old))
        {
            entry.SeqSum -= old.Seq;
            if (old.Text is null)
                entry.Unreadable = Math.Max(0, entry.Unreadable - 1);
        }
        // 讀不到的（blob 還沒到、被 DLP 擋下、內容壞了）記 null、之後重試；讀得到但沒有內文、種類對不上的記成空字串（不必重試）
        var value = HubItemRenderer.TryReadSearchText(blobs, item.Enc, item.Body, out var text) switch
        {
            ItemTextOutcome.Ok => text,
            ItemTextOutcome.Unreadable => null,
            _ => string.Empty,
        };
        entry.Items[item.ItemId] = new CachedItem(item.LastSeq, item.Ord, value);
        if (value is null)
            entry.Unreadable++;
        entry.SeqSum += item.LastSeq;
        entry.MaxSeq = Math.Max(entry.MaxSeq, item.LastSeq);
        entry.Dirty = true;
    }

    /// <summary>有內文的項目依 ord（同 ord 依 id）排成比對用的陣列</summary>
    private static void Rebuild(Cached entry)
    {
        entry.Texts = entry.Items
            .Where(p => !string.IsNullOrEmpty(p.Value.Text))
            .OrderBy(p => p.Value.Ord).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => p.Value.Text!)
            .ToArray();
        entry.Dirty = false;
    }

    /// <summary><c>{type:"conversationSearch", requestId, query, hits:[{conversationId, snippet}]}</c>（web-protocol 第一節；片段是純文字，網頁以文字節點顯示）</summary>
    internal static ClientOutboxMessage Message(string requestId, string query, IReadOnlyList<(string ConversationId, string? Snippet)> hits) =>
        new(ResultType, new JObject
        {
            ["type"] = ResultType,
            ["requestId"] = requestId,
            ["query"] = query,
            ["hits"] = new JArray(hits.Select(h => new JObject { ["conversationId"] = h.ConversationId, ["snippet"] = h.Snippet })),
        }.ToString(Formatting.None), Key: ResultType);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        foreach (var cts in runs.Values)
            Cancel(cts);
    }

    /// <summary>取消；那次搜尋剛好結束、已經釋放時不理（它在釋放前會先自己從 runs 拿掉，但兩邊可能同時）</summary>
    private static void Cancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// 伺服器啟動後過 <see cref="Delay"/> 在背景把對話搜尋的快取讀好（<see cref="BrowserConversationSearch.WarmAsync"/>）：每次部署重啟之後
/// 第一次搜尋不必等全部的對話讀完（正式機約四百個對話、九萬多筆項目）。只讀、做一次；讀不了只記警告，之後的搜尋照常自己讀
/// </summary>
internal sealed class BrowserConversationSearchWarmup(BrowserConversationSearch search, ILogger<BrowserConversationSearchWarmup> log) : BackgroundService
{
    /// <summary>啟動後多久才開始（讓開部署的健康閘門與各電腦重新連上的那一陣）</summary>
    internal static readonly TimeSpan Delay = TimeSpan.FromSeconds(45);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Delay, stoppingToken);
            await Task.Run(() => search.WarmAsync(stoppingToken), stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "對話搜尋的快取沒能預先讀好（之後的搜尋會自己讀）");
        }
    }
}
