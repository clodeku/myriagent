using Myriagent.Agents;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Agents;

/// <summary>
/// 代理主機 H2（設計 docs/plans/2026-11-26-agent-host.md 第 10 節）：Claude 的一輪進行中放開程序、另一個會話物件（等於新版的 app）接回。
/// 接回的會話從檢查點重播這一輪已經處理過的輸出來重建解析器的狀態——不重發事件、不重複記用量，之後的輸出（剩下的回覆、
/// 工具的結果、這一輪的結束）照常收到。假的 claude 經真的代理主機開，以檔案當閘門控制它走到哪一步
/// </summary>
public sealed class ClaudeSessionTurnDetachTests : ClaudeSessionFakeCliTestsBase
{
    private readonly TempDirectory hostRoot = new("claude-h2-host");

    private AgentHostClient NewHost() => new(Path.Combine(AppContext.BaseDirectory, AgentHostClient.ExecutableName), hostRoot.Root, hostRoot.Combine("host.log"));

    private string Gates => hostRoot.CreateDirectory("gates");

    private AgentSessionSettings Turn2(AgentHostClient host, bool started = false)
        => Settings("h2turn", started, env: new Dictionary<string, string> { ["FAKE_GATE"] = Gates }) with { ProcessHost = host };

    private void Open(string gate) => File.WriteAllText(Path.Combine(Gates, gate), "go");

    private static async Task WaitDetachableAsync(ClaudeAgentSession session)
    {
        for (int i = 0; i < 200 && !session.CanDetachProcess; i++)
            await Task.Delay(25);
        session.CanDetachProcess.Should().BeTrue();
    }

