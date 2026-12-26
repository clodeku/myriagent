using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Diagnostics;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>設定頁「使用問題記錄」（AgentHub.Problems.cs；docs/problem-log.md）：中樞記的來源、清單、匯出、回報、清除與開關</summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubProblemsTests : IDisposable
{
    private readonly TempDirectory temp = new("hub-problems");
    private readonly HubHarness h = new();
    private readonly ProblemLog log;

    public AgentHubProblemsTests() => log = new ProblemLog(temp.Combine("problems"), "0.2.1", new ProblemRedactor([(temp.Root, ProblemRedactor.DataMark)]));

    public void Dispose()
    {
        h.Dispose();
        log.Dispose();
        temp.Dispose();
    }

    private void Attach(string? repository = "clodeku/myriagent") => h.Ui.Invoke(() =>
    {
        h.Hub.AttachProblemLog(log, repository);
        h.Hub.ProblemExportFolderForTest = temp.Combine("downloads");
    });

    private Task<JObject> AskAsync(string cmd = "problems")
    {
        var mark = h.Main.Mark();
        h.Command(h.Main, cmd);
        return h.Main.WaitForAsync("problems", since: mark, timeoutMs: 15000);
    }

    [Fact]
    public async Task 沒掛上時不記也不回()
    {
        var mark = h.Main.Mark();
        foreach (var cmd in new[] { "problems", "problemExport", "problemReport", "problemClear" })
            h.Command(h.Main, cmd);
        await h.Ui.DrainAsync();
        h.Main.Messages("problems", mark).Should().BeEmpty();
        h.Main.Messages("toast", mark).Should().BeEmpty("認得的指令，不是「未知的指令」");
        h.Host.Opened.Count.Should().Be(0);
    }

    [Fact]
    public async Task 代理的一輪失敗只記種類與第一行_附上之前的操作_只回給問的視窗()
    {
        Attach();
        var (_, s) = h.StartConversation(h.Main, h.Claude, "把祕密計畫改好");
        h.Raise(s, new AgentTurnCompletedEvent(AgentTurnOutcome.Failed, "API Error: 500 壞了\n祕密的工具輸出", null));

        var view = await AskAsync();
        view.Value<bool>("canReport").Should().BeTrue();
        var item = view["items"]!.Should().ContainSingle().Which;
        item.Value<string>("kind").Should().Be("turn");
        item.Value<string>("label").Should().Be("代理失敗");
        item.Value<string>("message").Should().Be("Claude：API Error: 500 壞了");
        item.Value<int>("count").Should().Be(1);
        item.Value<long>("lastAt").Should().BeCloseTo(DateTimeOffset.Now.ToUnixTimeMilliseconds(), 60_000);
        var written = string.Concat(Directory.GetFiles(log.Directory).Select(File.ReadAllText));
        written.Should().NotContain("祕密").And.Contain("\"send\"", "之前的操作只有名稱");
    }

    [Fact]
    public async Task 匯出成文字檔_換掉帳戶與對話標題_操作失敗也會記()
    {
        Attach();
        h.Ui.Invoke(() => h.Claude.Label = "王小明的帳戶");
        log.Record(ProblemKinds.Error, "王小明的帳戶 查不到用量");
        var mark = h.Main.Mark();
        h.Command(h.Main, "problemExport");
        await h.WaitUntilAsync(() => h.Host.Revealed.Count == 1, "存好後在檔案總管顯示");
        var file = h.Host.Revealed.All[0];
        Path.GetFileName(file).Should().MatchRegex(@"^Myriagent-問題記錄-\d{8}-\d{6}\.txt$");
        File.ReadAllText(file).Should().Contain("[錯誤] <名稱> 查不到用量").And.Contain("代理：").And.NotContain("王小明").And.NotContain(Environment.MachineName);
        h.Main.Messages("toast", mark).Should().ContainSingle().Which.Value<string>("text").Should().Contain("下載");

        // 資料夾的位置是一個檔：存不了要說，而且這一次操作失敗也記進去
        h.Ui.Invoke(() => h.Hub.ProblemExportFolderForTest = temp.WriteFile("blocked"));
        h.Command(h.Main, "problemExport");
        await h.WaitUntilAsync(() => h.Main.Messages("toast", mark).Any(t => t.Value<string>("level") == "error"), "存不了時說明");
        (await AskAsync())["items"]!.Should().Contain(i => i.Value<string>("kind") == "shown" && i.Value<string>("message")!.StartsWith("匯出失敗"));
    }

    [Fact]
    public async Task 回報問題開在瀏覽器_沒有公開專案的組建不做()
    {
        Attach(null);
        log.Record(ProblemKinds.Error, "壞了");
        (await AskAsync()).Value<bool>("canReport").Should().BeFalse();
        h.Command(h.Main, "problemReport");
        await h.Ui.DrainAsync();
        h.Host.Opened.Count.Should().Be(0);

        Attach();
        h.Command(h.Main, "problemReport");
        await h.WaitUntilAsync(() => h.Host.Opened.Count == 1, "在瀏覽器打開");
        var url = h.Host.Opened.All[0];
        url.Should().StartWith("https://github.com/clodeku/myriagent/issues/new?");
        Uri.UnescapeDataString(url).Should().Contain("壞了").And.Contain("版本與更新");
    }

    [Fact]
    public async Task 清除與開關()
    {
        Attach();
        log.Record(ProblemKinds.Error, "壞了");
        (await AskAsync()).Value<int>("total").Should().Be(1);
        (await AskAsync("problemClear")).Value<int>("total").Should().Be(0);

        h.Command(h.Main, "setting", new { key = "problemLog", value = false });
        await h.Ui.DrainAsync();
        log.Enabled.Should().BeFalse();
        h.Main.Last("settings")!["settings"]!.Value<bool>("problemLog").Should().BeFalse();
        log.Record(ProblemKinds.Error, "關掉之後");
        (await AskAsync()).Value<int>("total").Should().Be(0);
        h.Command(h.Main, "setting", new { key = "problemLog", value = true });
        await h.Ui.DrainAsync();
        log.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task 只列最近二十個()
    {
        Attach();
        for (var i = 0; i < 30; i++)
            log.Record(ProblemKinds.Error, "問題" + new string((char)('甲' + i), 2));
        var view = await AskAsync();
        view.Value<int>("total").Should().Be(30);
        ((JArray)view["items"]!).Should().HaveCount(Myriagent.Hub.AgentHub.ProblemsShown);
    }
}
