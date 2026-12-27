using System.Text.Json.Nodes;

namespace MyriagentHubUpdater.Tests;

public sealed class UpdaterRulesTests
{
    private static readonly DateTimeOffset Night = new(2026, 12, 27, 4, 30, 0, TimeSpan.FromHours(8));

    private static UpdaterState Checked(TimeSpan ago, DateTimeOffset now, bool auto = true) => new() { Auto = auto, CheckedAt = (now - ago).ToUnixTimeMilliseconds(), TriedAt = (now - ago).ToUnixTimeMilliseconds() };

    [Fact]
    public void 平常只在凌晨換版_晚上關機的白天補做()
    {
        UpdateSchedule.Decide(Night, Checked(TimeSpan.FromHours(24), Night), null).Should().Be(TickAction.Update);
        UpdateSchedule.Decide(Night, Checked(TimeSpan.FromHours(1), Night), null).Should().Be(TickAction.None, "今晚做過了");
        var noon = Night.AddHours(8);
        UpdateSchedule.Decide(noon, Checked(TimeSpan.FromHours(24), noon), null).Should().Be(TickAction.None, "等凌晨");
        UpdateSchedule.Decide(noon, Checked(TimeSpan.FromHours(40), noon), null).Should().Be(TickAction.Update, "晚上都關機");
        UpdateSchedule.Decide(noon, new UpdaterState(), null).Should().Be(TickAction.Update, "從來沒檢查過");
        UpdateSchedule.Decide(noon, Checked(TimeSpan.FromHours(1), noon), new UpdateRequest("a", UpdateRequest.Now)).Should().Be(TickAction.Update, "使用者按了立即更新");
        UpdateSchedule.Decide(Night, Checked(TimeSpan.FromHours(24), Night, auto: false), null).Should().Be(TickAction.Check, "關著：只查");
        UpdateSchedule.Decide(Night, new UpdaterState { TriedAt = Night.AddMinutes(-20).ToUnixTimeMilliseconds() }, null).Should().Be(TickAction.None, "剛失敗過，等一小時");
        UpdateSchedule.Decide(Night, Checked(TimeSpan.FromHours(-5), Night), null).Should().Be(TickAction.Update, "時鐘被往回調：紀錄在未來不能讓它永遠不檢查");
    }

    [Theory]
    [InlineData("Hub.Example.com", "hub.example.com")]
    [InlineData(" https://hub.example.com/ ", "hub.example.com")]
    [InlineData("a-b.example.co.uk", "a-b.example.co.uk")]
    [InlineData("xn--fiq228c.example.com", "xn--fiq228c.example.com")]
    [InlineData("192.168.1.5", null)]
    [InlineData("localhost", null)]
    [InlineData("mac.local", null)]
    [InlineData("hub_1.example.com", null)]
    [InlineData("hub.example.com:8443", null)]
    [InlineData("hub.example.com\" & calc", null)]
    [InlineData("-a.example.com", null)]
    [InlineData("", null)]
    public void 網域名稱(string text, string? expected) => HubConfig.NormalizeDomain(text).Should().Be(expected);

    [Theory]
    [InlineData("", "")]
    [InlineData(" me@example.com ", "me@example.com")]
    [InlineData("me", null)]
    [InlineData("a b@example.com", null)]
    public void 電子郵件(string text, string? expected) => HubConfig.NormalizeEmail(text).Should().Be(expected);

    [Fact]
    public void 設定檔_第一次寫齊_之後只改要改的()
    {
        var first = HubConfig.Build(null, "hub.example.com", "", "/data");
        var hub = JsonNode.Parse(first)!["Hub"]!;
        ((string)hub["ServerDomain"]!).Should().Be("hub.example.com");
        ((bool)hub["Acme"]!["Enabled"]!).Should().BeTrue();
        ((string)hub["Acme"]!["Directory"]!).Should().Be(HubConfig.LetsEncrypt);
        ((long)hub["Backup"]!["MinFreeBytes"]!).Should().Be(10L << 30);

        const string mine = """
            {
              // 我的註解
              "Hub": { "ServerDomain": "old.example.com", "HttpsPort": 8443, "Acme": { "Enabled": false }, "Session": { "IdleHours": 24 } },
              "Other": 1,
            }
            """;
        var changed = JsonNode.Parse(HubConfig.Build(mine, "new.example.com", null, "/data"))!;
        ((string)changed["Hub"]!["ServerDomain"]!).Should().Be("new.example.com");
        ((int)changed["Hub"]!["HttpsPort"]!).Should().Be(8443);
        ((bool)changed["Hub"]!["Acme"]!["Enabled"]!).Should().BeFalse("使用者自己關的不動");
        ((int)changed["Hub"]!["Session"]!["IdleHours"]!).Should().Be(24);
        ((int)changed["Other"]!).Should().Be(1);
        changed["Hub"]!["Backup"].Should().BeNull("既有的安裝不改空間下限");
        HubConfig.Read(mine).Should().Be(("old.example.com", 8443, 40L << 30));
        FluentActions.Invoking(() => HubConfig.Build("{ 壞掉", "a.example.com", null, "/data")).Should().Throw<InvalidDataException>();
        HubConfig.Read("{ 壞掉").Should().Be((null, 443, 40L << 30));
    }

