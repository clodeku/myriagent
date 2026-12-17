using Myriagent.Hub;

namespace Myriagent.Tests.Hub;

/// <summary>閒置對話的紀錄從記憶體放掉的判斷（ItemsUnloadRules）：只放沒人看、停下夠久、沒有任何還在進行的事的</summary>
public sealed class ItemsUnloadRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 21, 0, 0);

    private static ItemsUnloadFacts Idle(DateTime? touched = null, DateTime? activity = null)
        => new(Loaded: true, Special: false, Visible: false, UnknownView: false, Running: false, LiveProcess: false, BackgroundWork: false,
            Programs: false, AwaitingUser: false, Queued: false, Unsaved: false, SaveCache: false, Writing: false, Loading: false, TurnState: false,
            RestartInFlight: false, FlushPending: false, LastTouched: touched ?? Now.AddHours(-1), LastActivity: activity ?? Now.AddHours(-2));

    [Fact]
    public void 沒人看_停下夠久_什麼都沒在做_可以放()
        => ItemsUnloadRules.Blocker(Idle(), Now, ItemsUnloadRules.Idle).Should().BeNull();

    [Fact]
    public void 每一個還在進行的事都擋住()
    {
        var cases = new (ItemsUnloadFacts Facts, string Code)[]
        {
            (Idle() with { Loaded = false }, "notLoaded"),
            (Idle() with { Special = true }, "special"),
            (Idle() with { Visible = true }, "visible"),
            (Idle() with { UnknownView = true }, "unknownView"),
            (Idle() with { Running = true }, "running"),
            (Idle() with { LiveProcess = true }, "process"),
            (Idle() with { BackgroundWork = true }, "background"),
            (Idle() with { Programs = true }, "programs"),
            (Idle() with { AwaitingUser = true }, "waiting"),
            (Idle() with { Queued = true }, "queue"),
            (Idle() with { Unsaved = true }, "unsaved"),
            (Idle() with { SaveCache = true }, "saveCache"),
            (Idle() with { Writing = true }, "writing"),
            (Idle() with { Loading = true }, "loading"),
            (Idle() with { TurnState = true }, "turn"),
            (Idle() with { RestartInFlight = true }, "restart"),
            (Idle() with { FlushPending = true }, "flush"),
        };
        foreach (var (facts, code) in cases)
            ItemsUnloadRules.Blocker(facts, Now, ItemsUnloadRules.Idle).Should().Be(code);
    }

    [Fact]
    public void 看過或有動靜_其中較晚的不到門檻_不放()
    {
        ItemsUnloadRules.Blocker(Idle(touched: Now.AddMinutes(-29)), Now, ItemsUnloadRules.Idle).Should().Be("recent", "29 分鐘前還顯示在畫面上");
        ItemsUnloadRules.Blocker(Idle(activity: Now.AddMinutes(-5)), Now, ItemsUnloadRules.Idle).Should().Be("recent", "5 分鐘前還有動靜");
        ItemsUnloadRules.Blocker(Idle(touched: Now.AddMinutes(-30), activity: Now.AddMinutes(-31)), Now, ItemsUnloadRules.Idle).Should().BeNull("剛好 30 分鐘");
        ItemsUnloadRules.Blocker(Idle(activity: Now.AddHours(3)), Now, ItemsUnloadRules.Idle).Should().Be("recent", "時鐘被往回調：當成最近才動過");
    }

    [Fact]
    public void 檔案夠大才放_大小讀不到不放()
    {
        ItemsUnloadRules.WorthUnloading(ItemsUnloadRules.MinBytes, ItemsUnloadRules.MinBytes).Should().BeTrue();
        ItemsUnloadRules.WorthUnloading(ItemsUnloadRules.MinBytes - 1, ItemsUnloadRules.MinBytes).Should().BeFalse();
        ItemsUnloadRules.WorthUnloading(null, 0).Should().BeFalse();
    }

    [Fact]
    public void 讀回來的筆數對得上而且讀得好好的才沿用編號()
    {
        var saved = new long[] { 3, 4, 7 };
        ItemsUnloadRules.ReusableSeqs(saved, 3, readOk: true).Should().BeSameAs(saved);
        ItemsUnloadRules.ReusableSeqs(saved, 4, readOk: true).Should().BeNull("筆數對不上：重新編號");
        ItemsUnloadRules.ReusableSeqs(saved, 3, readOk: false).Should().BeNull("損毀、不在：重新編號");
        ItemsUnloadRules.ReusableSeqs(null, 3, readOk: true).Should().BeNull("沒有放掉過");
    }
}
