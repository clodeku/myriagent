using System.Text;
using Myriagent.Agents;
using Myriagent.Hub;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 留守的程序的純規則（2026-12-06 使用者要求：換帳戶、換模型時原本的工作連背景工作都要繼續）：結束的狀態、清單的比對、輸出檔的解碼、
/// 給使用者的提示與給代理的文字、標頭的標記
/// </summary>
public sealed class CarriedWorkRulesTests
{
    private static readonly AgentBackgroundTool Test = new("執行指令", "bash", "npm test", null, TaskId: "b1", StopId: "b1");
    private static readonly AgentBackgroundTool Scan = new("子代理", "agent", "掃描競業\n第二行", null, StopId: "a1");

    [Fact]
    public void 結束的狀態_Claude的字串與Codex的工具卡狀態()
    {
        CarriedWorkRules.OutcomeOf("completed").Should().Be(CarriedOutcome.Completed);
        CarriedWorkRules.OutcomeOf("failed").Should().Be(CarriedOutcome.Failed);
        CarriedWorkRules.OutcomeOf("stopped").Should().Be(CarriedOutcome.Stopped);
        CarriedWorkRules.OutcomeOf("killed").Should().Be(CarriedOutcome.Stopped);
        CarriedWorkRules.OutcomeOf((string?)null).Should().Be(CarriedOutcome.Completed, "不認得的當成做完了（摘要會說明）");

        CarriedWorkRules.OutcomeOf(AgentItemStatus.Done).Should().Be(CarriedOutcome.Completed);
        CarriedWorkRules.OutcomeOf(AgentItemStatus.Failed).Should().Be(CarriedOutcome.Failed);
        CarriedWorkRules.OutcomeOf(AgentItemStatus.Declined).Should().Be(CarriedOutcome.Failed);
        CarriedWorkRules.OutcomeOf(AgentItemStatus.Cancelled).Should().Be(CarriedOutcome.Stopped);

        foreach (var outcome in Enum.GetValues<CarriedOutcome>())
            CarriedWorkRules.OutcomeText(outcome).Should().NotBeNullOrEmpty();
        var unknown = () => CarriedWorkRules.OutcomeText((CarriedOutcome)99);
        unknown.Should().Throw<ArgumentOutOfRangeException>("新的結果要明確決定怎麼寫");
    }

    [Fact]
    public void 標題_工具名稱加一行摘要_沒有摘要只有名稱()
    {
        CarriedWorkRules.Label(Test).Should().Be("執行指令：npm test");
        CarriedWorkRules.Label(Scan).Should().Be("子代理：掃描競業", "摘要只取第一行");
        CarriedWorkRules.Label(new AgentBackgroundTool("子代理", "agent", null, null)).Should().Be("子代理");
        CarriedWorkRules.Label(new AgentBackgroundTool(" ", null, " ", null)).Should().Be("工具");
    }

    [Fact]
    public void 清單的比對_上次有這次沒有的_一樣的工具各對各的()
    {
        var twin = Test with { };
        CarriedWorkRules.Ended([Test, Scan], [Scan]).Should().Equal(Test);
        CarriedWorkRules.Ended([Test, Scan], [Test, Scan]).Should().BeEmpty();
        CarriedWorkRules.Ended([Test, twin, Scan], [Test]).Should().Equal(twin, Scan);
        CarriedWorkRules.Ended([], [Test]).Should().BeEmpty("新開始的不算結束");
        CarriedWorkRules.Ended([Test], []).Should().Equal(Test);
    }

    [Fact]
    public void 輸出檔的解碼_UTF8_切在字元中間_主控台字碼頁_只讀尾端時丟掉不完整的第一行()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var big5 = Encoding.GetEncoding(950);

