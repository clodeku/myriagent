using System.Diagnostics;
using Myriagent.UI;
using Xunit;

namespace Myriagent.Mac.Tests;

/// <summary>單一實例（鎖檔＋Unix socket）：再開一次時叫醒、開新視窗、交棒，結束時放得開</summary>
public sealed class SingleInstanceTests
{
    private readonly string suffix = "." + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public void 再開一次時請第一份開新視窗()
    {
        using var first = SingleInstance.Acquire(suffix)!;
        var opened = 0;
        first.Listen(() => true, () => { }, null, () => opened++);
        Assert.Null(SingleInstance.Acquire(suffix, out var outcome, requestNewWindow: true));
        Assert.Equal(AcquireOutcome.ActivatedExisting, outcome);
        Assert.Equal(1, opened);
        Assert.True(SingleInstance.IsRunning(suffix));
    }

    [Fact]
    public void 結束時馬上放得開_之後可以再拿()
    {
        // 同步的 Accept 叫不醒，Dispose 一直等它，app 按結束、換版都結束不了
        var first = SingleInstance.Acquire(suffix)!;
        first.Listen(() => true, () => { });
        Thread.Sleep(200);
        var watch = Stopwatch.StartNew();
        first.Dispose();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"花了 {watch.Elapsed}");
        Assert.False(SingleInstance.IsRunning(suffix));
        using var second = SingleInstance.Acquire(suffix, out var outcome);
        Assert.NotNull(second);
        Assert.Equal(AcquireOutcome.Acquired, outcome);
    }

    [Theory]
    [InlineData(true, AcquireOutcome.HandedOver)]
    [InlineData(false, AcquireOutcome.ActivatedExisting)]
    public void 較新的一份請它交棒_不接就叫到前面(bool accepts, object expected)
    {
        using var first = SingleInstance.Acquire(suffix)!;
        var shown = 0;
        first.Listen(() => true, () => shown++, () => accepts);
        Assert.Null(SingleInstance.Acquire(suffix, out var outcome, prepareHandover: () => true));
        Assert.Equal((AcquireOutcome)expected, outcome);
        Assert.Equal(accepts ? 0 : 1, shown);
    }

    [Fact]
    public async Task 第一份剛啟動還沒開始接聽_等得到它的回答()
    {
        // 退回舊版之後馬上開較新的一份，問的時候它還沒開始接聽，以前只問一次就乾等 20 秒
        using var first = SingleInstance.Acquire(suffix)!;
        var second = Task.Run(() =>
        {
            Assert.Null(SingleInstance.Acquire(suffix, out var outcome, prepareHandover: () => true));
            return outcome;
        });
        await Task.Delay(700);
        first.Listen(() => true, () => { }, () => true);
        Assert.Equal(AcquireOutcome.HandedOver, await second.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task 第一份正在結束_等它放開之後接手()
    {
        var first = SingleInstance.Acquire(suffix)!;
        first.Listen(() => false, () => throw new InvalidOperationException("正在結束的不該再顯示"));
        var second = Task.Run(() => SingleInstance.Acquire(suffix, acknowledgeTimeout: TimeSpan.FromMilliseconds(300)));
        await Task.Delay(700);
        first.Dispose();
        using var taken = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(taken);
    }
}
