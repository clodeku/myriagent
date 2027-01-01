using Myriagent.Sync;

namespace Myriagent.Tests.Sync.Engine;

/// <summary>sync.db 的背景檢查（SyncEngine.Integrity.cs）：連線不等它、啟動一陣子才做、一週一次、壞了就停下、停止時不留著</summary>
public sealed class StoreIntegrityEngineTests
{
    private static readonly TimeSpan Delay = StoreIntegrityRules.BackgroundDelay;

    /// <summary>開起來當成大的檔（開啟時沒有整個檢查）</summary>
    private static EngineHarness Large() => new()
    {
        OpenStore = (path, device) =>
        {
            var store = SyncStore.Open(path, device);
            store.CheckedOnOpen = false;
            return store;
        },
    };

    private static async Task Until(EngineHarness h, Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++)
        {
            await Task.Delay(5);
            await h.IdleAsync();
        }

        done().Should().BeTrue();
    }

    [Fact]
    public async Task 大的檔_先連上_十分鐘後才檢查一次_通過之後一週內不再檢查()
    {
        await using var h = Large();
        var checks = 0;
        void Fake(SyncEngine e) => e.FindStoreCorruption = (path, _) =>
        {
            path.Should().Be(h.Paths.DatabaseFile);
            Interlocked.Increment(ref checks);
            return null;
        };

        await h.StartAsync(Fake);
        (await h.StateAsync()).Should().Be(SyncEngineState.Live);
        await h.AdvanceAsync(Delay - TimeSpan.FromSeconds(30));
        checks.Should().Be(0, "剛啟動時不和別的事搶磁碟");
        await h.AdvanceAsync(TimeSpan.FromSeconds(31));
        await Until(h, () => Volatile.Read(ref checks) == 1);
        await h.Engine.StopAsync(TimeSpan.FromSeconds(5));
        using (var store = SyncStore.Open(h.Paths.DatabaseFile, h.DeviceId))
            store.IntegrityPassedAt().Should().NotBeNull();

        await h.StartAsync(Fake);
        await h.AdvanceAsync(Delay + TimeSpan.FromMinutes(1));

        checks.Should().Be(1, "一週內檢查過了");
    }

    [Fact]
    public async Task 檢查出損毀_停下同步並記成懷疑()
    {
        await using var h = Large();
        await h.StartAsync(e => e.FindStoreCorruption = (_, _) => "outbox：壞了");

        await h.AdvanceAsync(Delay + TimeSpan.FromSeconds(1));
        await Until(h, () => h.Host.LastStatus!.StopReason == SyncStopReason.StoreCorrupt);

        (await h.StateAsync()).Should().Be(SyncEngineState.Stopped);
        await h.Engine.StopAsync(TimeSpan.FromSeconds(5));
        using var store = SyncStore.Open(h.Paths.DatabaseFile, h.DeviceId);
        store.GetKv(SyncStoreSchema.IntegritySuspected).Should().BeNull("這個檔其實是好的：開啟時整個檢查通過，就不再懷疑");
    }

    [Fact]
    public async Task 讀不到不算損毀_照常同步()
    {
        await using var h = Large();
        var asked = 0;
        await h.StartAsync(e => e.FindStoreCorruption = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            throw new Microsoft.Data.Sqlite.SqliteException("disk I/O error", 10);
        });

        await h.AdvanceAsync(Delay + TimeSpan.FromSeconds(1));
        await Until(h, () => Volatile.Read(ref asked) == 1);

        (await h.StateAsync()).Should().Be(SyncEngineState.Live);
    }

    [Fact]
    public async Task 停止引擎_取消進行中的檢查_等它放開檔案()
    {
        await using var h = Large();
        using var began = new ManualResetEventSlim();
        var released = false;
        await h.StartAsync(e => e.FindStoreCorruption = (_, cancel) =>
        {
            began.Set();
            cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(20)).Should().BeTrue();
            Thread.Sleep(100);
            Volatile.Write(ref released, true);
            throw new OperationCanceledException(cancel);
        });
        await h.AdvanceAsync(Delay + TimeSpan.FromSeconds(1));
        began.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        await h.Engine.StopAsync(TimeSpan.FromSeconds(5));

        Volatile.Read(ref released).Should().BeTrue("解除配對接著要刪 sync.db：還開著就刪不掉");
        File.Delete(h.Paths.DatabaseFile);
    }
}