    /// <param name="every">一輪中途每累積多少輸出就移檢查點；1＝每一行都移（一輪跑很久、輸出超過主機留存上限時走的路）</param>
    [Theory]
    [InlineData(HostedProcess.CheckpointEvery)]
    [InlineData(1)]
    public async Task 回覆串流到一半放開_工具執行中再放開一次_每次換會話接回_事件不重複_用量不重複_這一輪照常結束(long every)
    {
        bool midTurn = every == 1;
        // ── 第一個 app：送出，回覆串流到一半 ──
        var host1 = NewHost();
        var first = new ClaudeAgentSession { CheckpointEvery = every };
        using var log1 = new EventLog(first);
        await first.SendAsync(Input("開始"), Turn2(host1));
        var part1 = await log1.UntilAsync(e => e is AgentTextDeltaEvent);
        var blockId = part1.OfType<AgentTextDeltaEvent>().Single().BlockId;
        part1.OfType<AgentTextDeltaEvent>().Single().Delta.Should().Be("half one, ");
        first.IsRunning.Should().BeTrue();
        var instance = first.ProcessInstance;
        await WaitDetachableAsync(first);
        first.DetachBlocker.Should().BeNull();
        part1.AddRange(log1.Drain(200));

        var state1 = await first.DetachProcessAsync();

        state1.Should().NotBeNull();
        state1!.Value<int>("Version").Should().Be(midTurn ? ClaudeAgentSession.DetachState.MidTurnVersion : ClaudeAgentSession.DetachState.TurnVersion, "一輪進行中放開的");
        state1["Turn"]!.Value<bool>("Running").Should().BeTrue();
        if (midTurn)
            state1.Value<long>("ReplayOut").Should().Be(state1["Process"]!.Value<long>("OutOffset"), "檢查點跟著每一行往前移：沒有要重播的");
        else
            state1.Value<long>("ReplayOut").Should().BeLessThan(state1["Process"]!.Value<long>("OutOffset"), "這一輪已經處理過的輸出要重播");
        first.HasLiveProcess.Should().BeFalse();
        first.IsRunning.Should().BeFalse("這個會話物件不再有進行中的一輪：它在主機那邊照跑");
        var afterDetach = log1.Drain(300);
        afterDetach.Should().NotContain(e => e is AgentTurnCompletedEvent || e is AgentProcessExitedEvent, "放開不是這一輪結束，也不是程序結束");
        host1.Handoff(TimeSpan.FromSeconds(60)).Should().BeTrue();
        first.Dispose();

        // ── 第二個 app：接回，剩下的回覆接在同一個區塊；工具開始執行 ──
        var host2 = NewHost();
        var second = new ClaudeAgentSession { CheckpointEvery = every };
        using var log2 = new EventLog(second);
        (await second.AttachProcessAsync(JObject.Parse(state1.ToString()), Turn2(host2, started: true))).Should().BeTrue();
        second.ProcessInstance.Should().Be(instance);
        second.IsRunning.Should().BeTrue("這一輪還在進行");
        second.DetachBlocker.Should().BeNull("接回之後檢查點還在：可以再放開");
        var attachEvents = log2.Drain(300);
        attachEvents.Should().NotContain(e => e is AgentTextDeltaEvent || e is AgentTextCompletedEvent || e is AgentTokenUsageEvent || e is AgentSessionStartedEvent,
            "重播的那一段上一個 app 處理過了：不重發");
        attachEvents.OfType<AgentProcessStartedEvent>().Should().ContainSingle().Which.ProcessInstance.Should().Be(instance);

        Open("text");
        var part2 = await log2.UntilAsync(e => e is AgentToolStartedEvent);
        part2.OfType<AgentTextDeltaEvent>().Should().ContainSingle().Which.Should().Be(new AgentTextDeltaEvent(blockId, "half two"), "同一個區塊接著來");
        part2.OfType<AgentTextCompletedEvent>().Should().ContainSingle().Which.Should().Be(new AgentTextCompletedEvent(blockId, "half one, half two"),
            "完成時是整段文字：前半段靠重播回來");
        var tool = part2.OfType<AgentToolStartedEvent>().Single();
        tool.Title.Should().Be("npm run build");
        await WaitDetachableAsync(second);
        part2.AddRange(log2.Drain(200));
        second.IsAtSafePoint.Should().BeFalse("工具在執行");

        var state2 = await second.DetachProcessAsync();

        state2.Should().NotBeNull("工具執行中也放得開：結果到的時候由接回的會話收");
        state2!["Turn"]!.Value<bool>("ToolRunning").Should().BeTrue();
        host2.Handoff(TimeSpan.FromSeconds(60)).Should().BeTrue();
        second.Dispose();

        // ── 第三個 app：接回，工具的結果、最後的回覆與這一輪的結束 ──
        using var host3 = NewHost();
        using var third = new ClaudeAgentSession();
        using var log3 = new EventLog(third);
        (await third.AttachProcessAsync(JObject.Parse(state2.ToString()), Turn2(host3, started: true))).Should().BeTrue();
        third.IsRunning.Should().BeTrue();
        third.IsAtSafePoint.Should().BeFalse("接回之後照樣知道工具還在執行");
        log3.Drain(300).Should().NotContain(e => e is AgentToolStartedEvent || e is AgentTextCompletedEvent);

        Open("tool");
        var part3 = await log3.UntilAsync(e => e is AgentTurnCompletedEvent);
        var done = part3.OfType<AgentToolCompletedEvent>().Should().ContainSingle().Subject;
        done.ToolId.Should().Be(tool.ToolId, "結果對到重播時認得的那個工具");
        done.Status.Should().Be(AgentItemStatus.Done);
        done.Output.Should().Be("built ok");
        part3.OfType<AgentTextCompletedEvent>().Should().ContainSingle().Which.Text.Should().Be("all done");
        part3.OfType<AgentTurnCompletedEvent>().Single().Outcome.Should().Be(AgentTurnOutcome.Completed);
        third.IsRunning.Should().BeFalse();

        // 用量：三個會話合起來剛好是這一輪的（輸入 100、輸出 20），沒有哪一筆被記兩次
        var usage = part1.Concat(afterDetach).Concat(attachEvents).Concat(part2).Concat(part3).OfType<AgentTokenUsageEvent>().ToList();
        usage.Sum(u => u.Delta.InputTokens).Should().Be(100);
        usage.Sum(u => u.Delta.OutputTokens).Should().Be(20);

        // 之後的送出沿用同一個程序
        var next = third.SendAsync(Input("再一次"), Turn2(host3, started: true));
        var again = await log3.UntilAsync(e => e is AgentTurnCompletedEvent);
        await next;
        again.OfType<AgentProcessStartedEvent>().Should().BeEmpty("沒有換程序");
        again.OfType<AgentToolCompletedEvent>().Should().ContainSingle();
        third.ProcessInstance.Should().Be(instance);
        await third.CloseAsync();
    }

