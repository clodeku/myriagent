using Myriagent.Agents;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Agents;

/// <summary>
/// Claude 子代理的結論顯示在工具卡上（ClaudeSubagentReportRules、ClaudeStreamParser.SubagentReport）。訊息的形狀照 2.1.355 的實錄：
/// 背景的結論在 task_notification、前景的在 tool_use_result，接著做的通知帶 SendMessage 的 tool_use_id
/// </summary>
public class ClaudeSubagentReportTests
{
    private const string Launched = "Async agent launched successfully. (This tool result is internal metadata — never quote or paste any part of it)\nagentId: a1 (internal ID)";

    private static string Line(object message) => JsonConvert.SerializeObject(message);

    private static string Agent(string id, string name = "Agent", string? parent = null) => Line(new
    {
        type = "assistant",
        message = new { id = "msg_" + id, content = new object[] { new { type = "tool_use", id, name, input = new { description = "查資料", prompt = "去查", to = "a1", message = "接著做" } } } },
        parent_tool_use_id = parent,
    });

    private static string ToolResult(string id, string text, object? structured, bool isError = false) => Line(new
    {
        type = "user",
        message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = id, is_error = isError, content = new object[] { new { type = "text", text } } } } },
        parent_tool_use_id = (string?)null,
        tool_use_result = structured,
    });

    private static string Says(string parent, string text) => Line(new
    {
        type = "assistant",
        message = new { id = "msg_s" + text.Length, content = new object[] { new { type = "text", text } } },
        parent_tool_use_id = parent,
    });

    private static string Started(string toolUseId, bool background) => Line(new
    {
        type = "system", subtype = "task_started", task_id = "a1", tool_use_id = toolUseId, task_type = "local_agent", is_backgrounded = background, description = "查資料",
    });

    private static string Notified(string toolUseId, string status, string? summary, string? reason = null) => Line(new
    {
        type = "system", subtype = "task_notification", task_id = "a1", tool_use_id = toolUseId, status, summary, reason, summary_is_report = true, output_file = "",
    });

    private const string TurnResult = """{"type":"result","subtype":"success","is_error":false,"result":"好","session_id":"s"}""";

    private static List<AgentEvent> ParseAll(ClaudeStreamParser parser, params string[] lines) => lines.SelectMany(l => parser.Parse(l).Events).ToList();

    [Fact]
    public void 背景子代理_一開始不顯示內部說明_結束時補上過程與結論()
    {
        var parser = new ClaudeStreamParser();
        var events = ParseAll(parser, Agent("toolu_A"), Started("toolu_A", background: true), ToolResult("toolu_A", Launched, new { isAsync = true, status = "async_launched", agentId = "a1" }));

        var launched = events.OfType<AgentToolCompletedEvent>().Single();
        launched.AwaitingReport.Should().BeTrue();
        launched.Output.Should().Be(ClaudeSubagentReportRules.LaunchedText);

        // 一輪結束之後才跑完：過程不逐行送，結論到時一起給
        ParseAll(parser, TurnResult);
        ParseAll(parser, Says("toolu_A", "找到三個呼叫點")).Should().BeEmpty();
        var report = ParseAll(parser, Notified("toolu_A", "completed", "## 結論\n共三處。\n[Harness note, not part of the agent's report: WebFetch saved no files.]"))
            .OfType<AgentSubagentReportEvent>().Single();
        report.Should().Be(new AgentSubagentReportEvent("toolu_A", AgentItemStatus.Done,
            "── 子代理執行紀錄（共 1 項步驟）──\n💬 找到三個呼叫點\n\n── 子代理結論 ──\n## 結論\n共三處。", Again: false));

        // 同一張卡又回報（子代理自己的背景工作叫醒它）
        ParseAll(parser, Notified("toolu_A", "completed", "補充")).OfType<AgentSubagentReportEvent>().Single()
            .Should().Be(new AgentSubagentReportEvent("toolu_A", AgentItemStatus.Done, "補充", Again: true));
    }

    [Theory]
    [InlineData("failed", "Failed", "子代理失敗了，沒有做完。\nAPI error")]
    [InlineData("stopped", "Cancelled", "子代理被停下，沒有做完。\nAPI error")]
    [InlineData("killed", "Cancelled", "子代理被停下，沒有做完。\nAPI error")]
    public void 背景子代理沒做完_寫明原因(string status, string expected, string output)
    {
        var parser = new ClaudeStreamParser();
        ParseAll(parser, Agent("toolu_A"), Started("toolu_A", true), ToolResult("toolu_A", Launched, null));
        ParseAll(parser, Notified("toolu_A", status, "API error")).OfType<AgentSubagentReportEvent>().Single()
            .Should().Be(new AgentSubagentReportEvent("toolu_A", Enum.Parse<AgentItemStatus>(expected), output, Again: false));
    }

    [Fact]
    public void 請做完的子代理接著做_回報在SendMessage的卡上_過程照樣接得到()
    {
        var parser = new ClaudeStreamParser();
        ParseAll(parser, Agent("toolu_A"), Started("toolu_A", true), ToolResult("toolu_A", Launched, new { status = "async_launched", agentId = "a1" }),
            Notified("toolu_A", "completed", "第一次"), TurnResult);

        // 接著做：task_started 與通知帶 SendMessage 的 id，過程的 parent 還是原本的 Agent 工具
        var sent = ParseAll(parser, Agent("toolu_M", "SendMessage"), Started("toolu_M", true),
            ToolResult("toolu_M", """{"success":true,"message":"Resuming agent a1"}""", new { success = true, message = "Resuming agent a1", resumedAgentId = "a1" }));
        sent.OfType<AgentToolCompletedEvent>().Single().Should().Match<AgentToolCompletedEvent>(e => e.AwaitingReport && e.Output == ClaudeSubagentReportRules.ResumedText);
        ParseAll(parser, Says("toolu_A", "再查一次"));
        ParseAll(parser, Notified("toolu_M", "completed", "第二次")).OfType<AgentSubagentReportEvent>().Single()
            .Should().Be(new AgentSubagentReportEvent("toolu_M", AgentItemStatus.Done, "── 子代理執行紀錄（共 1 項步驟）──\n💬 再查一次\n\n── 子代理結論 ──\n第二次", Again: false));
    }

    [Fact]
    public void 留言給還在跑的子代理_照一般的工具結果()
    {
        var parser = new ClaudeStreamParser();
        var done = ParseAll(parser, Agent("toolu_M", "SendMessage"), ToolResult("toolu_M", """{"success":true,"message":"Message queued"}""", new { success = true, message = "Message queued" }))
            .OfType<AgentToolCompletedEvent>().Single();
        done.AwaitingReport.Should().BeFalse();
        done.Output.Should().Contain("Message queued");
    }

    [Fact]
    public void 前景子代理_結論用結構化的內容_不含外框()
    {
        var parser = new ClaudeStreamParser();
        var events = ParseAll(parser, Agent("toolu_A"), Started("toolu_A", background: false), Notified("toolu_A", "completed", "結論"),
            ToolResult("toolu_A", "[Subagent hand-back] The text below is the final report. The report follows:\n  結論\nagentId: a1 (use SendMessage with to: 'a1')\n<usage>subagent_tokens: 1</usage>",
                new { status = "completed", agentId = "a1", content = new object[] { new { type = "text", text = "結論" } } }));
        events.OfType<AgentSubagentReportEvent>().Should().BeEmpty("前景的結論在工具結果");
        var done = events.OfType<AgentToolCompletedEvent>().Single();
        done.AwaitingReport.Should().BeFalse();
        done.Output.Should().Be("結論");
    }

    [Fact]
    public void 前景子代理_結果只說回報另外給了_用handbackReport或通知的全文()
    {
        const string pointer = "This agent's report was delivered to you as a message from \"a1\" (its SubagentHandback call). Read it there; it is not repeated here.";
        var structured = JObject.FromObject(new { status = "completed", handback = "send", handbackReport = new { text = "完整的回報" }, content = new object[] { new { type = "text", text = pointer } } });
        ClaudeSubagentReportRules.Conclusion(structured, notified: null, pointer).Should().Be("完整的回報");
        structured.Remove("handbackReport");
        ClaudeSubagentReportRules.Conclusion(structured, "通知帶的回報", pointer).Should().Be("通知帶的回報");
        ClaudeSubagentReportRules.Conclusion(structured, null, pointer).Should().Be(pointer, "都沒有時照原文");
    }

    [Fact]
    public void 沒有結構化的內容時_文字去掉外框_縮排與結尾的內部資訊()
    {
        const string text = "  [Harness note, not part of the agent's report: x]\n[Subagent hand-back] The text below is … The report follows:\n  1. 甲\n    - 乙\n  \n  完\n"
                            + "agentId: a1 (use SendMessage with to: 'a1', summary: '<5-10 word recap>' to continue this agent)\n<usage>subagent_tokens: 32951\ntool_uses: 0\nduration_ms: 4309</usage>";
        ClaudeSubagentReportRules.Conclusion(null, null, text).Should().Be("1. 甲\n  - 乙\n\n完");
        ClaudeSubagentReportRules.Conclusion(null, null, "一般的文字").Should().Be("一般的文字");
        ClaudeSubagentReportRules.IsLaunched(null, Launched).Should().BeTrue();
        ClaudeSubagentReportRules.IsLaunched(JObject.Parse("""{"status":"completed"}"""), Launched).Should().BeFalse();
    }

    [Fact]
    public void 失敗的子代理照原文()
    {
        var parser = new ClaudeStreamParser();
        var done = ParseAll(parser, Agent("toolu_A"), ToolResult("toolu_A", "Agent type 'x' not found", null, isError: true)).OfType<AgentToolCompletedEvent>().Single();
        done.Status.Should().Be(AgentItemStatus.Failed);
        done.Output.Should().Be("Agent type 'x' not found");
    }

    [Fact]
    public void 續接時說沒做完的_交給中樞判斷()
    {
        var report = ParseAll(new ClaudeStreamParser(), Notified("toolu_old", "stopped", "Background agent didn't finish before the previous session ended", "unfinished_at_resume"))
            .OfType<AgentSubagentReportEvent>().Single();
        report.Unfinished.Should().BeTrue();
        report.ToolUseId.Should().Be("toolu_old");
        ParseAll(new ClaudeStreamParser(), Notified("toolu_old", "completed", "背景指令跑完")).OfType<AgentSubagentReportEvent>().Should().BeEmpty("不是在等結論的卡片");
    }

    private static string Bash(string id, string? parent) => Line(new
    {
        type = "assistant",
        message = new { id = "msg_" + id, content = new object[] { new { type = "tool_use", id, name = "Bash", input = new { command = "npm test", run_in_background = true } } } },
        parent_tool_use_id = parent,
    });

    private static string TaskLine(string subtype, string taskId, string toolUseId) => Line(new
    {
        type = "system", subtype, task_id = taskId, tool_use_id = toolUseId, task_type = "local_bash", description = "跑測試", is_backgrounded = true,
        status = subtype == "task_notification" ? "completed" : null, summary = subtype == "task_notification" ? "Background command \"跑測試\" completed (exit code 0)" : null,
    });

    [Fact]
    public void 背景指令_分得出是主對話還是子代理開的_換版接回之後也是()
    {
        var before = new ClaudeStreamParser();
        var started = ParseAll(before, Agent("toolu_A"), Bash("toolu_main", null), TaskLine("task_started", "m1", "toolu_main"),
                Bash("toolu_sub", "toolu_A"), TaskLine("task_started", "s1", "toolu_sub"), Bash("toolu_sub2", "toolu_A"), TaskLine("task_started", "s2", "toolu_sub2"))
            .OfType<AgentTaskLifecycleEvent>().ToList();
        started.Select(t => (t.TaskId, t.FromSubagent)).Should().Equal(("m1", false), ("s1", true), ("s2", true));
        ParseAll(before, TaskLine("task_notification", "s1", "toolu_sub"), TurnResult).OfType<AgentTaskLifecycleEvent>().Single().FromSubagent.Should().BeTrue();

        var checkpoint = JsonConvert.DeserializeObject<ClaudeParserCheckpoint>(JsonConvert.SerializeObject(before.ExportCheckpoint()))!;
        checkpoint.SubagentTasks.Should().Equal("s2");
        var after = ClaudeStreamParser.FromCheckpoint(checkpoint);
        ParseAll(after, TaskLine("task_notification", "s2", "toolu_sub2"), TaskLine("task_notification", "m1", "toolu_main"))
            .OfType<AgentTaskLifecycleEvent>().Select(t => (t.TaskId, t.FromSubagent)).Should().Equal(("s2", true), ("m1", false));
        ClaudeStreamParser.FromCheckpoint(JsonConvert.DeserializeObject<ClaudeParserCheckpoint>("""{"SubagentTasks":null}""")!).BackgroundTaskIds.Should().BeEmpty("舊版寫的沒有這一欄");
    }

    [Fact]
    public void 換版接回之後才結束_過程與結論照樣補得上()
    {
        var before = new ClaudeStreamParser();
        ParseAll(before, Agent("toolu_A"), Started("toolu_A", true), ToolResult("toolu_A", Launched, new { status = "async_launched", agentId = "a1" }), Says("toolu_A", "換版前"), TurnResult);
        var checkpoint = JsonConvert.DeserializeObject<ClaudeParserCheckpoint>(JsonConvert.SerializeObject(before.ExportCheckpoint()))!;

        var after = ClaudeStreamParser.FromCheckpoint(checkpoint);
        ParseAll(after, Says("toolu_A", "換版後"));
        ParseAll(after, Notified("toolu_A", "completed", "結論")).OfType<AgentSubagentReportEvent>().Single().Output
            .Should().Be("── 子代理執行紀錄（共 2 項步驟）──\n💬 換版前\n💬 換版後\n\n── 子代理結論 ──\n結論");
    }
}
