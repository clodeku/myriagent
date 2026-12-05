using Myriagent.Agents;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>
/// Claude CLI 2.1.337 的整合（2026-12-05）：使用條款要先回答時輸入框上方的處理鈕（AgentHub.ClaudeTerms.cs）、
/// Bash 指令改了哪些檔案畫在工具卡上（AgentToolCompletedEvent.Diff）
/// </summary>
[Collection(AppPathsCollection.Name)]
public sealed class AgentHubClaudeCli337Tests
{
    private static Task<JObject> HeaderAsync(HubHarness h, string id, Func<JObject, bool> pred, int mark)
        => h.Main.WaitForAsync("header", m => m["header"] is JObject hd && pred(hd), mark, conversationId: id);

    /// <summary>不開真的視窗：記下開了幾次、用哪個工作資料夾與環境</summary>
    private static List<(string Cwd, Dictionary<string, string?> Env)> FakeTerminal(HubHarness h)
    {
        var opened = new List<(string, Dictionary<string, string?>)>();
        h.Ui.Invoke(() =>
        {
            h.Accounts.ResolveLauncher = _ => new AgentLauncher("fake-claude", []);
            h.Accounts.StartTerminal = (_, cwd, configure) =>
            {
                var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["CLAUDECODE"] = "1" };
                configure(env);
                lock (opened)
                    opened.Add((cwd, env));
                return null;
            };
        });
        return opened;
    }

    [Fact]
    public async Task 要在終端機回答使用條款_標頭帶處理鈕_按了以這個帳戶開終端機_CLI成功啟動就收掉()
    {
        using var h = new HubHarness();
        var opened = FakeTerminal(h);
        var (id, s) = h.StartConversation(h.Main, h.Claude);
        var mark = h.Main.Mark();

        h.Raise(s, new AgentTermsRequiredEvent(ClaudeTermsAction.Terminal, null));
        var header = await HeaderAsync(h, id, hd => hd["claudeTerms"] is JObject, mark);
        header["header"]!["claudeTerms"]!.ToString(Newtonsoft.Json.Formatting.None).Should().Be("""{"account":"Claude 主帳戶","action":"terminal","url":null}""");
        h.Hub.ClaudeTermsOf(id).Should().Be((h.Claude.Id, ClaudeTermsAction.Terminal, (string?)null));

        mark = h.Main.Mark();
        h.Command(h.Main, "claudeTermsTerminal", new { conversationId = id });
        (await h.Main.WaitForAsync("toast", null, mark)).Value<string>("text").Should().StartWith("已開啟終端機視窗");
        lock (opened)
        {
            opened.Should().ContainSingle();
            Directory.Exists(opened[0].Cwd).Should().BeTrue("對話的工作資料夾，不存在時用使用者資料夾");
            opened[0].Env.Should().NotContainKey("CLAUDECODE", "照帳戶的環境（剝掉父程序的 CLAUDE*）");
        }

        mark = h.Main.Mark();
        h.Raise(s, new AgentSessionStartedEvent("sid-ok", null, null));
        await HeaderAsync(h, id, hd => hd["claudeTerms"] == null, mark);
        h.Hub.ClaudeTermsOf(id).Should().BeNull();
    }

    [Fact]
    public async Task 要到網頁同意_標頭帶網址_開終端機的指令不做事()
    {
        using var h = new HubHarness();
        var opened = FakeTerminal(h);
        var (id, s) = h.StartConversation(h.Main, h.Claude);
        var mark = h.Main.Mark();

        h.Raise(s, new AgentTermsRequiredEvent(ClaudeTermsAction.Web, "https://claude.ai/settings/terms"));
        var header = await HeaderAsync(h, id, hd => hd["claudeTerms"] is JObject, mark);
        header["header"]!["claudeTerms"]!["action"]!.ToString().Should().Be("web");
        header["header"]!["claudeTerms"]!["url"]!.ToString().Should().Be("https://claude.ai/settings/terms");

        h.Command(h.Main, "claudeTermsTerminal", new { conversationId = id });
        h.Ui.Invoke(() => { });
        lock (opened)
            opened.Should().BeEmpty("網頁同意的不開終端機");
    }

    [Fact]
    public async Task 換了帳戶_使用條款那一行不再顯示()
    {
        using var h = new HubHarness();
        FakeTerminal(h);
        var (id, s) = h.StartConversation(h.Main, h.Claude);
        var mark = h.Main.Mark();
        h.Raise(s, new AgentTermsRequiredEvent(ClaudeTermsAction.Terminal, null));
        await HeaderAsync(h, id, hd => hd["claudeTerms"] is JObject, mark);
        // 啟動失敗時這一輪以失敗結束（CLI 的 result），之後才換得了帳戶
        h.CompleteTurn(s, AgentTurnOutcome.Failed, "這個 Claude 帳戶還沒回答 Anthropic 更新的使用條款");

        mark = h.Main.Mark();
        h.Command(h.Main, "setAccount", new { conversationId = id, accountId = h.Claude2.Id });
        // 換帳戶整個對話重送（conversation 帶標頭）
        var switched = await h.Main.WaitForAsync("conversation", m => m["header"]?["accountId"]?.Value<string>() == h.Claude2.Id, mark, conversationId: id);
        switched["header"]!["claudeTerms"].Should().BeNull("被拒絕的是原本的帳戶");
    }

    [Fact]
    public async Task Bash改了檔案_結果的差異畫在工具卡上_原本就有差異的不蓋掉()
    {
        using var h = new HubHarness();
        var (id, s) = h.StartConversation(h.Main, h.Claude);
        var diff = DiffRules.FromStructuredFiles(new[]
        {
            new StructuredFileDiff(@"C:\repo\a.txt", new[] { new StructuredHunk(1, 1, 1, 1, new[] { "-a", "+b" }) }),
        });
        var mark = h.Main.Mark();

        h.Raise(s, new AgentToolStartedEvent("t1", "執行指令", "bash", "sed -i s/a/b/ a.txt", "sed -i s/a/b/ a.txt"));
        h.Raise(s, new AgentToolCompletedEvent("t1", AgentItemStatus.Done, "", Array.Empty<string>(), Diff: diff));
        var item = await h.Main.WaitForAsync("item", m => m["item"]?["diffStats"] is JObject, mark, conversationId: id);
        item["item"]!["diffStats"]!.ToString(Newtonsoft.Json.Formatting.None).Should().Be("""{"add":1,"del":1}""");
        h.Items(id).Single(i => i.Kind == AgentItemKind.Tool).Diff.Should().HaveCount(4);

        var edit = new List<AgentDiffLine> { new("add", "原本的") };
        h.Raise(s, new AgentToolStartedEvent("t2", "修改檔案", "edit", "b.txt", null, @"C:\repo\b.txt", edit));
        h.Raise(s, new AgentToolCompletedEvent("t2", AgentItemStatus.Done, "ok", Array.Empty<string>(), Diff: diff));
        await h.Main.WaitForAsync("item", m => m["item"]?["status"]?.ToString() == "Done" && m["item"]?["title"]?.ToString() == "b.txt", mark, conversationId: id);
        h.Items(id).Single(i => i.Title == "b.txt").Diff.Should().Equal(edit);
    }
}