    /// <summary>
    /// 一輪跑好幾個小時、輸出超過主機留存的上限（32 MB）之後檢查點就被放掉、那一輪再也放不開（outputTooLarge），app 更新一直等。
    /// 現在檢查點在一輪中途會往前移，留的量一直在上限之內
    /// </summary>
    [Fact]
    public async Task 一輪的輸出超過主機留存的上限_照樣放得開_接回之後工具的結果與結束都收得到()
    {
        int megabytes = (int)(HostedProcess.MaxHeldOutput / (1024 * 1024)) + 4;
        var env = new Dictionary<string, string> { ["FAKE_GATE"] = Gates, ["FAKE_HUGE"] = megabytes.ToString() };
        Open("text");
        var host1 = NewHost();
        var first = new ClaudeAgentSession();
        using var log1 = new EventLog(first);
        await first.SendAsync(Input("開始"), Settings("h2turn", env: env) with { ProcessHost = host1 });
        var part1 = await log1.UntilAsync(e => e is AgentTextCompletedEvent { Text: "noise done" }, seconds: 90);
        var tool = part1.OfType<AgentToolStartedEvent>().Single();
        await WaitDetachableAsync(first);
        first.DetachBlocker.Should().BeNull("以前是 outputTooLarge");

        var state = await first.DetachProcessAsync();

        state.Should().NotBeNull();
        state!.Value<int>("Version").Should().Be(ClaudeAgentSession.DetachState.MidTurnVersion);
        long end = state["Process"]!.Value<long>("OutOffset");
        end.Should().BeGreaterThan(HostedProcess.MaxHeldOutput);
        (end - state.Value<long>("ReplayOut")).Should().BeLessThan(HostedProcess.CheckpointEvery + 2 * 1024 * 1024, "接回時只重播最後一小段");
        host1.Handoff(TimeSpan.FromSeconds(60)).Should().BeTrue();
        first.Dispose();

        using var host2 = NewHost();
        using var second = new ClaudeAgentSession();
        using var log2 = new EventLog(second);
        (await second.AttachProcessAsync(JObject.Parse(state.ToString()), Settings("h2turn", started: true, env: env) with { ProcessHost = host2 })).Should().BeTrue();
        second.IsRunning.Should().BeTrue();
        second.IsAtSafePoint.Should().BeFalse("工具還在執行");

        Open("tool");
        var rest = await log2.UntilAsync(e => e is AgentTurnCompletedEvent, seconds: 30);
        var done = rest.OfType<AgentToolCompletedEvent>().Should().ContainSingle().Subject;
        done.ToolId.Should().Be(tool.ToolId);
        done.Output.Should().Be("built ok");
        rest.OfType<AgentTurnCompletedEvent>().Single().Outcome.Should().Be(AgentTurnOutcome.Completed);
        rest.OfType<AgentTextCompletedEvent>().Select(t => t.Text).Should().Equal("all done");
        await second.CloseAsync();
    }

    [Fact]
    public async Task CLI自己開的一輪執行到一半放開_接回後那一輪結束_等背景工作時還放得開()
    {
        // 2026-12-04 實機：盯著事件的背景指令每 30 分鐘結束一次、CLI 自己開一輪再開下一個。換版剛好落在那一輪中間（工具執行中），
        // 接回之後這個對話的背景工作就一直擋著之後的更新
        var host1 = NewHost();
        var first = new ClaudeAgentSession();
        using var log1 = new EventLog(first);
        var settings1 = Settings("h2own", env: new Dictionary<string, string> { ["FAKE_GATE"] = Gates }) with { ProcessHost = host1 };
        await first.SendAsync(Input("盯著"), settings1);
        await log1.UntilAsync(e => e is AgentTurnCompletedEvent);
        first.HasLiveBackgroundWork.Should().BeTrue();
        await WaitDetachableAsync(first);

        Open("end");
        var own = await log1.UntilAsync(e => e is AgentToolStartedEvent, seconds: 20);
        own.OfType<AgentIdleTurnStartedEvent>().Should().ContainSingle("CLI 自己開了一輪");
        first.IsRunning.Should().BeTrue();
        await WaitDetachableAsync(first);
        log1.Drain(200);

        var state = await first.DetachProcessAsync();

        state.Should().NotBeNull();
        state!["Turn"]!.Value<bool>("CliTurn").Should().BeTrue();
        host1.Handoff(TimeSpan.FromSeconds(60)).Should().BeTrue();
        first.Dispose();

        using var host2 = NewHost();
        using var second = new ClaudeAgentSession();
        using var log2 = new EventLog(second);
        var settings2 = Settings("h2own", started: true, env: new Dictionary<string, string> { ["FAKE_GATE"] = Gates }) with { ProcessHost = host2 };
        (await second.AttachProcessAsync(JObject.Parse(state.ToString()), settings2)).Should().BeTrue();
        second.IsRunning.Should().BeTrue("CLI 自己開的那一輪還在進行");
        log2.Drain(300);

        Open("tool");
        var rest = await log2.UntilAsync(e => e is AgentTurnCompletedEvent, seconds: 20);
        rest.OfType<AgentTurnCompletedEvent>().Single().Outcome.Should().Be(AgentTurnOutcome.Completed);
        log2.Drain(300);
        second.IsRunning.Should().BeFalse();
        second.HasLiveBackgroundWork.Should().BeTrue("下一個背景指令在跑");

        for (int i = 0; i < 80 && !second.CanDetachProcess; i++)
            await Task.Delay(25);
        second.DetachBlocker.Should().BeNull("閒置、背景工作在跑：和接回之前一樣放得開（不然這個對話會一直擋著 app 更新）");
        second.CanDetachProcess.Should().BeTrue();
        await second.CloseAsync();
    }

