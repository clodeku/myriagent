using System.Net;
using System.Text.Json;
using MyriagentHub.Audit;
using MyriagentHub.Hosting;
using MyriagentHub.Ops;
using MyriagentHub.Tests.TestSupport;

namespace MyriagentHub.Tests.Ops;

/// <summary>版本頁的「Hub 更新」：讀更新程式寫的狀態、把擁有者的要求寫給它；沒有更新程式（自己建置、腳本部署）時不提供</summary>
public sealed class HubSelfUpdateTests : IDisposable
{
    private readonly string dir = TempDir.Create();

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private string StateFile => Path.Combine(dir, "app", "update", "status.json");

    private HubSelfUpdate Update(string baseDirectory) => new(new HubPaths(Path.Combine(dir, "data")), TimeProvider.System, HubSelfUpdate.StateFileCandidates(baseDirectory));

    private void WriteState(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
        File.WriteAllText(StateFile, json);
    }

    [Theory]
    [InlineData("app/current/")]
    [InlineData("app/releases/0.2.170-1a2b3c4/")]
    public void 兩個平台的安裝位置都找得到狀態檔_沒有就不提供(string folder)
    {
        var update = Update(Path.Combine(dir, folder));
        update.Read().Supported.Should().BeFalse();

        // 第一次安裝時狀態檔比服務晚出現：同一個物件之後就讀得到
        WriteState("""{"schema":1,"auto":true,"current":"0.2.170-1a2b3c4","latest":"0.2.171-2b3c4d5","phase":"idle","checkedAt":123,"result":"Hub 已更新到 0.2.170。","resultAt":45}""");
        update.Read().Should().Be(new HubUpdateView(true, "0.2.170", true, "0.2.171", true, "idle", 123, "Hub 已更新到 0.2.170。", 45, false));

        WriteState("""{"auto":false,"current":"0.2.171-2b3c4d5","latest":"0.2.171-2b3c4d5","phase":7,"checkedAt":"x"}""");
        update.Read().Should().Be(new HubUpdateView(true, "0.2.171", false, "0.2.171", false, "idle"), "形狀不對的欄位當成沒有");
        WriteState("{壞掉");
        update.Read().Supported.Should().BeFalse();
    }

    [Fact]
    public void 要求寫給更新程式_處理之前算等待中()
    {
        WriteState("""{"auto":true,"current":"0.2.170-1a2b3c4"}""");
        var update = Update(Path.Combine(dir, "app", "current"));
        update.Request(HubUpdateActions.Now);
        update.Read().Pending.Should().BeTrue();
        var request = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(dir, "data", "updater", "request.json")));
        request.GetProperty("action").GetString().Should().Be("now");
        var id = request.GetProperty("id").GetString()!;
        id.Should().MatchRegex("^[0-9a-f]{32}$", "更新程式只認英數字與減號");

        WriteState("{\"auto\":true,\"current\":\"0.2.170-1a2b3c4\",\"lastRequest\":\"" + id + "\"}");
        update.Read().Pending.Should().BeFalse();
        FluentActions.Invoking(() => update.Request("rm -rf")).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task 端點只給擁有者_沒有更新程式時404_要求寫稽核()
    {
        WriteState("""{"auto":true,"current":"0.2.170-1a2b3c4","latest":"0.2.170-1a2b3c4"}""");
        await using (var plain = await HubTestHost.StartAsync())
        {
            using var owner = plain.CreateClient();
            using (var anonymous = await owner.GetAsync("/api/v1/hub-update"))
                anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await OwnerFlows.LoginOwnerAsync(owner);
            (await owner.GetJsonAsync("/api/v1/hub-update")).GetProperty("supported").GetBoolean().Should().BeFalse("測試的執行檔旁邊沒有更新程式");
            using var missing = await owner.PostAsync("/api/v1/hub-update", new { action = "now" });
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await using var host = await HubTestHost.StartAsync(services: s => s.AddSingleton(sp =>
            new HubSelfUpdate(sp.GetRequiredService<HubPaths>(), sp.GetRequiredService<TimeProvider>(), HubSelfUpdate.StateFileCandidates(Path.Combine(dir, "app", "current")))));
        using var client = host.CreateClient();
        await OwnerFlows.LoginOwnerAsync(client);
        using (var bad = await client.PostAsync("/api/v1/hub-update", new { action = "nope" }))
            bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var ok = await client.PostAsync("/api/v1/hub-update", new { action = "auto-off" }))
            ok.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetJsonAsync("/api/v1/hub-update")).GetProperty("pending").GetBoolean().Should().BeTrue();
        File.ReadAllText(host.Paths.HubUpdateRequestFile).Should().Contain("auto-off");
        (await host.Services.GetRequiredService<AuditLog>().ListAsync(null, 50)).Should().ContainSingle(e => e.Action == AuditActions.HubUpdateRequested).Which.Target.Should().Be("auto-off");
    }
}
