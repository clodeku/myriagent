using Myriagent.Core;
using Microsoft.Data.Sqlite;

namespace Myriagent.Sync;

// 要把 sync.db 整個（或整張大表）讀過的工作：在專用執行緒以另一條連線做，不擋同步引擎的執行緒（ReadStoreInBackground）。
// 停止引擎時先取消、等它放開檔案：解除配對接著要刪 sync.db。
// - 損毀檢查（規則與由來在 StoreIntegrityRules.cs）：啟動 10 分鐘之後，每週最多一次。沒通過就和開啟時發現損毀一樣停下同步，並記成懷疑（下次開啟時整個檢查）
// - 截斷過的項目（SyncEngine.MediaBlobs.cs 的 RequeueTruncatedForMedia）
internal sealed partial class SyncEngine
{
    /// <summary>停止時最多等背景的讀取多久（取消之後約幾毫秒就停下；磁碟卡住時不能讓停止一直等）</summary>
    private static readonly TimeSpan StoreReadStopTimeout = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource storeReadCancel = new();
    private readonly List<Task> storeReads = [];
    private ITimer? integrityTimer;
    private bool integritySuspected;

    /// <summary>背景檢查的做法（測試換掉）</summary>
    internal Func<string, CancellationToken, string?> FindStoreCorruption { get; set; } = SyncStore.FindCorruption;

    /// <summary>引擎執行緒：開好 sync.db 之後，需要時排背景檢查</summary>
    private void ScheduleIntegrityCheck()
    {
        if (store is null || !StoreIntegrityRules.BackgroundDue(store.CheckedOnOpen, store.IntegrityPassedAt(), NowMs()))
            return;
        integrityTimer = CreateTimer(StoreIntegrityRules.BackgroundDelay, StartIntegrityCheck);
    }

    /// <summary>
    /// 引擎執行緒：在專用執行緒讀 sync.db（<paramref name="read"/> 自己開連線、看取消），做完回引擎執行緒叫 <paramref name="done"/>（結果、錯誤、花了多久）。
    /// 引擎停止了就不叫
    /// </summary>
    private void ReadStoreInBackground<T>(string name, Func<string, CancellationToken, T> read, Action<T?, Exception?, TimeSpan> done)
    {
        var path = store!.Path;
        var cancel = storeReadCancel.Token;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storeReads.RemoveAll(t => t.IsCompleted);
        storeReads.Add(released.Task);
        var started = time.GetTimestamp();
        new Thread(() =>
        {
            T? result = default;
            Exception? error = null;
            try
            {
                result = read(path, cancel);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            released.TrySetResult();
            thread.Post(() =>
            {
                if (stopping || store is null || error is OperationCanceledException)
                    return;
                if (error is not null)
                    NoteStoreCorruption(error);
                done(result, error, time.GetElapsedTime(started));
            });
        })
        { IsBackground = true, Name = name }.Start();
    }

    private void StartIntegrityCheck()
    {
        CancelTimer(ref integrityTimer);
        if (!stopping && store is not null && state != SyncEngineState.Stopped)
            ReadStoreInBackground<string?>("MyriagentSyncCheck", FindStoreCorruption, OnIntegrityChecked);
    }

    private void OnIntegrityChecked(string? problem, Exception? error, TimeSpan took)
    {
        if (error is not null)
        {
            // 讀不到不算損毀；沒有記成通過，下次啟動之後再試
            Log.Warn($"檢查同步資料庫時讀不到（下次啟動之後再檢查）：{error.Message}");
            return;
        }

        if (problem is null)
        {
            try
            {
                store!.MarkIntegrityPassed(NowMs());
            }
            catch (SqliteException ex)
            {
                Log.Info($"同步資料庫檢查通過，但沒有記下來（SQLite {ex.SqliteErrorCode}）：下次啟動之後再檢查一次");
                return;
            }

            Log.Info($"同步資料庫檢查通過（花了 {took.TotalSeconds:0.#} 秒）");
            return;
        }

        Log.Warn($"同步資料庫損毀（{problem}）");
        NoteStoreCorruption(null);
        Stop(SyncStopReason.StoreCorrupt);
    }

    /// <summary>引擎執行緒：用的時候 SQLite 報了損毀（<paramref name="error"/> 是 null＝檢查出來的）。記成懷疑，下次開啟時整個檢查</summary>
    private void NoteStoreCorruption(Exception? error)
    {
        if (integritySuspected || store is null || (error is not null && !SyncStore.IsCorruption(error)))
            return;
        integritySuspected = true;
        try
        {
            store.MarkIntegritySuspected();
        }
        catch (SqliteException ex)
        {
            Log.Warn($"同步資料庫可能損毀，但沒有記下來（SQLite {ex.SqliteErrorCode}）");
        }
    }

    /// <summary>停止時（CancelTimers）：不再開始檢查，進行中的讀取停下來</summary>
    private void CancelStoreReads()
    {
        CancelTimer(ref integrityTimer);
        storeReadCancel.Cancel();
    }

    /// <summary>關 sync.db 之前：等進行中的讀取放開檔案</summary>
    private void WaitStoreReadsStopped()
    {
        if (!Task.WaitAll([.. storeReads], StoreReadStopTimeout))
            Log.Warn("背景讀同步資料庫的工作沒有馬上停下，不等了");
    }
}
