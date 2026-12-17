namespace Myriagent.Hub;

/// <summary>判斷一個對話現在能不能把紀錄從記憶體放掉的事實（中樞在 UI 執行緒收集，<see cref="ItemsUnloadRules.Blocker"/> 判斷）</summary>
/// <param name="Loaded">紀錄已經載入記憶體</param>
/// <param name="Special">草稿、其他電腦的對話（複本）、臨時對話：不放（草稿沒有檔、複本的項目在同步資料庫、臨時對話關掉就刪）</param>
/// <param name="Visible">顯示在某個視窗的畫面上</param>
/// <param name="UnknownView">開著它的視窗裡有沒回報過自己顯示哪些對話的（不知道看不看得到，當成看得到）</param>
/// <param name="Running">這一輪還在執行</param>
/// <param name="LiveProcess">CLI 程序還開著（事件隨時會來）</param>
/// <param name="BackgroundWork">還有背景工作（含換帳戶時留守的程序）</param>
/// <param name="Programs">對話另開的背景程式還在跑</param>
/// <param name="AwaitingUser">有等使用者回應的卡片</param>
/// <param name="Queued">佇列裡有排隊的訊息或待送的附件</param>
/// <param name="Unsaved">項目改過、還沒存檔</param>
/// <param name="SaveCache">增量存檔的快取還在（最近 10 分鐘內存過；停下的對話由維護丟掉，尾段檔先併回主檔）</param>
/// <param name="Writing">背景存檔器還有這個對話排著或正在寫的</param>
/// <param name="Loading">開分頁時的背景讀還在讀</param>
/// <param name="TurnState">一輪中的對照表、插入中、匯入附件中這類還握著項目的狀態沒清掉</param>
/// <param name="RestartInFlight">CLI 換版、app 更新的重開或接回還在進行</param>
/// <param name="FlushPending">還有沒送給畫面的項目更新</param>
/// <param name="LastTouched">最後一次顯示在畫面上、執行中或載入紀錄的時間</param>
/// <param name="LastActivity">對話最後一次有動靜（送出、會話事件）的時間</param>
internal readonly record struct ItemsUnloadFacts(
    bool Loaded,
    bool Special,
    bool Visible,
    bool UnknownView,
    bool Running,
    bool LiveProcess,
    bool BackgroundWork,
    bool Programs,
    bool AwaitingUser,
    bool Queued,
    bool Unsaved,
    bool SaveCache,
    bool Writing,
    bool Loading,
    bool TurnState,
    bool RestartInFlight,
    bool FlushPending,
    DateTime LastTouched,
    DateTime LastActivity);

/// <summary>
/// 閒置對話的紀錄從記憶體放掉（2026-12-17：開著上百個分頁、每個都讀過時，光是紀錄就佔好幾 GB；
/// 以前紀錄載入之後一直留到 app 結束）。只放沒人看、停下夠久、沒有任何還在進行的事、磁碟上的檔已經是最新的對話；要用時照原本的方式再讀
/// （開分頁、送出、遠端指令都會先載入），顯示出來時先在背景讀回來。拿不準的一律不放：放錯的代價是之後在 UI 執行緒同步讀一次大檔
/// </summary>
internal static class ItemsUnloadRules
{
    /// <summary>沒人看、沒有動靜這麼久才放（比增量存檔快取的 10 分鐘長：快取丟掉之後磁碟上只剩一個完整的 items.json）</summary>
    public static readonly TimeSpan Idle = TimeSpan.FromMinutes(30);

    /// <summary>items.json 小於這個大小的不放（讀回來不到幾十毫秒、放了也省不了多少，不值得之後同步讀一次）</summary>
    public const long MinBytes = 1L << 20;

    /// <summary>不能放的原因（短代碼，給記錄與測試）；null＝可以放（另外要看檔案夠不夠大，<see cref="WorthUnloading"/>）</summary>
    public static string? Blocker(in ItemsUnloadFacts f, DateTime now, TimeSpan idle)
    {
        if (!f.Loaded)
            return "notLoaded";
        if (f.Special)
            return "special";
        if (f.Visible)
            return "visible";
        if (f.UnknownView)
            return "unknownView";
        if (f.Running)
            return "running";
        if (f.LiveProcess)
            return "process";
        if (f.BackgroundWork)
            return "background";
        if (f.Programs)
            return "programs";
        if (f.AwaitingUser)
            return "waiting";
        if (f.Queued)
            return "queue";
        if (f.Unsaved)
            return "unsaved";
        if (f.SaveCache)
            return "saveCache";
        if (f.Writing)
            return "writing";
        if (f.Loading)
            return "loading";
        if (f.TurnState)
            return "turn";
        if (f.RestartInFlight)
            return "restart";
        if (f.FlushPending)
            return "flush";
        var last = f.LastTouched > f.LastActivity ? f.LastTouched : f.LastActivity;
        // 時鐘被往回調（last 在未來）也算最近才動過
        if (now - last < idle)
            return "recent";
        return null;
    }

    /// <summary>檔案夠大才放（大小讀不到時不放）</summary>
    public static bool WorthUnloading(long? itemsBytes, long minBytes) => itemsBytes is { } bytes && bytes >= minBytes;

    /// <summary>
    /// 重新載入時沿用放掉之前的建立順序（<c>AgentChatItem.Seq</c>）：網頁靠它分辨新項目與還沒載入的較早項目，開著的分頁還是放掉之前那一份。
    /// 讀回來的筆數對得上而且檔案讀得好好的才沿用；對不上（不該發生：放掉之後只有這個 app 寫這個檔）回 null＝照載入的規則重新編號
    /// </summary>
    public static long[]? ReusableSeqs(long[]? saved, int loadedCount, bool readOk)
        => saved is { } seqs && readOk && seqs.Length == loadedCount ? seqs : null;
}
