using Myriagent.Agents;
using Myriagent.Hub;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Agents;

/// <summary>
/// Claude CLI 2.1.333～2.1.337 的整合（2026-12-05；docs/protocol-notes.md「Claude：Bash 指令改了哪些檔案、啟動失敗的原因、自動模式沒辦法檢查的動作」）：
/// Bash 結果的 bashEditDiff、startup_failure_reason、permission_denials 的 auto_mode_unchecked、背景指令的時限。事件行取自 2.1.337 的實測
/// </summary>
public class ClaudeCli337RulesTests
{
    // ───── Bash 指令改了哪些檔案 ─────

    /// <summary>2.1.337 實測（sed -i 改一個檔，CLAUDE_CODE_BASH_EDIT_DIFF=1）：工具結果那一則</summary>
    private const string BashResultLine =
        """{"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_01HG","type":"tool_result","content":"","is_error":false}]},"parent_tool_use_id":null,"tool_use_result":{"stdout":"","stderr":"","interrupted":false,"isImage":false,"noOutputExpected":false,"bashEditDiff":{"files":[{"filePath":"C:\\Temp\\probe\\f.txt","hunks":[{"oldStart":1,"oldLines":3,"newStart":1,"newLines":3,"lines":["-alpha","+ALPHA"," BETA"," GAMMA"]}]}],"moreFiles":0,"changedFiles":["C:\\Temp\\probe\\f.txt"],"screened":false}},"tool_result_meta":[{"id":"toolu_01HG","permission_decision":{"decision":"accept","source":"config","reason_type":"mode"}}]}""";

    private static string ToolUse(string id, string name, string input)
        => $$"""{"type":"assistant","message":{"id":"msg_1","role":"assistant","content":[{"type":"tool_use","id":"{{id}}","name":"{{name}}","input":{{input}}}]},"parent_tool_use_id":null}""";

    private static List<string> Show(IEnumerable<AgentDiffLine>? lines) => lines?.Select(l => $"{l.T}:{l.S}").ToList() ?? new List<string>();

    [Fact]
    public void BashEditDiffOf_實測的一則_檔名標題加上各段()
    {
        var diff = ClaudeStreamRules.BashEditDiffOf(JObject.Parse(BashResultLine), "toolu_01HG", toolResultsInMessage: 1);

        Show(diff).Should().Equal(@"hunk:C:\Temp\probe\f.txt", "hunk:@@ -1,3 +1,3 @@", "del:alpha", "add:ALPHA", "ctx:BETA", "ctx:GAMMA");
    }

    [Fact]
    public void BashEditDiffOf_screened或外掛改寫過_只列檔名()
    {
        var root = JObject.Parse(BashResultLine);
        root["tool_use_result"]!["bashEditDiff"]!["screened"] = true;
        Show(ClaudeStreamRules.BashEditDiffOf(root, "toolu_01HG", 1)).Should().Equal(@"hunk:C:\Temp\probe\f.txt（內容沒有顯示）");

        root = JObject.Parse(BashResultLine);
        root["tool_result_meta"]![0]!["rewritten_by_plugin"] = true;
        Show(ClaudeStreamRules.BashEditDiffOf(root, "toolu_01HG", 1)).Should().Equal(@"hunk:C:\Temp\probe\f.txt（內容沒有顯示）");
    }

    [Fact]
    public void BashEditDiffOf_不是這個工具的_好幾個結果又沒有標明_沒有改檔_都不算()
    {
        var root = JObject.Parse(BashResultLine);
        ClaudeStreamRules.BashEditDiffOf(root, "toolu_other", 1).Should().BeNull("tool_result_meta 指明是別的工具");

        root.Remove("tool_result_meta");
        ClaudeStreamRules.BashEditDiffOf(root, "toolu_01HG", 2).Should().BeNull("同一則有兩個工具結果、不知道是誰的");
        ClaudeStreamRules.BashEditDiffOf(root, "toolu_01HG", 1).Should().NotBeNull("只有一個結果就是它的");

        var none = JObject.Parse("""{"type":"user","tool_use_result":{"stdout":"","bashEditDiff":{"files":[],"moreFiles":0,"changedFiles":[]}}}""");
        ClaudeStreamRules.BashEditDiffOf(none, "x", 1).Should().BeNull();
        ClaudeStreamRules.BashEditDiffOf(JObject.Parse("""{"type":"user","tool_use_result":"文字"}"""), "x", 1).Should().BeNull();
    }

