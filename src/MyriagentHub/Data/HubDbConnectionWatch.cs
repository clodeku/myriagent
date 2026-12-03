using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using MyriagentHub.Hosting;

namespace MyriagentHub.Data;

/// <summary>開太久的 hub.db 連線（<see cref="HubDbConnectionWatchRules.Stale"/>）</summary>
/// <param name="OpenMs">已經開了多久</param>
/// <param name="Opener">開啟當時的呼叫堆疊（只有方法名稱）</param>
internal sealed record StaleHubConnection(long OpenMs, string Opener);

/// <summary>hub.db 連線監看的純函式規則</summary>
internal static class HubDbConnectionWatchRules
{
    /// <summary>EF 的連線每個操作開關一次，正常不到一秒；開著超過這麼久就是有人沒放開（讀取器、交易或卡住的等待）</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    /// <summary>hub.db 的 WAL 平常不到 4 MB（滿 1000 頁 <see cref="HubDbCheckpointService"/> 就做檢查點）；超過這麼大就是檢查點做不了</summary>
    public const long WalWarnBytes = 64L * 1024 * 1024;

    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    public static bool Stale(long openedAtMs, long nowMs, TimeSpan after) => nowMs - openedAtMs >= (long)after.TotalMilliseconds;

    /// <summary>WAL 的告警：超過門檻而且還沒告警過才告警；回到門檻以下就重新算（回傳新的「已告警」）</summary>
    public static (bool Warn, bool Warned) WalStep(long walBytes, bool warned, long warnBytes = WalWarnBytes)
        => walBytes >= warnBytes ? (!warned, true) : (false, false);

    /// <summary>堆疊只留看得出是誰的那幾層：拿掉 EF、Sqlite 與執行階段自己的，最多 <paramref name="max"/> 層</summary>
    public static string Describe(IEnumerable<string> frames, int max = 12)
    {
        var kept = frames
            .Where(f => !string.IsNullOrWhiteSpace(f)
                        && !f.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal)
                        && !f.StartsWith("Microsoft.Data.Sqlite.", StringComparison.Ordinal)
                        && !f.StartsWith("System.", StringComparison.Ordinal)
                        && !f.StartsWith("MyriagentHub.Data.SqlitePragmaInterceptor", StringComparison.Ordinal)
                        && !f.StartsWith("MyriagentHub.Data.HubDbConnectionWatch", StringComparison.Ordinal))
            .Take(max)
            .ToList();
        return kept.Count == 0 ? "（堆疊裡沒有伺服器自己的方法）" : string.Join(" ← ", kept);
    }
}

/// <summary>
/// 記下 EF 開著的 hub.db 連線是誰開的、開了多久（2026-11-30：一台伺服器的 hub.db 檢查點完全做不了，WAL 兩天半長到 138 MB，
/// 當時以為有一條連線佔著讀取交易不放；12-04 查到真正的原因是自動檢查點根本沒被觸發，見 <see cref="HubDbCheckpointService"/>。
/// 這個監看留著：真的有連線佔著時定時的檢查點也做不完）。<see cref="SqlitePragmaInterceptor"/> 在開、關時通知；
/// <see cref="HubDbConnectionWatchService"/> 每分鐘看一次，開太久的記一則警告（每條一次，帶開啟當時的堆疊），WAL 太大也記一則。
/// 只記錄、不關別人的連線。以弱參照記（<see cref="ConditionalWeakTable{TKey,TValue}"/>）：連線被回收就自己消失
/// </summary>
internal sealed class HubDbConnectionWatch(TimeProvider time)
{
    private sealed class Entry
    {
        public long OpenedAtMs;
        public StackTrace? Stack;
        public bool Open;
        public bool Warned;
    }

    private readonly ConditionalWeakTable<DbConnection, Entry> entries = new();

    public void Opened(DbConnection connection)
    {
        var entry = entries.GetOrCreateValue(connection);
        // 同一個連線物件會被 EF 重複開關：每次開都重新算
        var stack = new StackTrace(1, fNeedFileInfo: false);
        lock (entry)
        {
            entry.OpenedAtMs = time.GetUtcNow().ToUnixTimeMilliseconds();
            entry.Stack = stack;
            entry.Open = true;
            entry.Warned = false;
        }
    }

    public void Closed(DbConnection connection)
    {
        if (!entries.TryGetValue(connection, out var entry))
            return;
        lock (entry)
        {
            entry.Open = false;
            entry.Stack = null;
        }
    }

    /// <summary>現在還開著的連線數（測試與 WAL 的警告用）</summary>
    public int OpenCount => Snapshot().Count(e => e.Open);

    /// <summary>開了超過 <paramref name="after"/>、還沒回報過的連線（回報過的不再回；關掉再開重新算）</summary>
    public IReadOnlyList<StaleHubConnection> TakeStale(TimeSpan after)
    {
        long now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var stale = new List<StaleHubConnection>();
        foreach (var (connection, entry) in entries.ToList())
        {
            lock (entry)
            {
                if (!entry.Open || entry.Warned)
                    continue;
                // 沒收到關閉的通知（連線直接被釋放）：以連線自己的狀態為準
                if (connection.State != ConnectionState.Open)
                {
                    entry.Open = false;
                    entry.Stack = null;
                    continue;
                }
                if (!HubDbConnectionWatchRules.Stale(entry.OpenedAtMs, now, after))
                    continue;
                entry.Warned = true;
                var frames = entry.Stack?.GetFrames().Select(f => f.GetMethod() is { } m ? $"{m.DeclaringType?.FullName}.{m.Name}" : string.Empty)
                             ?? Enumerable.Empty<string>();
                stale.Add(new StaleHubConnection(now - entry.OpenedAtMs, HubDbConnectionWatchRules.Describe(frames)));
            }
        }
        return stale;
    }

    private List<(bool Open, long OpenedAtMs)> Snapshot()
    {
        var list = new List<(bool, long)>();
        foreach (var (_, entry) in entries.ToList())
        {
            lock (entry)
                list.Add((entry.Open, entry.OpenedAtMs));
        }
        return list;
    }
}

/// <summary>每分鐘看一次 hub.db 開太久的連線與 WAL 的大小（只記警告；整個包住，監看的錯誤不能影響伺服器）</summary>
internal sealed class HubDbConnectionWatchService(HubDbConnectionWatch watch, HubPaths paths, TimeProvider time, ILogger<HubDbConnectionWatchService> log)
    : BackgroundService
{
    private bool walWarned;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HubDbConnectionWatchRules.SweepInterval, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                Sweep();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug(ex, "hub.db 連線監看失敗");
            }
        }
    }

    internal void Sweep()
    {
        foreach (var stale in watch.TakeStale(HubDbConnectionWatchRules.StaleAfter))
        {
            log.LogWarning("hub.db 有連線開了 {Minutes} 分鐘沒有關（佔著讀取交易的話 WAL 的檢查點做不了）：{Opener}",
                stale.OpenMs / 60_000, stale.Opener);
        }
        var wal = new FileInfo(paths.HubDb + "-wal");
        long bytes = wal.Exists ? wal.Length : 0;
        var (warn, warned) = HubDbConnectionWatchRules.WalStep(bytes, walWarned);
        walWarned = warned;
        if (warn)
        {
            log.LogWarning("hub.db 的 WAL 已經 {Mb} MB（平常不到 4 MB）：定時的檢查點一直做不完，多半有連線佔著讀取交易；EF 開著的連線 {Open} 條",
                bytes / (1024 * 1024), watch.OpenCount);
        }
    }
}
