using Myriagent.Diagnostics;

namespace Myriagent.Tests.Diagnostics;

/// <summary>使用問題記錄的格式、合併、報告與 GitHub 新議題的網址（桌面與 Hub 共用）</summary>
public sealed class ProblemLogRulesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 9, 0, 0, TimeSpan.FromHours(8));

    private static ProblemEntry Entry(string message, int minutes = 0, string kind = ProblemKinds.Error, int count = 1, string version = "0.2.1", string? detail = null, params string[] steps) =>
        new(T0.AddMinutes(minutes), version, kind, message, detail, count, steps);

    [Fact]
    public void 一行寫出去讀得回來()
    {
        var entry = Entry("寫不進「…」", 3, ProblemKinds.Shown, 4, detail: "第一行\n第二行", steps: ["open", "send"]);
        var line = ProblemLogRules.ToLine(entry);
        line.Should().NotContain("\n");
        ProblemLogRules.Parse(line).Should().BeEquivalentTo(entry);

        var plain = Entry("x");
        ProblemLogRules.ToLine(plain).Should().NotContain("count").And.NotContain("steps").And.NotContain("detail");
        ProblemLogRules.Parse(ProblemLogRules.ToLine(plain))!.Count.Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{\"t\":\"2026-12-27T09:00:00+08:00\",\"kind\":\"err")]
    [InlineData("[1,2]")]
    [InlineData("{\"kind\":\"error\",\"message\":\"沒有時間\"}")]
    [InlineData("{\"t\":\"2026-12-27T09:00:00+08:00\",\"kind\":1,\"message\":\"種類不是字串\"}")]
    public void 讀不懂的行略過(string? line) => ProblemLogRules.Parse(line).Should().BeNull();

    [Fact]
    public void 同一個問題合成一筆_數字與識別碼不同算同一個()
    {
        var groups = ProblemLogRules.Group(
        [
            Entry("逾時 30 秒", 10, count: 2, version: "0.2.2", detail: "堆疊二", steps: ["open"]),
            Entry("逾時 5 秒", 0, version: "0.2.1", detail: "堆疊一", steps: ["send"]),
            Entry("別的問題", 5),
            Entry("逾時 99 秒", 20, version: "0.2.2"),
            Entry("逾時 5 秒", 1, ProblemKinds.Warning),
        ]);
        groups.Should().HaveCount(3);
        groups[0].Should().BeEquivalentTo(new ProblemGroup(ProblemKinds.Error, "逾時 99 秒", "堆疊二", 4, T0, T0.AddMinutes(20), ["0.2.2", "0.2.1"], ["open"]), "說明取最近的，細節與操作取最近一次有的");
        groups.Select(g => g.LastAt).Should().BeInDescendingOrder();
    }

    [Fact]
    public void 種類太多時不無限長大()
    {
        var names = Enumerable.Range(0, ProblemLogRules.MaxGroups + 50).Select(i => Entry(Name(i)));
        ProblemLogRules.Group(names).Should().HaveCount(ProblemLogRules.MaxGroups);
        var many = Enumerable.Range(0, ProblemLogRules.MaxGroups * 3).Select(i => Entry(Name(i), i));
        var kept = ProblemLogRules.Group(many);
        kept.Should().HaveCount(ProblemLogRules.MaxGroups);
        kept[0].LastAt.Should().Be(T0.AddMinutes(ProblemLogRules.MaxGroups * 3 - 1), "滿了丟掉的是最久沒發生的，不是最新的");
        kept[^1].LastAt.Should().Be(T0.AddMinutes(ProblemLogRules.MaxGroups * 2));

        // 每個 i 一個名稱，等長（鍵只看前 200 個字）、不含數字與十六進位的字母（那些會被當成同一個問題）
        static string Name(int i) => "問題" + string.Concat(new[] { i / 6859 % 19, i / 361 % 19, i / 19 % 19, i % 19 }.Select(d => (char)('g' + d)));
    }

    [Theory]
    [InlineData("send", true)]
    [InlineData("visible", false)]
    [InlineData("problems", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("rm -rf /", false)]
    [InlineData("這是內容", false)]
    public void 只有使用者的操作算一步(string? command, bool expected) => ProblemLogRules.IsStep(command).Should().Be(expected);

    [Fact]
    public void 說明截短不切斷字_控制字元去掉()
    {
        ProblemLogRules.Clean("a\r\nb\u0007c", 10).Should().Be("a b c");
        ProblemLogRules.Clean("a\r\nb", 10, multiline: true).Should().Be("a\nb");
        ProblemLogRules.Clean("ab\U0001F600", 3).Should().Be("ab…", "代理字元不切成一半");
        ProblemLogRules.Clean("  ", 3).Should().BeEmpty();
    }

    [Fact]
    public void 報告先列要緊的_寫明有沒有遮蔽()
    {
        var redactor = new ProblemRedactor([], ["工作用帳戶"]);
        var groups = ProblemLogRules.Group([Entry("警告", 30, ProblemKinds.Warning), Entry("工作用帳戶 當掉", 0, ProblemKinds.Crash, 2, detail: "一\n二", steps: ["open", "open", "send"])]);
        var text = ProblemLogRules.Report("標題", [("版本", "0.2.1")], groups, T0, redactor);
        text.Should().StartWith("標題\n產生時間：2026-12-27 09:00\n版本：0.2.1\n");
        text.IndexOf("[當掉] <名稱> 當掉", StringComparison.Ordinal).Should().BePositive().And.BeLessThan(text.IndexOf("[警告] 警告", StringComparison.Ordinal));
        text.Should().Contain("之前的操作：open ×2 → send").And.Contain("      一\n      二\n").And.Contain("2 次；第一次");
        ProblemLogRules.Report("標題", [], [], T0).Should().Contain("沒有記到問題");
    }

    [Fact]
    public void 新議題的網址不會太長_放不下的問題拿掉()
    {
        var many = ProblemLogRules.Group(Enumerable.Range(0, 12).Select(i => Entry("這是一個很長的說明" + new string((char)('甲' + i), 180), i)));
        var url = ProblemLogRules.IssueUrl("clodeku/myriagent", [("版本", "0.2.1")], many, null, "把檔案拖進來");
        url.Length.Should().BeLessThanOrEqualTo(ProblemLogRules.MaxIssueUrlLength);
        url.Should().StartWith("https://github.com/clodeku/myriagent/issues/new?title=");
        var body = Uri.UnescapeDataString(url[(url.IndexOf("&body=", StringComparison.Ordinal) + 6)..]);
        body.Should().Contain("- 版本：0.2.1").And.Contain("這台電腦記下的問題").And.EndWith("把檔案拖進來");

        var none = Uri.UnescapeDataString(ProblemLogRules.IssueUrl("a/b", [], [], null, "把檔案拖進來"));
        none.Should().NotContain("記下的問題").And.NotContain("把檔案拖進來");
    }
}
