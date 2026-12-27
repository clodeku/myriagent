using System.Diagnostics;
using Myriagent.Diagnostics;

namespace Myriagent.Core;

/// <summary>
/// 畫面停住的記錄：每 2 秒請 UI 執行緒做一件空的事，超過 <see cref="Threshold"/> 才做到就記進使用問題記錄（<see cref="ProblemLog"/>）。
/// 同時最多一件在等，停住時不會堆積。整台電腦睡眠、虛擬機被暫停、整個程序排不到處理器時計時器自己也晚到，那一次不算
/// （不是 app 的問題，也量不準；2026-12-28：一台虛擬機建立系統還原點時整台停 4～5 秒，被記成畫面停住五次）
/// </summary>
internal sealed class UiStallWatch : IDisposable
{
    internal static readonly TimeSpan Period = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan Threshold = TimeSpan.FromSeconds(3);

    /// <summary>計時器比預定晚這麼多：整台電腦停住。要小於 <see cref="Threshold"/> 減掉一個週期——不然整台停 3～5 秒會看成只有畫面停住</summary>
    internal static readonly TimeSpan TimerSlack = TimeSpan.FromMilliseconds(900);

    private readonly Action<Action> post;
    private readonly ProblemLog log;
    private readonly TimeProvider time;
    private readonly ITimer timer;
    private readonly long started;
    private long lastTick;
    private long lateTicks;
    private int waiting;

    public UiStallWatch(Action<Action> post, ProblemLog log, TimeProvider? time = null)
    {
        this.post = post;
        this.log = log;
        this.time = time ?? TimeProvider.System;
        started = lastTick = this.time.GetTimestamp();
        timer = this.time.CreateTimer(_ => Tick(), null, Period, Period);
    }

    public void Dispose() => timer.Dispose();

    private void Tick()
    {
        var now = time.GetTimestamp();
        if (time.GetElapsedTime(Interlocked.Exchange(ref lastTick, now), now) > Period + TimerSlack)
        {
            // 自己都晚到：整台剛恢復，大家都在搶處理器，這一次不量
            Interlocked.Increment(ref lateTicks);
            return;
        }

        if (Interlocked.CompareExchange(ref waiting, 1, 0) != 0)
            return;
        var late = Interlocked.Read(ref lateTicks);
        try
        {
            post(() => Arrived(now, late));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 正在結束：沒有 UI 執行緒了，不再量
            Debug.WriteLine(ex.Message);
        }
    }

    private void Arrived(long sent, long late)
    {
        var now = time.GetTimestamp();
        var delay = time.GetElapsedTime(sent, now);
        var suspended = late != Interlocked.Read(ref lateTicks) || time.GetElapsedTime(Interlocked.Read(ref lastTick), now) > Period + TimerSlack;
        Interlocked.Exchange(ref waiting, 0);
        if (delay < Threshold || suspended)
            return;
        var sinceStart = time.GetElapsedTime(started, sent);
        log.Record(ProblemKinds.Slow, sinceStart < TimeSpan.FromMinutes(1) ? $"剛啟動時畫面停住 {delay.TotalSeconds:0} 秒" : $"畫面停住 {delay.TotalSeconds:0} 秒");
    }
}
