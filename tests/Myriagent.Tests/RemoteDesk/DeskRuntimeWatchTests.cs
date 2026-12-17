using MyriagentDesk;

namespace Myriagent.Tests.RemoteDesk;

/// <summary>鎖定畫面支援的服務在 .NET 被移除之後重新啟動（RuntimeWatch；2026-12-17 一台電腦的服務自己更新 8 天都失敗）</summary>
public sealed class DeskRuntimeWatchTests
{
    private sealed class Rig
    {
        public bool Removed;
        public bool Ready;
        public bool Busy;
        public int Restarts;
        public DateTime Now = new(2026, 12, 9, 3, 25, 0, DateTimeKind.Utc);

        public RuntimeWatch Watch() => new(() => Removed, () => Ready, () => Busy, () => Restarts++, () => Now);
    }

    [Fact]
    public void NET還在_一直不重新啟動()
    {
        var rig = new Rig { Ready = true };
        using var watch = rig.Watch();
        for (var i = 0; i < 10; i++)
        {
            watch.Check();
            rig.Now += RuntimeWatch.CheckEvery;
        }
        rig.Restarts.Should().Be(0);
    }

    [Fact]
    public void 被移除_新的裝好滿三分鐘而且沒有遠端桌面在用_重新啟動一次()
    {
        var rig = new Rig { Removed = true };
        using var watch = rig.Watch();
        watch.Check();
        rig.Now += TimeSpan.FromMinutes(30);
        watch.Check();
        rig.Restarts.Should().Be(0, "新的還沒裝好：照舊執行");

        rig.Ready = true;
        rig.Busy = true;
        watch.Check();
        rig.Now += RuntimeWatch.Settle;
        watch.Check();
        rig.Restarts.Should().Be(0, "遠端桌面正在用");

        rig.Busy = false;
        watch.Check();
        rig.Restarts.Should().Be(1);
        rig.Now += RuntimeWatch.Settle;
        watch.Check();
        rig.Restarts.Should().Be(1, "只叫一次");
    }

    [Fact]
    public void 新的裝好之後又不見_從頭等()
    {
        var rig = new Rig { Removed = true, Ready = true };
        using var watch = rig.Watch();
        watch.Check();
        rig.Now += TimeSpan.FromMinutes(2);
        rig.Ready = false;
        watch.Check();
        rig.Ready = true;
        rig.Now += TimeSpan.FromMinutes(2);
        watch.Check();
        rig.Restarts.Should().Be(0, "重新看到裝好才 0 分鐘");
        rig.Now += RuntimeWatch.Settle;
        watch.Check();
        rig.Restarts.Should().Be(1);
    }

    [Fact]
    public void 真的探測_這台執行測試的NET還在_不重新啟動()
    {
        var restarts = 0;
        using var watch = RuntimeWatch.ForThisProcess(() => false, () => restarts++);
        watch.Should().NotBeNull("測試主機是從共用的 .NET 執行的");
        watch!.Check();
        restarts.Should().Be(0);
    }
}