    [Fact]
    public void BashEditDiffOf_沒附差異的檔案與沒列出的檔案數()
    {
        var root = JObject.Parse("""{"tool_use_result":{"bashEditDiff":{"files":[],"changedFiles":["C:\\a\\logo.png"],"moreFiles":3}}}""");

        Show(ClaudeStreamRules.BashEditDiffOf(root, "t", 1)).Should().Equal(@"hunk:C:\a\logo.png（沒有差異內容）", "hunk:⋯ 另外還改了 3 個檔案");
    }

    [Fact]
    public void 解析_Bash的結果帶差異_讀檔的不帶()
    {
        var parser = new ClaudeStreamParser();
        parser.Parse(ToolUse("toolu_01HG", "Bash", """{"command":"sed -i s/alpha/ALPHA/ f.txt"}"""));

        var done = parser.Parse(BashResultLine).Events.OfType<AgentToolCompletedEvent>().Single();

        done.Diff.Should().NotBeNull();
        DiffRules.Stats(done.Diff).Should().Be((1, 1));

        var other = new ClaudeStreamParser();
        other.Parse(ToolUse("toolu_01HG", "Read", """{"file_path":"C:\\Temp\\probe\\f.txt"}"""));
        other.Parse(BashResultLine).Events.OfType<AgentToolCompletedEvent>().Single().Diff.Should().BeNull("只有指令工具才看 bashEditDiff");
    }

    // ───── 啟動失敗的原因 ─────

    /// <summary>2.1.337 實測：--resume 一個不存在的 session（沒設 CLAUDE_CODE_STARTUP_FAILURE_RESULTS 也寫）</summary>
    private const string ResumeNotFoundLine =
        """{"type":"result","subtype":"error_during_execution","duration_ms":0,"is_error":true,"num_turns":0,"stop_reason":null,"session_id":"0b3c9d4e","total_cost_usd":0,"usage":{"input_tokens":0,"output_tokens":0},"modelUsage":{},"permission_denials":[],"errors":["No conversation found with session ID: 0b3c9d4e-1111-4222-8333-944455556666"],"startup_failure_reason":"resume_target_not_found","result_index":0}""";

    private static string StartupLine(string reason, string error)
        => new JObject
        {
            ["type"] = "result", ["subtype"] = "error_during_execution", ["is_error"] = true, ["num_turns"] = 0,
            ["permission_denials"] = new JArray(), ["errors"] = new JArray(error), ["startup_failure_reason"] = reason,
        }.ToString(Newtonsoft.Json.Formatting.None);

    [Fact]
    public void 啟動失敗_已知原因換成中文說明_原文接在後面()
    {
        var turn = new ClaudeStreamParser().Parse(ResumeNotFoundLine);

        turn.TurnCompleted!.Outcome.Should().Be(AgentTurnOutcome.Failed);
        turn.TurnCompleted.ErrorMessage.Should().Be("找不到要接續的 Claude 對話紀錄（可能被刪除或搬走了），這次沒有開始。\n\nNo conversation found with session ID: 0b3c9d4e-1111-4222-8333-944455556666");
        turn.Events.OfType<AgentTermsRequiredEvent>().Should().BeEmpty();
        turn.TurnCompleted.StartupFailure.Should().Be("resume_target_not_found");
    }

    [Fact]
    public void 啟動失敗_要在終端機回答使用條款_通知中樞()
    {
        var turn = new ClaudeStreamParser().Parse(StartupLine("consumer_terms_review_in_terminal",
            "Claude Code needs you to review the updated Consumer Terms. Run claude in a terminal to continue."));

        turn.TurnCompleted!.Outcome.Should().Be(AgentTurnOutcome.Failed);
        turn.TurnCompleted.ErrorMessage.Should().StartWith("這個 Claude 帳戶還沒回答 Anthropic 更新的使用條款").And.Contain("開終端機處理").And.EndWith("Run claude in a terminal to continue.");
        turn.Events.OfType<AgentTermsRequiredEvent>().Should().Equal(new AgentTermsRequiredEvent(ClaudeTermsAction.Terminal, null));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("resume_target_not_found", true)]
    [InlineData("consumer_terms_review_in_terminal", false)]
    [InlineData("consumer_terms_accept_on_web", false)]
    [InlineData("cwd_unavailable", false)]
    [InlineData("new_reason_2099", false)]
    public void 續接的程序沒開始就失敗_只有找不到對話或沒說原因的才改開新對話(string? reason, bool fresh)
        => ClaudeStartupFailureRules.AllowsFreshSession(reason).Should().Be(fresh);