    [Fact]
    public void 要求檔只認固定的內容()
    {
        using var temp = new TempFolder();
        var install = new HubInstall(temp.Sub("app"), temp.Sub("data"), "x");
        Directory.CreateDirectory(Path.GetDirectoryName(install.RequestFile)!);
        UpdateRequest? Load(string text)
        {
            File.WriteAllText(install.RequestFile, text);
            return UpdaterFiles.LoadRequest(install, new UpdaterState { LastRequest = "done" });
        }
        Load("""{"id":"abc-1","action":"now"}""").Should().Be(new UpdateRequest("abc-1", "now"));
        Load("""{"id":"done","action":"now"}""").Should().BeNull("處理過了");
        Load("""{"id":"abc","action":"rm -rf"}""").Should().BeNull();
        Load("""{"id":"../x","action":"now"}""").Should().BeNull();
        Load("""{"action":"now"}""").Should().BeNull();
        Load("[]").Should().BeNull();
        Load("""{"id":"abc","action":"now","x":" """ + new string('a', 70_000) + "\"}").Should().BeNull("太大的不讀");
    }

    [Fact]
    public void 命令列()
    {
        var options = Options.Parse(["install", "--from", "x", "--domain", "HUB.example.com", "--email", ""]);
        options.Domain.Should().Be("hub.example.com");
        options.Email.Should().BeNull("沒填就不改");
        options.Install.Should().Be(HubInstall.Default);
        Options.Parse(["auto", "off"]).Auto.Should().BeFalse();
        Options.Parse(["update", "--check"]).CheckOnly.Should().BeTrue();
        foreach (var bad in new[] { "", "auto", "install", "install --from x --domain 1.2.3.4", "tick --nope", "install --from", "update --feed-origin https://evil.example", "install --from x --port 0" })
            FluentActions.Invoking(() => Options.Parse(bad.Split(' ', StringSplitOptions.RemoveEmptyEntries))).Should().Throw<UsageException>(bad);
        Options.Parse(["update", "--feed-origin", "http://127.0.0.1:9000/"]).FeedOrigin!.Port.Should().Be(9000);
    }

    [Fact]
    public void 安裝腳本的結果行()
    {
        WindowsHubPlatform.ResultOf("""[2026-12-27 04:30:00] INFO  RESULT {"result":"deployed","exitCode":0,"detail":"previous=0.2.1-abc"}""").Should().Be(("previous=0.2.1-abc", false));
        WindowsHubPlatform.ResultOf("""[2026-12-27 04:30:00] ERROR RESULT {"result":"stop-slow","exitCode":2,"detail":"slow","retry":true}""").Should().Be(("slow", true));
        WindowsHubPlatform.ResultOf("RESULT {壞掉").Should().BeNull();
        WindowsHubPlatform.ResultOf("其他").Should().BeNull();
    }

    [Theory]
    [InlineData("開始\nERROR Run as Administrator.\n  + CategoryInfo : 折成好幾行\n", "Run as Administrator.")]
    [InlineData("無法執行 powershell.exe：找不到檔案\n", "無法執行 powershell.exe：找不到檔案")]
    [InlineData("\r\n", "沒有說明")]
    public void 腳本失敗的原因_只拿它自己印的那一行(string output, string expected) => WindowsHubPlatform.Reason(output).Should().Be(expected);

    [Fact]
    public void 設定內容一樣嗎_縮排與註解不算()
    {
        var config = HubConfig.Build(null, "hub.example.com", "", "/data");
        HubConfig.SameSettings(config, HubConfig.Build(config, "hub.example.com", null, "/data")).Should().BeTrue();
        HubConfig.SameSettings("// 註解\n" + config.Replace("  ", "    ", StringComparison.Ordinal), config).Should().BeTrue();
        HubConfig.SameSettings(config, HubConfig.Build(config, "new.example.com", null, "/data")).Should().BeFalse();
        HubConfig.SameSettings(null, config).Should().BeFalse();
        HubConfig.SameSettings("{ 壞掉", config).Should().BeFalse();
    }

    [Fact]
    public void 隔離自檢預設不管別人的SqlServer資料夾_使用者打開的不動()
    {
        ((bool)JsonNode.Parse(HubConfig.Build(null, "a.example.com", null, "/data"))!["Hub"]!["SelfTest"]!["IncludeSqlServerFolders"]!).Should().BeFalse();
        ((bool)JsonNode.Parse(HubConfig.Build("""{"Hub":{"SelfTest":{"IncludeSqlServerFolders":true}}}""", "a.example.com", null, "/data"))!["Hub"]!["SelfTest"]!["IncludeSqlServerFolders"]!).Should().BeTrue();
    }

    [Fact]
    public void 執行PowerShell時不帶呼叫端的模組位置()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var before = Environment.GetEnvironmentVariable("PSModulePath");
        try
        {
            // 從 PowerShell 7 執行時就是這樣：5.1 找到 7 的模組、載入不了，連 Get-FileHash 都沒有
            Environment.SetEnvironmentVariable("PSModulePath", @"C:\Program Files\PowerShell\7\Modules");
            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var result = new CommandRunner().Run(powershell, ["-NoProfile", "-NonInteractive", "-Command", "(Get-Command Get-FileHash).ModuleName"], TimeSpan.FromMinutes(1));
            result.Ok.Should().BeTrue(result.Output);
            result.Output.Should().Contain("Microsoft.PowerShell.Utility");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", before);
        }
    }

    [Fact]
    public void 服務帳號的編號避開用過的()
    {
        MacHubPlatform.PickFreeId("a 400\nb 399\nnobody -2\n").Should().Be(398);
        MacHubPlatform.PickFreeId(string.Join('\n', Enumerable.Range(200, 201).Select(i => "u " + i))).Should().BeNull();
    }
}