        CarriedWorkRules.DecodeTail(Encoding.UTF8.GetBytes("第一行\r\n第二行\r\n"), truncated: false, big5).Should().Be("第一行\n第二行");
        // Claude 背景指令的輸出是主控台的字碼頁（繁中 Windows 是 Big5），不是 UTF-8
        CarriedWorkRules.DecodeTail(big5.GetBytes("回覆自 127.0.0.1: 位元組=32\r\n"), truncated: false, big5).Should().Be("回覆自 127.0.0.1: 位元組=32");
        // 只讀了尾端：開頭可能切在多位元組字元中間、第一行不完整
        var utf8 = Encoding.UTF8.GetBytes("前面被切掉的一行\n完整的一行\n最後一行");
        CarriedWorkRules.DecodeTail(utf8[1..], truncated: true, big5).Should().Be("完整的一行\n最後一行");
        CarriedWorkRules.DecodeTail(Encoding.UTF8.GetBytes("只有一行沒有換行"), truncated: true, big5).Should().Be("只有一行沒有換行", "沒有別的行可以留時不丟");
        CarriedWorkRules.DecodeTail(Encoding.UTF8.GetBytes("a\0b\r\n"), truncated: false, null).Should().Be("ab");

        CarriedWorkRules.DecodeTail(null, false, big5).Should().BeNull();
        CarriedWorkRules.DecodeTail([], false, big5).Should().BeNull();
        CarriedWorkRules.DecodeTail(Encoding.UTF8.GetBytes(" \r\n\t\n"), false, big5).Should().BeNull("只有空白當成沒有輸出");
        // 沒有字碼頁可用也不丟例外
        CarriedWorkRules.DecodeTail([0xA6, 0x5E], truncated: false, fallback: null).Should().NotBeNull();
    }

    [Fact]
    public void 截短_輸出留尾端_摘要留開頭()
    {
        CarriedWorkRules.ClipTail("abcdef", 4).Should().Be("…cdef");
        CarriedWorkRules.ClipTail("abcd", 4).Should().Be("abcd");
        CarriedWorkRules.ClipTail("", 4).Should().BeNull();
        CarriedWorkRules.ClipTail(null, 4).Should().BeNull();

        CarriedWorkRules.ClipHead("  abcdef  ", 4).Should().Be("abcd…（太長，後面省略）");
        CarriedWorkRules.ClipHead(" abcd ", 4).Should().Be("abcd");
        CarriedWorkRules.ClipHead("   ", 4).Should().BeNull();
        CarriedWorkRules.ClipHead(null, 4).Should().BeNull();
    }

    [Fact]
    public void 給使用者的提示_換帳戶_結果_沒有自動接續_跟著停了_自動拒絕()
    {
        CarriedWorkRules.SwitchedNotice("Claude 主帳戶", "Claude 副帳戶", 2).Should().Be(
            "已從「Claude 主帳戶」改用「Claude 副帳戶」繼續；2 個背景工作留在原本的程序繼續執行（仍用「Claude 主帳戶」的額度），"
            + "結束時把結果交給「Claude 副帳戶」的代理。下一則訊息會附上先前對話的節錄，讓代理了解前情。");
        CarriedWorkRules.SwitchedNotice(null, "B", 1).Should().StartWith("已從「原帳戶」改用「B」繼續；背景工作留在原本的程序繼續執行（仍用「原帳戶」的額度）");
        CarriedWorkRules.KeptSentence("A", null, 0).Should().Be("背景工作留在原本的程序繼續執行（仍用「A」的額度），結束時把結果交給代理。");

        var results = new List<CarriedResult>
        {
            new("執行指令：npm test", CarriedOutcome.Completed),
            new("子代理：掃描競業", CarriedOutcome.Failed),
        };
        CarriedWorkRules.ResultsNotice(results).Should().Be("背景工作已結束：執行指令：npm test（已完成）、子代理：掃描競業（失敗），代理接著處理。");
        CarriedWorkRules.AttachedNotice(results).Should().Be("背景工作已結束：執行指令：npm test（已完成）、子代理：掃描競業（失敗），結果已附在這則訊息交給代理。");
        CarriedWorkRules.NotContinuedNotice(results, queuePaused: true).Should()
            .Be("背景工作已結束：執行指令：npm test（已完成）、子代理：掃描競業（失敗）。排隊的訊息暫停中，這次沒有讓代理自動接著處理；結果會附在下一則送出的訊息交給代理。");
        CarriedWorkRules.NotContinuedNotice(results, queuePaused: false).Should()
            .Contain($"代理在 1 小時內已經自動接著處理 {BackgroundWorkRules.MaxAutoContinues} 次").And.EndWith("結果會附在你的下一則訊息交給代理。");
        var many = Enumerable.Range(1, BackgroundWorkRules.MaxTasks + 2).Select(i => new CarriedResult("指令 " + i, CarriedOutcome.Completed)).ToList();
        CarriedWorkRules.ResultsNotice(many).Should().Contain($" 等 {many.Count} 個").And.NotContain("指令 " + many.Count + "（", "列不下的只寫總數");

        CarriedWorkRules.LostNotice(["執行指令：npm test"], 2, "原本的程序意外結束").Should().Be("原本的程序意外結束，2 個背景工作跟著停了：執行指令：npm test 等。");
        CarriedWorkRules.LostNotice([], 1, "帳戶「A」已移除").Should().Be("帳戶「A」已移除，背景工作跟著停了。");

        CarriedWorkRules.DeclinedRequestNotice("Bash：rm -rf build\n第二行").Should()
            .Be("原本的程序裡的背景工作要求核准「Bash：rm -rf build」：這個程序只留著把背景工作跑完，沒辦法等你回應，已自動拒絕。");
        CarriedWorkRules.DeclinedRequestNotice(null).Should().StartWith("原本的程序裡的背景工作要求核准：");
    }

    [Fact]
    public void 給代理的說明_還在原本的程序裡跑_不要重跑也不必等()
    {
        var brief = CarriedWorkRules.KeptBrief([Test, Scan], 3);

        brief.Should().StartWith("\n\n（系統說明，不是使用者說的：換帳戶之前由原本的代理在背景開始的 3 個工作沒有停，還在原本的程序裡執行：`執行指令：npm test`、`子代理：掃描競業` 等。");
        brief.Should().Contain("你查不到它們的狀態、也停不了").And.Contain("不要重新執行它們，也不必等").And.EndWith("）");
        CarriedWorkRules.KeptBrief([], 0).Should().Contain("開始的 1 個工作沒有停，還在原本的程序裡執行。", "對不到工具時只寫數量");
    }

    [Fact]
    public void 給代理的結果_摘要_子代理的回報_輸出尾端_輸出檔_結果不明_還在跑的()
    {
        var results = new List<CarriedResult>
        {
            new("執行指令：npm test", CarriedOutcome.Failed, Summary: "Background command \"npm test\" failed with exit code 1", Output: "FAIL a.test.js\n1 failed",
                OutputFile: @"C:\tmp\tasks\b1.output"),
            new("子代理：掃描競業", CarriedOutcome.Completed, Summary: "子代理完成：\n共三家", SummaryIsReport: true),
            new("執行指令：deploy", CarriedOutcome.Lost, Why: "原本的程序意外結束"),
            new("執行指令：sleep 600", CarriedOutcome.Stopped, Why: "使用者按了停止", Quiet: true),
        };

        var text = CarriedWorkRules.ResultsText(results, ["執行指令：npm run e2e"]);

        var lines = text.Split('\n');
        lines[0].Should().Be("（系統通知，不是使用者送的訊息：換帳戶之前由原本的代理在背景開始的工作結束了。它們在原本的程序裡執行，結果由 app 轉交給你。）");
        text.Should().Contain("1. 執行指令：npm test——失敗\n   摘要：Background command \"npm test\" failed with exit code 1\n   輸出（尾端）：\n```\nFAIL a.test.js\n1 failed\n```\n   完整輸出檔：C:\\tmp\\tasks\\b1.output");
        text.Should().Contain("2. 子代理：掃描競業——已完成\n   它的回報：\n```\n子代理完成：\n共三家\n```");
        text.Should().Contain("3. 執行指令：deploy——被中斷（原本的程序意外結束）\n   結果不明：要用到它的結果時先確認它做到哪裡，需要就重新執行。");
        text.Should().Contain("4. 執行指令：sleep 600——已停止（使用者按了停止）");
        text.Should().Contain("還在原本的程序裡執行：`執行指令：npm run e2e`（結束時會再通知你，不必等、不要重新執行）。");
        lines[^1].Should().Be("請依這些結果接著完成原本的工作；如果不需要再做什麼，簡短說明結果即可。");

        var appendix = CarriedWorkRules.ResultsAppendix(results, []);
        appendix.Should().StartWith("\n\n（系統通知，不是使用者說的：").And.Contain("1. 執行指令：npm test——失敗");
        appendix.Should().NotContain("還在原本的程序裡執行").And.NotContain("請依這些結果接著完成", "使用者的話在前面，這一段只是補充");
    }

    [Fact]
    public void 給代理的結果_內容有圍欄時用更長的_合計太長後面的只留標題與輸出檔()
    {
        var fenced = CarriedWorkRules.ResultsText([new("執行指令：cat a.md", CarriedOutcome.Completed, Output: "```js\nx\n```")], []);
        fenced.Should().Contain("````\n```js\nx\n```\n````");

        var big = new string('x', CarriedWorkRules.MaxOutputChars);
        var many = Enumerable.Range(1, 10).Select(i => new CarriedResult("指令 " + i, CarriedOutcome.Completed, Summary: "摘要 " + i, Output: big, OutputFile: $@"C:\out\{i}.txt")).ToList();
        var text = CarriedWorkRules.ResultsText(many, []);
        text.Should().Contain("10. 指令 10——已完成\n   完整輸出檔：C:\\out\\10.txt", "超過合計上限的只留標題與輸出檔（代理要看可以自己讀）");
        text.Should().NotContain("摘要 10");
        text.Should().Contain("摘要 1\n");
        text.Length.Should().BeLessThan(CarriedWorkRules.MaxResultsChars + 2 * CarriedWorkRules.MaxOutputChars + 2000);

        // 單一個太長的輸出只留尾端
        var huge = CarriedWorkRules.ResultsText([new("指令", CarriedOutcome.Completed, Output: new string('a', 10) + new string('b', CarriedWorkRules.MaxOutputChars))], []);
        huge.Should().Contain("…" + new string('b', 20)).And.NotContain("aaaa");
    }

    [Fact]
    public void 標頭的標記_留守的工作帶原帳戶名稱_目前的程序也有同一個的不標()
    {
        var view = BackgroundWorkRules.View(3, [Test, Scan, new AgentBackgroundTool("執行指令", "bash", "npm run lint", null)])!;
        var keys = new Dictionary<string, string>
        {
            [BackgroundTaskDetailRules.Key(Test)] = "Claude 主帳戶",
            [BackgroundTaskDetailRules.Key(Scan)] = "Claude 主帳戶",
        };

        CarriedWorkRules.MarkCarried(view, keys, new HashSet<string> { BackgroundTaskDetailRules.Key(Scan) });

        var tasks = view["tasks"]!.Cast<JObject>().ToList();
        tasks[0].Value<string>("carried").Should().Be("Claude 主帳戶");
        tasks[1]["carried"].Should().BeNull("目前的程序也有同一個說明的工作：那一列代表兩邊的");
        tasks[2]["carried"].Should().BeNull();
        var none = () => CarriedWorkRules.MarkCarried(null, keys, new HashSet<string>());
        none.Should().NotThrow();
    }
}
