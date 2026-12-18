using System.Text;
using Myriagent.Agents;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Agents;

/// <summary>使用者選的工作資料夾裡專案設定的允許規則，由 app 以 --settings 帶給 Claude（ClaudeProjectAllowRules）</summary>
public sealed class ClaudeProjectAllowRulesTests : IDisposable
{
    private readonly TempDirectory temp = new("claude-project-allow");

    public void Dispose() => temp.Dispose();

    private static ClaudeLaunchOptions Options(IReadOnlyList<string>? allow, bool local = true, string? effort = null)
        => new("11111111-2222-4333-8444-555555555555", false, AgentPermissionMode.Ask, null, effort, null, Array.Empty<string>(), local, ProjectAllow: allow);

    private static JObject? FlagSettings(List<string> args)
    {
        int index = args.IndexOf("--settings");
        return index < 0 ? null : JObject.Parse(args[index + 1]);
    }

    [Fact]
    public void Parse_只收permissions的allow裡的字串_其他形狀都當成沒有()
    {
        ClaudeProjectAllowRules.Parse("""{"permissions":{"allow":["Bash(npm test:*)"," Read(//c/data/**) ",3,null,"",{"x":1}],"deny":["Bash(rm *)"]},"env":{"A":"1"}}""")
            .Should().Equal("Bash(npm test:*)", "Read(//c/data/**)");
        ClaudeProjectAllowRules.Parse(null).Should().BeEmpty();
        ClaudeProjectAllowRules.Parse("  ").Should().BeEmpty();
        ClaudeProjectAllowRules.Parse("{ 不是 JSON").Should().BeEmpty();
        ClaudeProjectAllowRules.Parse("[1,2]").Should().BeEmpty();
        ClaudeProjectAllowRules.Parse("""{"permissions":null}""").Should().BeEmpty();
        ClaudeProjectAllowRules.Parse("""{"permissions":{"allow":"Bash(*)"}}""").Should().BeEmpty("allow 要是陣列");
        ClaudeProjectAllowRules.Parse("""{"permissions":{"deny":["Bash(rm *)"],"ask":["Bash(git push *)"]}}""").Should().BeEmpty("deny、ask 不帶：CLI 自己照樣算");
        var tooLong = new JObject { ["permissions"] = new JObject { ["allow"] = new JArray(new string('x', ClaudeProjectAllowRules.MaxRuleLength + 1), "Bash(ls)") } };
        ClaudeProjectAllowRules.Parse(tooLong.ToString())
            .Should().Equal(new[] { "Bash(ls)" }, "太長的那一條不帶");
    }

    [Fact]
    public void Merge_順序照舊_重複的只留第一條_有上限()
    {
        ClaudeProjectAllowRules.Merge([["Bash(a)", "Bash(b)"], ["Bash(b)", "Bash(c)", "bash(a)"]])
            .Should().Equal("Bash(a)", "Bash(b)", "Bash(c)", "bash(a)");
        var many = Enumerable.Range(0, ClaudeProjectAllowRules.MaxRules + 50).Select(i => $"Bash(cmd{i})").ToList();
        ClaudeProjectAllowRules.Merge([many]).Should().HaveCount(ClaudeProjectAllowRules.MaxRules);
    }

    [Fact]
    public void Read_共用的與個人的設定檔都讀_壞掉的檔與沒有的資料夾當成沒有()
    {
        var work = temp.CreateDirectory("proj");
        ClaudeProjectAllowRules.Read(work).Should().BeEmpty("沒有 .claude");
        ClaudeProjectAllowRules.Read(temp.Combine("不存在")).Should().BeEmpty();
        ClaudeProjectAllowRules.Read(string.Empty).Should().BeEmpty();

        var folder = Directory.CreateDirectory(Path.Combine(work, ".claude")).FullName;
        // 手改的設定檔常帶 BOM
        File.WriteAllText(Path.Combine(folder, "settings.json"), """{"permissions":{"allow":["Bash(dotnet build:*)","Bash(git status)"]}}""", new UTF8Encoding(true));
        // 個人的設定檔被 git 提交進 repo 時 CLI 也不算（實測 2.1.352）；沒被追蹤的 CLI 自己就算，再帶一次只是重複——所以不看 git、兩個都讀
        File.WriteAllText(Path.Combine(folder, "settings.local.json"), """{"permissions":{"allow":["Bash(git status)","Bash(python -c \"print(1)\")"],"deny":["Bash(rm *)"]}}""");
        ClaudeProjectAllowRules.Read(work).Should().Equal("Bash(dotnet build:*)", "Bash(git status)", "Bash(python -c \"print(1)\")");
        ClaudeProjectAllowRules.FileNames.Should().Equal("settings.json", "settings.local.json");

        File.WriteAllText(Path.Combine(folder, "settings.json"), "{ 寫到一半");
        ClaudeProjectAllowRules.Read(work).Should().Equal(new[] { "Bash(git status)", "Bash(python -c \"print(1)\")" }, "壞掉的那一個檔當成沒有，另一個照讀");
    }

    [Fact]
    public void BuildArguments_允許規則併進同一份settings_精簡模式也帶_沒有就不帶()
    {
        var args = ClaudeStreamRules.BuildArguments(Options(["Bash(npm test:*)", "Read(//c/data/**)"], effort: "high"));
        args.Count(a => a == "--settings").Should().Be(1, "--settings 只帶一個");
        var flag = FlagSettings(args)!;
        flag["permissions"]!["allow"]!.Select(t => (string?)t).Should().Equal("Bash(npm test:*)", "Read(//c/data/**)");
        flag["env"].Should().NotBeNull("強度的環境變數在同一份");
        ((JObject)flag["permissions"]!).Properties().Select(p => p.Name).Should().Equal(new[] { "allow" }, "只帶 allow");

        var safe = ClaudeStreamRules.BuildArguments(Options(["Bash(ls)"], local: false));
        FlagSettings(safe)!["permissions"]!["allow"]!.Select(t => (string?)t).Should().Equal("Bash(ls)");
        safe.Should().Contain("--safe-mode");

        FlagSettings(ClaudeStreamRules.BuildArguments(Options(null))).Should().BeNull();
        FlagSettings(ClaudeStreamRules.BuildArguments(Options(Array.Empty<string>()))).Should().BeNull();
    }

