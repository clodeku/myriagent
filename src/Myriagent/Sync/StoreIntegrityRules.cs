namespace Myriagent.Sync;

/// <summary>
/// 什麼時候檢查 sync.db 有沒有損毀（<c>PRAGMA quick_check</c>）。以前每次啟動、連線之前都整個檔檢查一次：它要把每一頁都讀過，檔案長到
/// 一兩 GB 之後，剛開機、檔案不在系統快取裡時可能要一兩分鐘——這段時間這台顯示離線，其他電腦的對話一直「載入中」，換版重開也一樣。
/// 現在開啟時只檢查小的檔與懷疑損毀的檔；大的檔照常用，啟動一陣子之後在背景以另一條連線一張表一張表檢查，每週最多一次（SyncEngine.Integrity.cs）。
/// WAL＋synchronous=FULL 之下當掉、斷電不會弄壞資料庫，壞掉的多半是磁碟，用到那一頁時 SQLite 自己會報錯（記成懷疑，下次開啟就整個檢查）。純函式
/// </summary>
internal static class StoreIntegrityRules
{
    /// <summary>檔案在這個大小以內時開啟就檢查（冷的也不到一秒）</summary>
    public const long CheckOnOpenBytes = 64L << 20;

    /// <summary>啟動之後多久才做背景檢查（剛開機、剛換版時磁碟正忙）</summary>
    public static readonly TimeSpan BackgroundDelay = TimeSpan.FromMinutes(10);

    /// <summary>距上一次檢查通過多久才再檢查</summary>
    public static readonly TimeSpan BackgroundInterval = TimeSpan.FromDays(7);

    /// <summary>開啟時要不要整個檢查</summary>
    /// <param name="suspected">之前用的時候 SQLite 報過損毀，或背景檢查沒有通過</param>
    public static bool CheckOnOpen(long fileBytes, bool suspected) => suspected || fileBytes <= CheckOnOpenBytes;

    /// <summary>要不要排背景檢查：開啟時沒有檢查，而且從沒檢查過、已經滿一週，或記的時間在未來（時鐘調過）</summary>
    public static bool BackgroundDue(bool checkedOnOpen, long? lastPassedAt, long now)
        => !checkedOnOpen && (lastPassedAt is not { } at || at > now || now - at >= (long)BackgroundInterval.TotalMilliseconds);
}
