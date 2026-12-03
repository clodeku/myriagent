namespace MyriagentHub.Media;

/// <summary>
/// 媒體、blob 與上傳的上限（<c>Hub:Media</c>；WP4.7 計畫 D1、D14、D17）：**只有上限參數，沒有任何功能開關**（合併部署就生效）。
/// 啟動（<c>AddHubMedia</c>）與 admin preflight（<c>config.media</c>）都以 <see cref="MediaOptionsRules.Validate"/> 驗證；改了要重啟服務。
/// blob 沒有總量與待處理上傳的配額（2026-12-03 擁有者決定；以前是 200 GB、95% 拒收與待處理合計 4 GB），只有磁碟可用空間的下限 40 GB
/// </summary>
internal sealed class MediaOptions
{
    /// <summary>
    /// blob 與收到一半的暫存檔放在哪個資料夾（<c>{這裡}\blobs</c>、<c>{這裡}\tmp</c>）；沒設定時在資料根（C:）。
    /// 要是本機磁碟的完整路徑（例 <c>E:\MyriagentHub</c>）：系統磁碟不夠大時把上傳的檔放到另一個磁碟
    /// </summary>
    public string? StorageDir { get; set; }

    /// <summary>
    /// blob 所在磁碟區的可用空間低於這個值時新的 blob 一律拒收（507）：磁碟寫滿會拖垮同一台的其他服務。
    /// 不是配額：2026-12-03 擁有者決定 blob 不設總量與待處理上傳的配額，只留這條
    /// </summary>
    public long MinFreeBytes { get; set; } = 40L << 30;

    /// <summary>項目欄位 blob 的上限（D14：渲染器讀一個 blob 約要 6 倍記憶體，GC 硬上限 512 MB）；不能超過型別上限 64 MB</summary>
    public long MaxItemBlobBytes { get; set; } = 4L << 20;

    /// <summary>縮圖 blob 的上限</summary>
    public long MaxThumbBytes { get; set; } = 512L << 10;

    /// <summary>瀏覽器上傳單一檔的上限（2026-12-03 擁有者要求由 512 MB 改成 1 GB）</summary>
    public long MaxUploadBytes { get; set; } = 1L << 30;

    /// <summary>伺服器縮圖快取（<c>cache\thumbs\</c>，LRU）的上限</summary>
    public long ThumbCacheBytes { get; set; } = 2L << 30;

    /// <summary>媒體轉送等來源電腦第一個位元組的秒數，逾時回 504（設計 4.10:1057）</summary>
    public int FirstByteTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// 所有來源電腦合計同時的媒體轉送上限（每台另有 <c>MediaRelayRules.MaxConcurrentPerDevice</c>＝20），滿了和每台的上限一樣排隊（<c>MediaRelay.QueueWait</c>，名額空出來依到達的順序給），等滿了才回 503 <c>busy</c>。
    /// 容量上限，不是限流：瀏覽器讀得慢時一個轉送佔約 2 MB（轉送的管線 1 MB＋Kestrel 給裝置 PUT 連線的輸入緩衝最多 1 MB），
    /// 10 台 × 20 個就超過記憶體保險絲的告警線 400 MB、逼近 GC 的 512 MB 硬上限（WP4.9 步 12 之後的實測）
    /// </summary>
    public int MaxConcurrentRelays { get; set; } = 64;
}