    [Fact]
    public void SpillSettings_太長才寫成對話資料夾的檔_參數改帶路徑()
    {
        var shortArgs = ClaudeStreamRules.BuildArguments(Options(["Bash(ls)"]));
        ClaudeProjectAllowRules.SettingsToSpill(shortArgs).Should().BeNull();
        ClaudeProjectAllowRules.SpillSettings(shortArgs, temp.Root).Should().Equal(shortArgs);
        File.Exists(temp.Combine(ClaudeProjectAllowRules.SettingsFileName)).Should().BeFalse();

        var rules = Enumerable.Range(0, 400).Select(i => $"Bash(python tools/run_{i}.py --語系 中文:*)").ToList();
        var longArgs = ClaudeStreamRules.BuildArguments(Options(rules, effort: "high"));
        var json = ClaudeProjectAllowRules.SettingsToSpill(longArgs);
        json.Should().NotBeNull();
        json!.Length.Should().BeGreaterThan(ClaudeProjectAllowRules.InlineSettingsLimit);

        var conversation = temp.CreateDirectory("conv");
        var spilled = ClaudeProjectAllowRules.SpillSettings(longArgs, conversation);
        var path = Path.Combine(conversation, ClaudeProjectAllowRules.SettingsFileName);
        spilled[spilled.IndexOf("--settings") + 1].Should().Be(path);
        spilled.Should().HaveCount(longArgs.Count);
        spilled.Where((_, i) => i != spilled.IndexOf("--settings") + 1).Should().Equal(longArgs.Where((_, i) => i != longArgs.IndexOf("--settings") + 1), "其他參數不動");
        var bytes = File.ReadAllBytes(path);
        bytes.Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, "沒有 BOM");
        JToken.DeepEquals(JObject.Parse(Encoding.UTF8.GetString(bytes)), JObject.Parse(json)).Should().BeTrue("檔案內容就是那份 JSON");
        ClaudeProjectAllowRules.SettingsToSpill(spilled).Should().BeNull("已經是路徑就不再改");
        ClaudeProjectAllowRules.SettingsFileName.Should().Contain(".json", "對話資料夾根目錄的 app 檔名要含 .json（遠端讀檔的守門）");

        // 寫不了（對話資料夾的位置被一個檔佔著）就照原本的參數
        var blocked = temp.WriteFile("blocked", "x");
        ClaudeProjectAllowRules.SpillSettings(longArgs, blocked).Should().Equal(longArgs);
    }
}

/// <summary>假的 claude -p：會話啟動程序時把專案的允許規則帶進 --settings（不開的時候不讀、不帶）</summary>
public sealed class ClaudeSessionProjectAllowTests : ClaudeSessionFakeCliTestsBase
{
    private List<string> WriteProjectRules(params string[] rules)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, ".claude")).FullName;
        File.WriteAllText(Path.Combine(folder, "settings.json"), new JObject { ["permissions"] = new JObject { ["allow"] = new JArray(rules) } }.ToString());
        return rules.ToList();
    }

    private static async Task<List<string>> ArgsAsync(ClaudeAgentSession session, EventLog log, AgentSessionSettings settings)
        => JArray.Parse(Text(await TurnAsync(session, log, settings, _ => AgentApprovalChoice.Allow))).Select(t => t.ToString()).ToList();

    [Fact]
    public async Task 使用者選的工作資料夾_專案的允許規則帶進settings_特殊字元原樣到CLI()
    {
        var rules = WriteProjectRules("Bash(npm test:*)", "Bash(python -c \"print('100%')\" && echo ^ok)", @"Read(C:\data\報表\**)");
        using var session = new ClaudeAgentSession();
        using var log = new EventLog(session);

        var args = await ArgsAsync(session, log, Settings("rules") with { ClaudeProjectAllow = true });

        var flag = JObject.Parse(args[args.IndexOf("--settings") + 1]);
        flag["permissions"]!["allow"]!.Select(t => (string?)t).Should().Equal(rules, "引號、百分比、反斜線、中文都要原樣到 CLI");
        File.Exists(Path.Combine(temp.Root, ClaudeProjectAllowRules.SettingsFileName)).Should().BeFalse("不長就直接放在參數裡");
    }

    [Fact]
    public async Task 沒打開時不讀也不帶_規則很多時寫成對話資料夾的檔()
    {
        WriteProjectRules(Enumerable.Range(0, 400).Select(i => $"Bash(python tools/run_{i}.py:*)").ToArray());
        using (var off = new ClaudeAgentSession())
        using (var offLog = new EventLog(off))
        {
            var args = await ArgsAsync(off, offLog, Settings("rules"));
            args.Should().NotContain("--settings", "對話自己的工作區、其他情況：照舊");
        }

        using var session = new ClaudeAgentSession();
        using var log = new EventLog(session);
        var spilled = await ArgsAsync(session, log, Settings("rules") with { ClaudeProjectAllow = true });

        var path = Path.Combine(temp.Root, ClaudeProjectAllowRules.SettingsFileName);
        spilled[spilled.IndexOf("--settings") + 1].Should().Be(path);
        JObject.Parse(File.ReadAllText(path))["permissions"]!["allow"]!.Should().HaveCount(400);
    }
}