    /// <summary>
    /// 2026-12-18 實機：背景指令結束的通知到了之後 8 秒 app 換版。會話這時還在等「CLI 自己開一輪告訴模型」（30 秒內都算有背景工作），
    /// 這個狀態跟著放開、接回——接回的會話卻沒有重新計時；通知其實併進了使用者的這一輪、CLI 不會另外開一輪，
    /// 這個對話就一直算有背景工作（清單是空的）。隔天換帳戶時它被當成有背景工作的留守程序，擋著 app 更新 16 小時
    /// </summary>
    [Fact]
    public async Task 背景工作的完成通知剛到就放開_通知併進使用者這一輪_接回後不會一直算有背景工作()
    {
        var env = new Dictionary<string, string> { ["FAKE_GATE"] = Gates };
        var host1 = NewHost();
        var first = new ClaudeAgentSession();
        using var log1 = new EventLog(first);
        await first.SendAsync(Input("發佈"), Settings("h2notify", env: env) with { ProcessHost = host1 });
        await log1.UntilAsync(e => e is AgentToolStartedEvent { Title: "tail release.log" });
        first.HasLiveBackgroundWork.Should().BeTrue("背景指令在跑");

        Open("end");
        await log1.UntilAsync(e => e is AgentBackgroundWorkEvent { Count: 0 });
        first.IsRunning.Should().BeTrue("使用者的這一輪還在進行（前景的指令還沒結束）");
        first.HasLiveBackgroundWork.Should().BeTrue("完成的通知剛到：等 CLI 自己開一輪的這段時間照樣算");
        await WaitDetachableAsync(first);
        log1.Drain(200);

        var state = await first.DetachProcessAsync();

        state.Should().NotBeNull();
        state!["Turn"]!.Value<bool>("NotificationTurn").Should().BeTrue("放開時還在等那一輪");
        host1.Handoff(TimeSpan.FromSeconds(60)).Should().BeTrue();
        first.Dispose();

        using var host2 = NewHost();
        using var second = new ClaudeAgentSession { NotificationTurnTimeout = TimeSpan.FromSeconds(1) };
        using var log2 = new EventLog(second);
        (await second.AttachProcessAsync(JObject.Parse(state.ToString()), Settings("h2notify", started: true, env: env) with { ProcessHost = host2 })).Should().BeTrue();
        second.IsRunning.Should().BeTrue("使用者的這一輪還在進行");

        Open("tool");
        var rest = await log2.UntilAsync(e => e is AgentTurnCompletedEvent, seconds: 20);
        rest.OfType<AgentTurnCompletedEvent>().Single().Outcome.Should().Be(AgentTurnOutcome.Completed);
        await Task.Delay(1500);   // 超過 NotificationTurnTimeout
        log2.Drain(200);

        second.IsRunning.Should().BeFalse();
        second.HasLiveBackgroundWork.Should().BeFalse(
            "通知已經併進使用者的那一輪、CLI 不會另外開一輪：等過了就不再算（不然這個對話一直「等背景工作回報」，換帳戶之後還擋著 app 更新）");
        second.IsAtSafePoint.Should().BeTrue();
        log2.All.OfType<AgentSafePointChangedEvent>().Last().HasLiveBackgroundWork.Should().BeFalse("中樞以這個事件知道背景工作已經沒了");
        await second.CloseAsync();
    }

