using MyriagentHub.Hosting;
using Microsoft.Data.Sqlite;

namespace MyriagentHub.Data;

/// <summary>hub.db 定時檢查點的純函式規則</summary>
internal static class HubDbCheckpointRules
{
    /// <summary>SQLite 自動檢查點的門檻是 1000 頁：WAL 檔＝32 位元組檔頭＋每頁（24 位元組框頭＋4096 位元組）</summary>
    public const long DueBytes = 32 + 1000L * (24 + 4096);

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>檢查點等其他連線讓開的上限（等的期間佔著單一寫入者鎖，不能久）</summary>
    public const int BusyTimeoutMs = 1000;

    /// <summary>WAL 檔到了自動檢查點的門檻就該做（做的是 TRUNCATE，做完檔案歸零，所以看檔案大小就夠）</summary>
    public static bool Due(long walBytes, long dueBytes = DueBytes) => walBytes >= dueBytes;
}

/// <summary>一次 <c>PRAGMA wal_checkpoint(TRUNCATE)</c> 的結果</summary>
/// <param name="Busy">有連線擋著，沒有做完（下次再試）</param>
/// <param name="WalPages">做之前 WAL 裡的頁數</param>
/// <param name="Checkpointed">併回主檔的頁數</param>
internal readonly record struct HubCheckpointResult(bool Busy, long WalPages, long Checkpointed);

/// <summary>
/// hub.db 的定時檢查點（2026-12-04）。SQLite 的自動檢查點（WAL 滿 1000 頁）是在「提交的那條連線」上、<c>sqlite3_step</c> 回
/// SQLITE_DONE 時才觸發；會回傳資料列的寫入（EF 的 UPDATE／DELETE 與有自動編號的 INSERT 都帶 <c>RETURNING</c>）是讀完那一列、
/// 重設語句時才提交，那時不觸發，要等這條連線下一個跑完的語句——而連線不用池（<see cref="SqliteSetup"/>），每個操作做完就關，
/// 所以幾乎永遠不會觸發：WAL 從服務啟動一直長到重啟（一台伺服器兩天半 138 MB；-shm 的 nBackfill 一直是 0，
/// 沒有任何連線佔著讀取交易）。這裡每分鐘看一次 WAL 檔，到了門檻就在單一寫入者鎖裡做一次 TRUNCATE；
/// 被讀取的連線擋住就下次再做。整個包住：檢查點的錯誤不能影響伺服器
/// </summary>
internal sealed class HubDbCheckpointService(HubDatabase database, HubWriteLock writeLock, HubPaths paths, TimeProvider time, ILogger<HubDbCheckpointService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HubDbCheckpointRules.Interval, time, stoppingToken);
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "hub.db 的定時檢查點失敗（一分鐘後再試）");
            }
        }
    }

    /// <summary>WAL 到了門檻就做一次檢查點；沒到、服務正在結束（保活連線已關）就不做（回 null）</summary>
    internal async Task<HubCheckpointResult?> SweepAsync(CancellationToken cancellationToken = default)
    {
        var wal = new FileInfo(paths.HubDb + "-wal");
        if (!wal.Exists || !HubDbCheckpointRules.Due(wal.Length) || !database.KeepAliveOpen)
            return null;
        // 在單一寫入者鎖裡做：TRUNCATE 要 SQLite 的寫入鎖，這個程序的寫入都排在這把鎖後面，不會和它搶
        var result = await writeLock.RunAsync(() => Task.Run(() => database.CheckpointNow(HubDbCheckpointRules.BusyTimeoutMs), cancellationToken), cancellationToken);
        if (result.Busy)
            log.LogDebug("hub.db 的定時檢查點被別的連線擋住：WAL {Pages} 頁、併回 {Done} 頁，下次再做", result.WalPages, result.Checkpointed);
        return result;
    }
}