    [Fact]
    public void 啟動失敗_要到網頁同意_帶網址_網址自成一段()
    {
        var turn = new ClaudeStreamParser().Parse(StartupLine("consumer_terms_accept_on_web",
            "We've updated our Consumer Terms. Accept them on claude.ai to continue: https://claude.ai/settings/terms."));

        var terms = turn.Events.OfType<AgentTermsRequiredEvent>().Single();
        terms.Should().Be(new AgentTermsRequiredEvent(ClaudeTermsAction.Web, "https://claude.ai/settings/terms"));
        turn.TurnCompleted!.ErrorMessage.Should().Contain("同意之後再送一次。\n\nhttps://claude.ai/settings/terms\n\n");
    }

    [Fact]
    public void 啟動失敗_不認得的原因只有原文_一般的失敗不算()
    {
        ClaudeStartupFailureRules.Of(JObject.Parse(StartupLine("new_reason_2099", "Something new.")))!.Message
            .Should().Be("Claude 拒絕開始（new_reason_2099）：Something new.");
        ClaudeStartupFailureRules.Of(JObject.Parse("""{"type":"result","subtype":"error_during_execution","is_error":true,"errors":["boom"]}""")).Should().BeNull();
        ClaudeStartupFailureRules.Of(null).Should().BeNull();
    }

    [Theory]
    [InlineData("Accept on claude.ai: https://claude.ai/settings/terms.", "https://claude.ai/settings/terms")]
    [InlineData("see https://www.anthropic.com/legal/terms) or https://claude.ai/x", "https://www.anthropic.com/legal/terms")]
    [InlineData("go to https://evil.example/claude.ai and https://claude.com/terms", "https://claude.com/terms")]
    [InlineData("http://claude.ai/terms only", null)]
    [InlineData("https://claude.ai.evil.example/terms", null)]
    [InlineData(null, null)]
    public void 同意網址_只收claude與anthropic的https(string? text, string? expected)
        => ClaudeStartupFailureRules.TermsUrl(text).Should().Be(expected);

    // ───── 自動模式沒辦法檢查的動作 ─────

    private static string UncheckedResult(bool isError, string kind = "no_verdict", bool marker = true)
    {
        var result = new JObject
        {
            ["type"] = "result", ["subtype"] = "success", ["is_error"] = isError, ["result"] = "我已經改好設定檔。",
            ["permission_denials"] = new JArray(
                new JObject { ["tool_name"] = "Bash", ["tool_use_id"] = "t1", ["tool_input"] = new JObject { ["command"] = "npm install\nnpm test" }, ["auto_mode_unchecked"] = kind },
                new JObject { ["tool_name"] = "Bash", ["tool_use_id"] = "t2", ["tool_input"] = new JObject { ["command"] = "npm install" }, ["auto_mode_unchecked"] = kind },
                new JObject { ["tool_name"] = "Write", ["tool_use_id"] = "t3", ["tool_input"] = new JObject { ["file_path"] = @"C:\repo\a.json" } },
                new JObject { ["tool_name"] = "WebFetch", ["tool_use_id"] = "t4", ["tool_input"] = new JObject { ["url"] = "https://example.com/" }, ["auto_mode_unchecked"] = kind }),
        };
        if (isError && marker)
            result["errors"] = new JArray("Auto mode could not check some actions Claude tried, so they did not run: Bash (2 calls), WebFetch. To run them, try again or use another permission mode. [auto_mode_unchecked]");
        return result.ToString(Newtonsoft.Json.Formatting.None);
    }