    [Fact]
    public async Task 放開之後放棄_同一個會話接回_這一輪接著進行()
    {
        using var host = NewHost();
        using var session = new ClaudeAgentSession();
        using var log = new EventLog(session);
        var settings = Turn2(host);
        await session.SendAsync(Input("開始"), settings);
        await log.UntilAsync(e => e is AgentTextDeltaEvent);
        await WaitDetachableAsync(session);
        var state = await session.DetachProcessAsync();
        state.Should().NotBeNull();
        log.Drain(200);

        (await session.AttachProcessAsync(state!, settings with { SessionStarted = true })).Should().BeTrue();

        session.IsRunning.Should().BeTrue();
        Open("text");
        Open("tool");
        var rest = await log.UntilAsync(e => e is AgentTurnCompletedEvent);
        rest.OfType<AgentTextCompletedEvent>().Select(t => t.Text).Should().Equal("half one, half two", "all done");
        rest.OfType<AgentToolCompletedEvent>().Should().ContainSingle().Which.Output.Should().Be("built ok");
        rest.OfType<AgentTurnCompletedEvent>().Single().Outcome.Should().Be(AgentTurnOutcome.Completed);
        await session.CloseAsync();
    }

    [Fact]
    public async Task 等使用者回應時不放開_一輪中的狀態讀不懂的版本接不回去()
    {
        using var host = NewHost();
        using var session = new ClaudeAgentSession();
        using var log = new EventLog(session);
        await session.SendAsync(Input("開始"), Settings("elicitstop") with { ProcessHost = host });
        await log.UntilAsync(e => e is AgentQuestionEvent);
        await Task.Delay(200);
        session.CanDetachProcess.Should().BeFalse("問卷的回覆要寫回這個程序：等使用者回應時不放");
        session.DetachBlocker.Should().Be("waitingUser");
        (await session.DetachProcessAsync()).Should().BeNull();
        session.HasLiveProcess.Should().BeTrue();
        await session.CloseAsync();

        using var other = new ClaudeAgentSession();
        var broken = new JObject
        {
            ["Version"] = ClaudeAgentSession.DetachState.TurnVersion,
            ["Process"] = JObject.FromObject(new AgentProcessDetachState(1, 1, 10, 0, "x", 0)),
        };
        (await other.AttachProcessAsync(broken, Settings("h2turn", started: true) with { ProcessHost = host })).Should().BeFalse("一輪中的狀態沒有檢查點：接不回去");
    }

    /// <summary>
    /// 2026-12-05 實機：插入過訊息的對話，這一輪早就結束了還一直以 steer 擋著 app 更新——取消插入用的還原點只有取消與換程序時才清掉。
    /// 插入的那則被 CLI 讀走（之後取消不了）、這一輪結束時都要清掉
    /// </summary>
    [Theory]
    [InlineData("steermerge", "working", "merged:補充")]
    [InlineData("steernext", "counting", "next:補充")]
    public async Task 插入過訊息的這一輪結束之後_放得開_不再以插入擋住app更新(string scenario, string before, string after)
    {
        using var host = NewHost();
        using var session = new ClaudeAgentSession();
        using var log = new EventLog(session);
        await session.SendAsync(Input("開始"), Settings(scenario) with { ProcessHost = host });
        await log.UntilAsync(e => e is AgentTextCompletedEvent t && t.Text == before);

        (await session.SteerAsync(Input("補充"))).Should().BeTrue();
        var events = await log.UntilAsync(e => e is AgentTurnCompletedEvent);

        events.OfType<AgentTextCompletedEvent>().Select(e => e.Text).Should().Contain(after);
        session.IsRunning.Should().BeFalse();
        await WaitDetachableAsync(session);
        session.DetachBlocker.Should().BeNull("插入的那則已經做完：沒有東西要還原，不然這個對話會一直擋著 app 更新");
    }

    public new void Dispose()
    {
        base.Dispose();
        hostRoot.Dispose();
    }
}
