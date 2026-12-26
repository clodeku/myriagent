using System.Net;
using System.Text;
using Myriagent.Diagnostics;
using MyriagentHub.Hosting;
using MyriagentHub.Ops;
using MyriagentHub.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MyriagentHub.Tests.Ops;

/// <summary>Hub 的使用問題記錄（docs/problem-log.md）：從伺服器與更新程式的記錄整理、遮蔽，只給擁有者</summary>
public sealed class HubProblemsTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "MyriagentHub.Tests", "problems-" + Guid.NewGuid().ToString("N")[..12]);

    public HubProblemsTests() => Directory.CreateDirectory(dir);

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Theory]
    [InlineData("""{"t":"2026-12-27T01:00:00Z","l":"Information","c":"A.B","m":"一般"}""")]
    [InlineData("""{"t":"2026-12-27T01:00:00Z","l":"Information","c":"A.B","m":"內容提到 \"l\":\"Error\" 也不算"}""")]
    [InlineData("""{"l":"Warning","m":"記錄檔已達單檔上限，今天之後的記錄不再寫入"}""")]
    [InlineData("""{"t":"2026-12-27T01:00:00Z","l":"Error","m":""")]
    [InlineData("")]
    public void 不是問題或讀不懂的行略過(string line) => HubProblems.ParseServerLine(line).Should().BeNull();

    [Fact]
    public void 警告以上的行()
    {
        var entry = HubProblems.ParseServerLine("""{"t":"2026-12-27T01:00:00.5Z","l":"Error","c":"MyriagentHub.Sync.SyncWriter","e":3,"v":"0.2.170","m":"寫入失敗","x":"System.IO.IOException: 滿了\r\n   at A()"}""")!;
        entry.Kind.Should().Be(ProblemKinds.Error);
        entry.Message.Should().Be("SyncWriter：寫入失敗");
        entry.Version.Should().Be("0.2.170");
        entry.Detail.Should().Be("System.IO.IOException: 滿了\n   at A()");
        entry.At.ToUniversalTime().Should().Be(new DateTimeOffset(2026, 12, 27, 1, 0, 0, 500, TimeSpan.Zero));
        HubProblems.ParseServerLine("""{"t":"2026-12-27T01:00:00Z","l":"Critical","m":"停了"}""")!.Kind.Should().Be(ProblemKinds.Crash);
    }

    [Fact]
    public async Task 只給擁有者_下載的內容合併並遮蔽_沒有公開專案時不能回報()
    {
        await using var host = await HubTestHost.StartAsync();
        var problems = host.Services.GetRequiredService<HubProblems>();
        problems.UpdaterLogFolders = [dir];
        var now = host.Services.GetRequiredService<TimeProvider>().GetLocalNow();
        Directory.CreateDirectory(host.Paths.DiagDir);
        var lines = new StringBuilder();
        for (var i = 0; i < 3; i++)
            lines.Append($$"""{"t":"{{now.AddMinutes(-i).UtcDateTime:O}}","l":"Warning","c":"MyriagentHub.Media.MediaResponder","v":"0.2.1","m":"{{Environment.MachineName}} 取 https://hub.example.com/m/{{i}} 逾時（10.1.2.{{i}}）"}""").Append('\n');
        lines.Append($$"""{"t":"{{now.AddDays(-60).UtcDateTime:O}}","l":"Error","c":"X","m":"很久以前"}""").Append('\n');
        File.WriteAllText(Path.Combine(host.Paths.DiagDir, "myriagenthub-20000101.log"), lines.ToString());
        File.WriteAllText(Path.Combine(dir, $"updater-{now:yyyyMMdd}.log"),
            $"{now:yyyy-MM-dd HH:mm:ss} @step 10 下載\n{now:yyyy-MM-dd HH:mm:ss} 連不上\n{now:yyyy-MM-dd HH:mm:ss} @done fail 下載不完整\n{now:yyyy-MM-dd HH:mm:ss} @done ok 已是最新版\n沒有時間的行\n");

        using var client = host.CreateClient();
        foreach (var path in new[] { "/api/v1/problems", "/api/v1/problems/report", "/api/v1/problems/issue" })
        {
            using var anonymous = await client.GetAsync(path);
            anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }

        await OwnerFlows.LoginOwnerAsync(client);
        var view = await client.GetJsonAsync("/api/v1/problems");
        view.GetProperty("canReport").GetBoolean().Should().BeFalse("自己建置的不知道要回報到哪裡");
        view.GetProperty("days").GetInt32().Should().BePositive();
        using (var none = await client.GetAsync("/api/v1/problems/issue"))
            none.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var report = await client.GetAsync("/api/v1/problems/report");
        report.StatusCode.Should().Be(HttpStatusCode.OK);
        report.Content.Headers.ContentDisposition!.FileNameStar.Should().MatchRegex(@"^MyriagentHub-問題記錄-\d{8}-\d{6}\.txt$");
        var text = await report.Content.ReadAsStringAsync();
        text.Should().Contain("[警告] MediaResponder：<名稱> 取 <網址> 逾時（<IP>）").And.Contain("3 次；").And.Contain("[錯誤] 更新程式：下載不完整").And.Contain("連不上");
        text.Should().NotContain("很久以前").And.NotContain(Environment.MachineName).And.NotContain("example.com").And.NotContain("已是最新版");

        problems.Repository = "clodeku/myriagent";
        (await problems.IssueUrlAsync(CancellationToken.None)).Should().StartWith("https://github.com/clodeku/myriagent/issues/new?");
        (await client.GetJsonAsync("/api/v1/problems")).GetProperty("canReport").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void 警告以上的記錄帶版本()
    {
        using (var provider = new JsonFileLoggerProvider(dir, new FileLogSettings(), TimeProvider.System))
        {
            var logger = provider.CreateLogger("測試.類別");
            logger.LogInformation("一般");
            logger.LogWarning("注意");
        }

        var lines = Directory.GetFiles(dir, "myriagenthub-*.log").SelectMany(File.ReadAllLines).ToList();
        lines.Should().HaveCount(2);
        lines[0].Should().NotContain("\"v\":");
        HubProblems.ParseServerLine(lines[1])!.Version.Should().Be(BuildInfo.Current.Version);
    }
}