    [Fact]
    public void 自動模式沒辦法檢查_CLI標成錯誤的照樣算完成_提示列出沒執行的動作()
    {
        var turn = new ClaudeStreamParser().Parse(UncheckedResult(isError: true));

        turn.TurnCompleted!.Outcome.Should().Be(AgentTurnOutcome.Completed);
        turn.TurnCompleted.ErrorMessage.Should().BeNull("最後的回覆不能當成錯誤訊息");
        turn.Events.OfType<AgentNoticeEvent>().Single().Should().Be(new AgentNoticeEvent(
            "自動模式沒辦法檢查 Claude 想做的動作（安全檢查這次沒有給出判斷，可能是檢查服務暫時故障），下面的動作沒有執行。這不是判斷成不安全；要執行的話按「重試」，或換別的權限模式："
            + "\n\n```text\nBash：npm install\nnpm test\nBash：npm install\nWebFetch：https://example.com/\n```", IsError: false, AgentNoticeKind.AutoUnchecked));
    }

    [Fact]
    public void 自動模式沒辦法檢查_app關掉CLI的錯誤標記時_同樣列出_這個工作階段做不了的叫人換模式()
    {
        var turn = new ClaudeStreamParser().Parse(UncheckedResult(isError: false, kind: "no_check_in_session"));

        turn.TurnCompleted!.Outcome.Should().Be(AgentTurnOutcome.Completed);
        var notice = turn.Events.OfType<AgentNoticeEvent>().Single();
        notice.Message.Should().Contain("這個工作階段做不了安全檢查").And.Contain("要執行的話請換別的權限模式（重試也一樣）");
        notice.Kind.Should().BeNull("重試也一樣：不給按鈕");
    }

    [Fact]
    public void 自動模式沒辦法檢查_真的錯誤沒有標記_照樣是失敗()
    {
        var turn = new ClaudeStreamParser().Parse(UncheckedResult(isError: true, marker: false));

        turn.TurnCompleted!.Outcome.Should().Be(AgentTurnOutcome.Failed, "is_error 不是自動模式造成的（例如 API 錯誤）");
        ClaudeStreamRules.IsAutoModeUncheckedOnly(JObject.Parse(UncheckedResult(isError: true))).Should().BeTrue();
        ClaudeStreamRules.AutoModeUncheckedNotice(JObject.Parse("""{"type":"result","permission_denials":[{"tool_name":"Bash","tool_input":{}}]}""")).Should().BeNull("一般的拒絕不算");
    }

    [Fact]
    public void 沒執行的動作_超過五項只列五項_太長的指令截短_同一個動作只列一次()
    {
        var denials = new JArray(Enumerable.Range(1, 7).Select(i =>
            new JObject { ["tool_name"] = "Bash", ["tool_input"] = new JObject { ["command"] = $"step{i} " + new string('x', i == 1 ? 3000 : 1) }, ["auto_mode_unchecked"] = "no_verdict" }));
        denials.Add(denials[1].DeepClone());

        var notice = ClaudeStreamRules.AutoModeUncheckedNotice(new JObject { ["permission_denials"] = denials })!;

        notice.Message.Should().Contain("Bash：step1 " + new string('x', AutoBlockedRules.MaxActionLength - 6) + "…（太長，只列到這裡）\n")
            .And.Contain("\nBash：step2 x（2 次）\n").And.Contain("\nBash：step5 x\n…等 7 項\n```").And.NotContain("step6");
    }

    /// <summary>只帶 permission_denials 的 result：每項是（tool_use_id, 指令, auto_mode_unchecked 的值；null＝已重試過、欄位不在了）</summary>
    private static string DenialsResult(params (string Id, string Command, string? Kind)[] denials)
    {
        var list = new JArray();
        foreach (var (id, command, kind) in denials)
        {
            var denial = new JObject { ["tool_name"] = "Bash", ["tool_use_id"] = id, ["tool_input"] = new JObject { ["command"] = command } };
            if (kind != null)
                denial["auto_mode_unchecked"] = kind;
            list.Add(denial);
        }
        return new JObject { ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = "做完了。", ["permission_denials"] = list }
            .ToString(Newtonsoft.Json.Formatting.None);
    }

