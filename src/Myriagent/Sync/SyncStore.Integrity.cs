using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Myriagent.Sync;

// 損毀檢查（規則與由來在 StoreIntegrityRules.cs）
internal sealed partial class SyncStore
{
    /// <summary>開啟時整個檢查過了（小的檔、懷疑損毀的檔）</summary>
    public bool CheckedOnOpen { get; internal set; }

    /// <summary>上一次檢查通過的時間（Unix 毫秒；從沒檢查過或只在開啟時檢查的是 null）</summary>
    public long? IntegrityPassedAt() => ParseLong(GetKv(SyncStoreSchema.IntegrityPassedAt));

    /// <summary>背景檢查通過</summary>
    public void MarkIntegrityPassed(long now) => SetKv(SyncStoreSchema.IntegrityPassedAt, now.ToString(CultureInfo.InvariantCulture));

    /// <summary>懷疑損毀：下次開啟時整個檢查，沒通過就照損毀處理</summary>
    public void MarkIntegritySuspected() => SetKv(SyncStoreSchema.IntegritySuspected, "1");

    /// <summary>這個例外是不是 SQLite 說資料庫損毀</summary>
    public static bool IsCorruption(Exception? ex) => ex switch
    {
        null => false,
        SyncStoreException store => store.Failure == SyncStoreFailure.Corrupt,
        SqliteException sqlite => sqlite.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase,
        _ => IsCorruption(ex.InnerException),
    };

    /// <summary>
    /// 以另一條連線（背景執行緒）一張表一張表檢查：每張表各一個短的讀取交易，WAL 的檢查點不會被擋太久。
    /// 回第一個問題，都沒問題回 null。取消時馬上停下、丟 <see cref="OperationCanceledException"/>（引擎停止、解除配對要刪檔時）；
    /// 讀不到（磁碟錯誤、檔案被鎖）照原樣丟 <see cref="SqliteException"/>，不算損毀
    /// </summary>
    internal static string? FindCorruption(string path, CancellationToken cancel)
    {
        try
        {
            return ReadApart(path, cancel, connection =>
            {
                var tables = new List<string>();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                        tables.Add(reader.GetString(0));
                }

                foreach (var table in tables)
                {
                    cancel.ThrowIfCancellationRequested();
                    var result = Scalar(connection, null, $"PRAGMA quick_check('{table.Replace("'", "''", StringComparison.Ordinal)}');");
                    if (!string.Equals(result, "ok", StringComparison.Ordinal))
                        return $"{table}：{result}";
                }

                return null;
            });
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADatabase)
        {
            return $"SQLite {ex.SqliteErrorCode}：{ex.Message}";
        }
    }

    /// <summary>以另一條連線讀（引擎的背景執行緒）：取消時執行到一半的查詢也馬上停下、丟 <see cref="OperationCanceledException"/>，連線一定關掉</summary>
    private static T ReadApart<T>(string path, CancellationToken cancel, Func<SqliteConnection, T> read)
    {
        cancel.ThrowIfCancellationRequested();
        using var connection = new SqliteConnection(ConnectionString(path, SyncStoreOpenMode.Open));
        try
        {
            connection.Open();
            // 查詢執行中途也會問它（約每一千個虛擬機指令；quick_check 是每讀約一千頁）：回非 0 就以 SQLITE_INTERRUPT 停下
            SQLitePCL.raw.sqlite3_progress_handler(connection.Handle!, 1000, _ => cancel.IsCancellationRequested ? 1 : 0, null);
            Execute(connection, null, "PRAGMA busy_timeout=3000;");
            return read(connection);
        }
        catch (SqliteException) when (cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancel);
        }
    }
}
