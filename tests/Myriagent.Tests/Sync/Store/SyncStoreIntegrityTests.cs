using System.Diagnostics;
using System.Runtime.InteropServices;
using Myriagent.Security;
using Myriagent.Sync;
using Myriagent.Tests.Sync.Rules;
using Myriagent.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Xunit.Abstractions;

namespace Myriagent.Tests.Sync.Store;

/// <summary>大的 sync.db 開啟時不整個檢查（StoreIntegrityRules）：開得快、照樣找得到損毀、取消得了</summary>
public sealed class SyncStoreIntegrityTests(ITestOutputHelper output) : IDisposable
{
    private readonly TempDirectory temp = new("syncintegrity");
    private readonly TestDevice self = TestDevice.Create("OFFICE-PC");

    private string DbPath => temp.Combine("sync", "sync.db");

    public void Dispose() => temp.Dispose();

    private SyncStore Reopen() => SyncStore.Open(DbPath, self.DeviceId);

    private void Raw(string sql)
    {
        using var connection = new SqliteConnection(SyncStore.ConnectionString(DbPath, SyncStoreOpenMode.Open));
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>比 CheckOnOpenBytes 大的檔（多一張大的表；舊版與新版都不認得它，不影響使用）</summary>
    private void CreateLarge()
    {
        using (SyncStore.Create(DbPath, self.DeviceId, 1791500000000, new ServerInstance("srv-instance-1", 0), new TrustBundle(3, [self.Entry()])))
        {
        }

        Raw($"CREATE TABLE pad(id INTEGER PRIMARY KEY, body BLOB); INSERT INTO pad(body) VALUES (zeroblob({StoreIntegrityRules.CheckOnOpenBytes}));");
        new FileInfo(DbPath).Length.Should().BeGreaterThan(StoreIntegrityRules.CheckOnOpenBytes);
    }

    /// <summary>把檔案中間一頁寫壞（大的表的溢位頁：頁頭的下一頁編號指到不存在的頁）</summary>
    private void Damage()
    {
        using var file = new FileStream(DbPath, FileMode.Open, FileAccess.ReadWrite);
        file.Position = file.Length / 2 / 4096 * 4096;
        file.Write([0x7F, 0xFF, 0xFF, 0xFF]);
    }

    [Fact]
    public void 小的檔_開啟時照樣整個檢查()
    {
        using (SyncStore.Create(DbPath, self.DeviceId, 1791500000000, new ServerInstance("srv-instance-1", 0), new TrustBundle(3, [self.Entry()])))
        {
        }

        using var store = Reopen();

        store.CheckedOnOpen.Should().BeTrue();
    }

    [Fact]
    public void 大的檔_開啟時不檢查_背景檢查沒有問題_記得通過的時間()
    {
        CreateLarge();
        using var store = Reopen();

        store.CheckedOnOpen.Should().BeFalse();
        store.IntegrityPassedAt().Should().BeNull();
        SyncStore.FindCorruption(DbPath, CancellationToken.None).Should().BeNull("引擎的連線開著也檢查得了");
        store.MarkIntegrityPassed(123);
        store.IntegrityPassedAt().Should().Be(123);
    }

    [Fact]
    public void 大的檔壞掉_背景檢查找得到_記成懷疑之後開啟時擋下()
    {
        CreateLarge();
        Damage();
        using (var store = Reopen())
        {
            SyncStore.FindCorruption(DbPath, CancellationToken.None).Should().StartWith("pad：");
            store.MarkIntegritySuspected();
        }

        FluentActions.Invoking(Reopen).Should().Throw<SyncStoreException>().Which.Failure.Should().Be(SyncStoreFailure.Corrupt);
        FluentActions.Invoking(Reopen).Should().Throw<SyncStoreException>("每次開啟都照樣擋下").Which.Failure.Should().Be(SyncStoreFailure.Corrupt);
    }

    [Fact]
    public void 懷疑損毀但檢查通過_不再懷疑()
    {
        CreateLarge();
        using (var store = Reopen())
            store.MarkIntegritySuspected();

        using (var store = Reopen())
            store.CheckedOnOpen.Should().BeTrue("懷疑過的整個檢查");
        using (var store = Reopen())
            store.CheckedOnOpen.Should().BeFalse("通過了就回到平常的做法");
    }

    [Fact]
    public void 取消就停下_檔案馬上刪得掉()
    {
        CreateLarge();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        FluentActions.Invoking(() => SyncStore.FindCorruption(DbPath, cancel.Token)).Should().Throw<OperationCanceledException>();
        File.Delete(DbPath);
        File.Exists(DbPath).Should().BeFalse();
    }

    [Fact]
    public void 認得損毀的例外()
    {
        SyncStore.IsCorruption(new SqliteException("x", 11)).Should().BeTrue();
        SyncStore.IsCorruption(new InvalidOperationException("外層", new SqliteException("x", 26))).Should().BeTrue();
        SyncStore.IsCorruption(new SyncStoreException(SyncStoreFailure.Corrupt, "x")).Should().BeTrue();
        SyncStore.IsCorruption(new SqliteException("x", 10)).Should().BeFalse("讀寫錯誤不是損毀");
        SyncStore.IsCorruption(new SyncStoreException(SyncStoreFailure.Unavailable, "x")).Should().BeFalse();
        SyncStore.IsCorruption(null).Should().BeFalse();
    }

    /// <summary>
    /// 實機的 sync.db 開啟要多久：<c>MYRIAGENT_SYNC_OPEN_BENCH=&lt;sync.db 的副本&gt;</c>（一定用副本：會寫 kv）。
    /// 每一步之前先把這個檔從系統的檔案快取清掉，等於剛開機
    /// </summary>
    [Fact]
    public void 實機的資料庫_冷開啟的時間()
    {
        if (Environment.GetEnvironmentVariable("MYRIAGENT_SYNC_OPEN_BENCH") is not { Length: > 0 } path)
            return;
        string device;
        using (var raw = new SqliteConnection(SyncStore.ConnectionString(path, SyncStoreOpenMode.Open)))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "SELECT value FROM kv WHERE key = 'device_id'";
            device = (string)cmd.ExecuteScalar()!;
        }

        void Time(string what, Action action, bool cold = true)
        {
            if (cold)
                Evict(path);
            var watch = Stopwatch.StartNew();
            action();
            output.WriteLine($"{what}：{watch.Elapsed.TotalSeconds:0.00} 秒");
        }

        SyncStore store = null!;
        Time("開啟", () => store = SyncStore.Open(path, device));
        using (store)
        {
            output.WriteLine($"{new FileInfo(path).Length >> 20} MB，開啟時檢查 {store.CheckedOnOpen}");
            Time("LoadOutboxSlim", () => store.LoadOutboxSlim(), cold: false);
            Time("LoadCursors", () => store.LoadCursors(), cold: false);
            Time("LoadCatalog", () => store.LoadCatalog(), cold: false);
            Time("LoadDetached", () => store.LoadDetached(), cold: false);
            Time("LoadPublishMeta", () => store.LoadPublishMeta(), cold: false);
            Time("LoadReplicaMeta", () => store.LoadReplicaMeta(), cold: false);
            Time("LoadNeedsRedo", () => store.LoadNeedsRedo(), cold: false);
            Time("LoadBackfilled", () => store.LoadBackfilled(), cold: false);
            Time("LoadTruncatedItems", () => store.LoadTruncatedItems(), cold: false);
        }

        using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
            Time("檢查到一半取消（1 秒）", () => FluentActions.Invoking(() => SyncStore.FindCorruption(path, cancel.Token)).Should().Throw<OperationCanceledException>());
        Time("整個檢查（一張表一張表）", () => SyncStore.FindCorruption(path, CancellationToken.None).Should().BeNull());
    }

    /// <summary>以不緩衝的方式開檔：Windows 會先把這個檔的快取清掉（沒有別人開著時）</summary>
    private static void Evict(string path)
    {
        const uint genericRead = 0x80000000;
        const uint noBuffering = 0x20000000;
        using var handle = CreateFileW(path, genericRead, 7, 0, 3, noBuffering, 0);
        handle.IsInvalid.Should().BeFalse();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
}