    [Fact]
    public void 自動模式沒辦法檢查_之後幾輪的result還帶著同一個動作_只提示一次_新的動作只提示新的()
    {
        // 沒執行的一個指令，之後 CLI 自己開的每一輪（背景工作回報）的 result 都還帶著它：不去重的話同一則提示每一輪出現一次
        var parser = new ClaudeStreamParser();
        var first = DenialsResult(("toolu_1", "wc -c README.md", "no_verdict"));

        parser.Parse(first).Events.OfType<AgentNoticeEvent>().Should().ContainSingle().Which.Message.Should().Contain("Bash：wc -c README.md");
        parser.Parse(first).Events.OfType<AgentNoticeEvent>().Should().BeEmpty("同一個 tool_use_id 提示過了");
        parser.Parse(first).TurnCompleted!.Outcome.Should().Be(AgentTurnOutcome.Completed);

        var second = parser.Parse(DenialsResult(("toolu_1", "wc -c README.md", "no_verdict"), ("toolu_2", "wc -c README.md", "no_verdict"), ("toolu_3", "npm test", "no_verdict")));
        second.Events.OfType<AgentNoticeEvent>().Should().ContainSingle().Which.Message
            .Should().Contain("```text\nBash：wc -c README.md\nBash：npm test\n```", "同一個指令再被擋一次是新的 tool_use_id，照樣提示；舊的那次不算進來");

        parser.Parse(DenialsResult(("toolu_1", "wc -c README.md", null), ("toolu_3", "npm test", "no_verdict"))).Events.OfType<AgentNoticeEvent>().Should().BeEmpty();
    }

    [Fact]
    public void 自動模式沒辦法檢查_提示過的動作進檢查點_接回的解析器不再提示()
    {
        var parser = new ClaudeStreamParser();
        parser.Parse(DenialsResult(("toolu_1", "wc -c README.md", "no_verdict"))).Events.OfType<AgentNoticeEvent>().Should().ContainSingle();

        var checkpoint = Newtonsoft.Json.JsonConvert.DeserializeObject<ClaudeParserCheckpoint>(Newtonsoft.Json.JsonConvert.SerializeObject(parser.ExportCheckpoint()))!;
        checkpoint.UncheckedReported.Should().Equal("toolu_1");
        var restored = ClaudeStreamParser.FromCheckpoint(checkpoint);

        restored.Parse(DenialsResult(("toolu_1", "wc -c README.md", "no_verdict"))).Events.OfType<AgentNoticeEvent>().Should().BeEmpty();
        restored.Parse(DenialsResult(("toolu_1", "wc -c README.md", "no_verdict"), ("toolu_9", "git push", "no_verdict")))
            .Events.OfType<AgentNoticeEvent>().Should().ContainSingle().Which.Message.Should().Contain("git push").And.NotContain("README");
        // 上一版寫的檢查點沒有這個欄位
        ClaudeStreamParser.FromCheckpoint(Newtonsoft.Json.JsonConvert.DeserializeObject<ClaudeParserCheckpoint>("""{"UncheckedReported":null}""")!)
            .Parse(DenialsResult(("toolu_1", "wc -c README.md", "no_verdict"))).Events.OfType<AgentNoticeEvent>().Should().ContainSingle();
    }

    [Fact]
    public void 自動模式沒辦法檢查_記住的動作有上限_沒帶id的以工具與參數分辨()
    {
        var parser = new ClaudeStreamParser();
        for (int i = 0; i <= ClaudeStreamParser.MaxUncheckedRemembered; i++)
            parser.Parse(DenialsResult(($"toolu_{i}", "npm test", "no_verdict"))).Events.OfType<AgentNoticeEvent>().Should().ContainSingle();

        parser.ExportCheckpoint().UncheckedReported.Should().HaveCount(ClaudeStreamParser.MaxUncheckedRemembered).And.NotContain("toolu_0");

        var a = new JObject { ["tool_name"] = "Bash", ["tool_input"] = new JObject { ["command"] = "a" }, ["auto_mode_unchecked"] = "no_verdict" };
        var b = new JObject { ["tool_name"] = "Bash", ["tool_input"] = new JObject { ["command"] = "b" }, ["auto_mode_unchecked"] = "no_verdict" };
        ClaudeStreamRules.UncheckedActionKey(a).Should().NotBe(ClaudeStreamRules.UncheckedActionKey(b));
        ClaudeStreamRules.UncheckedActionKey((JObject)a.DeepClone()).Should().Be(ClaudeStreamRules.UncheckedActionKey(a));
        ClaudeStreamRules.UncheckedActionKey(new JObject { ["tool_use_id"] = "toolu_x", ["tool_name"] = "Bash" }).Should().Be("toolu_x");
    }

    [Fact]
    public void 自動模式沒辦法檢查_沒有人可以問的_另一種說法_混著別種時照原本的()
    {
        var parser = new ClaudeStreamParser();

        parser.Parse(DenialsResult(("toolu_1", "git push", "nobody_to_ask"))).Events.OfType<AgentNoticeEvent>().Single().Should().Be(new AgentNoticeEvent(
            "Claude 想做的動作要有人核准，當時卻沒有人可以問，下面的動作沒有執行。這不是判斷成不安全；要執行的話按「重試」：\n\n```text\nBash：git push\n```", IsError: false, AgentNoticeKind.AutoUnchecked));
        parser.Parse(DenialsResult(("toolu_2", "git push", "nobody_to_ask"), ("toolu_3", "npm test", "no_verdict"))).Events.OfType<AgentNoticeEvent>().Single().Message
            .Should().StartWith("自動模式沒辦法檢查 Claude 想做的動作（安全檢查這次沒有給出判斷");
    }

    // ───── 給人看的 stderr ─────

    /// <summary>2.1.352 實測的那一行（工作資料夾沒被信任、專案設定有 allow 規則時每個程序都印）</summary>
    private const string UntrustedWarning =
        "Ignoring 121 permissions.allow entries from .claude/settings.json and .claude/settings.local.json: this workspace has not been trusted. "
        + "Run Claude Code interactively here once and accept the trust dialog, or set projects[\"C:/repo/demo\"].hasTrustDialogAccepted: true in C:\\Users\\me\\.claude.json.";

    [Fact]
    public void 給人看的stderr_拿掉工作區沒被信任的警告_其他行照留()
    {
        static string Show(int maxChars, params string[] lines) => AgentProcess.StderrTailOf(lines, maxChars, ClaudeStreamRules.IsStderrForDisplay);

        Show(600, UntrustedWarning).Should().BeEmpty("這一行和程序為什麼結束無關，不接在錯誤後面");
        Show(600, UntrustedWarning, "Error: No conversation found with session ID: abc").Should().Be("Error: No conversation found with session ID: abc");
        Show(600, "first line", UntrustedWarning, "last line").Should().Be("first line\nlast line");
        Show(600, "Ignoring unknown flag --x").Should().Be("Ignoring unknown flag --x", "只認那一行，別的警告照留");
        // 截長度在挑行之後：不管切在那一行的哪裡（例如正好切在 hasTrustDialogAccepted 中間）都不會剩半句
        for (var max = 5; max < UntrustedWarning.Length + 10; max++)
            Show(max, UntrustedWarning, "boom").Should().Be("boom");
        Show(4, "abcdef").Should().Be("…cdef");
        AgentProcess.StderrTailOf([UntrustedWarning, "boom"], 1500, null).Should().Be(UntrustedWarning + "\nboom", "給程式判斷的尾段照原樣");
    }

    // ───── 環境變數 ─────

    [Fact]
    public void 環境變數_啟動失敗一律有原因_不標自動模式的錯誤_背景指令兩小時()
    {
        var env = ClaudeStreamRules.BuildEnvironmentOverrides(null);

        env["CLAUDE_CODE_STARTUP_FAILURE_RESULTS"].Should().Be("1");
        env["CLAUDE_CODE_DISABLE_UNCHECKED_ACTIONS_ERROR"].Should().Be("1");
        env["BASH_DEFAULT_BACKGROUND_TIMEOUT_MS"].Should().Be("7200000", "CLI 的背景上限是 2 小時");
        env.Should().NotContainKey("CLAUDE_CODE_BASH_EDIT_DIFF", "不強制算差異：大的 repo 每個指令都會變慢，交給 CLI 自己判斷");
    }
}
