using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Myriagent.Security;
using Myriagent.Sync;
using Myriagent.Update;
using MyriagentHub.Auth;
using MyriagentHub.Media;
using MyriagentHub.Ops;
using MyriagentHub.Releases;
using MyriagentHub.Tests.Media;
using MyriagentHub.Tests.TestSupport;

namespace MyriagentHub.Tests.Releases;

/// <summary>
/// 同一個版本號同時帶 Windows 與 Mac 的套件：Mac 的附在已經收進來的同一版上（同一個資料夾、不加資料列），
/// 端點帶 <c>?platform=osx-arm64</c>、Hello 宣告 mac1 的電腦才拿到它；沒有 Mac 套件的版本對 Mac 就像不存在
/// </summary>
public sealed class AppReleaseMacTests
{
    private const string Release301 = "0.2.301-bc23de4";

    private const long PlentyOfDisk = 500L << 30;

    private static Task<HubTestHost> StartHostAsync(ReleasePackageFixture fixture, string? dataDir = null) =>
        HubTestHost.StartAsync(dataDir: dataDir, services: s =>
        {
            s.AddSingleton<IBuiltInReleaseKeys>(new TestBuiltInReleaseKeys(fixture.Keys));
            s.AddSingleton<IDiskSpaceProbe>(new FakeDiskSpace(PlentyOfDisk));
        });

    private static async Task<AppReleaseReceipt> SubmitAsync(HubTestHost host, ReleasePackageFixture.Package package, string id)
    {
        ReleasePackageFixture.Write(host.Paths.AdminInboxAppReleaseDir, id, host.Clock.NowMs, package);
        var request = Path.Combine(host.Paths.AdminInboxAppReleaseDir, AppReleaseIngestRules.RequestFileName);
        for (var i = 0; i < 600; i++)
        {
            try
            {
                if (File.Exists(host.Paths.AppReleaseAckFile) && !File.Exists(request)
                    && JsonSerializer.Deserialize<AppReleaseReceipt>(await File.ReadAllTextAsync(host.Paths.AppReleaseAckFile), StatusJson.Options) is { } receipt && receipt.Id == id)
                    return receipt;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // 服務正在換檔：下一輪再讀
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"等不到 {id} 的回執");
    }

    private static async Task<HttpResponseMessage> GetAsync(HubClient client, HubTestHost host, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Services.GetRequiredService<AccessTokenStore>().Issue(SyncIds.NewDeviceId()).AccessToken);
        return await client.Http.SendAsync(request);
    }

    [Fact]
    public async Task 兩個平台的套件附在同一個版本上_各拿各的()
    {
        using var fixture = ReleasePackageFixture.Create();
        await using var host = await StartHostAsync(fixture);
        var store = host.Services.GetRequiredService<AppReleaseStore>();
        var windows = fixture.Default;
        var mac = fixture.Build(platform: ReleasePlatforms.Mac);

        (await SubmitAsync(host, windows, "win-1")).Message.Should().Be(AppReleaseIngestCodes.Ingested);
        store.LatestFor(ReleasePlatforms.Mac).Should().BeNull("還沒有 Mac 的套件");
        (await SubmitAsync(host, mac, "mac-1")).Should().Be(new AppReleaseReceipt("mac-1", true, fixture.Release, AppReleaseIngestCodes.Ingested, host.Clock.NowMs));

        store.Latest.Should().Be(new AppReleaseInfo(fixture.Release, "0.2.300"));
        store.LatestFor(ReleasePlatforms.Mac).Should().Be(store.Latest);
        (await store.ListAsync(CancellationToken.None)).Should().ContainSingle("Mac 的套件不另外佔一列");
        Directory.EnumerateFiles(store.FolderOf(fixture.Release)).Select(Path.GetFileName).Should().HaveCount(6);
        Directory.EnumerateFileSystemEntries(host.Paths.AdminInboxAppReleaseDir).Should().BeEmpty();
        Directory.GetDirectories(host.Paths.AppReleasesDir, AppReleaseStore.PartialPrefix + "*").Should().BeEmpty();

        using var client = host.CreateClient(cookies: false);
        foreach (var (platform, package) in new[] { ((string?)null, windows), (ReleasePlatforms.Mac, mac) })
        {
            using var latest = await GetAsync(client, host, AppReleaseRoutes.LatestFor(platform));
            latest.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = SyncJson.Deserialize<LatestAppRelease>(await latest.Content.ReadAsStringAsync())!;
            Convert.FromBase64String(body.Manifest).Should().Equal(package.Manifest, ReleasePlatforms.Describe(platform));
            body.ZipBytes.Should().Be(package.Zip.Length);
            using var download = await GetAsync(client, host, AppReleaseRoutes.Package(fixture.Release, platform));
            download.StatusCode.Should().Be(HttpStatusCode.OK);
            (await download.Content.ReadAsByteArrayAsync()).Should().Equal(package.Zip);
            download.Headers.ETag!.Tag.Should().Be($"\"{ReleaseManifestRules.Sha256Hex(package.Zip)}\"");
        }
        using var unknown = await GetAsync(client, host, AppReleaseRoutes.Package(fixture.Release) + "?platform=linux-x64");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 同一份再送一次照樣算成功，另一份不收
        (await SubmitAsync(host, mac, "mac-2")).Message.Should().Be(AppReleaseIngestCodes.AlreadyIngested);
        var other = fixture.Build(platform: ReleasePlatforms.Mac, extraFiles: new Dictionary<string, string> { ["Contents/Resources/x.txt"] = "x" });
        (await SubmitAsync(host, other, "mac-3")).Message.Should().Be(AppReleaseIngestCodes.ReleaseExists);

        using var owner = host.CreateClient();
        await OwnerFlows.LoginOwnerAsync(owner);
        (await owner.GetJsonAsync("/api/v1/app/releases")).GetProperty("releases")[0].GetProperty("mac").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task 沒有同名的Windows版本_或平台與內容不符_不收()
    {
        using var fixture = ReleasePackageFixture.Create();
        await using var host = await StartHostAsync(fixture);
        var mac = fixture.Build(platform: ReleasePlatforms.Mac);

        (await SubmitAsync(host, mac, "early")).Should().Be(new AppReleaseReceipt("early", false, fixture.Release, AppReleaseIngestCodes.ReleaseMissing, host.Clock.NowMs));

        // 內容是 Mac 的、檔名與要求說是 Windows 的：簽章是真的，照樣不收（反過來也是）
        (await SubmitAsync(host, mac with { Platform = null }, "disguised")).Message.Should().Be(ReleasePackageSteps.Policy);
        (await SubmitAsync(host, fixture.Default with { Platform = ReleasePlatforms.Mac }, "disguised-2")).Message.Should().Be(ReleasePackageSteps.Policy);
        host.Services.GetRequiredService<AppReleaseStore>().Latest.Should().BeNull();
    }

    [Fact]
    public async Task 最新版還沒有Mac套件時_Mac拿到上一個有的_重啟後照舊_撤回後沒有()
    {
        var dir = TempDir.Create();
        using var fixture = ReleasePackageFixture.Create();
        try
        {
            await using (var first = await StartHostAsync(fixture, dir))
            {
                await SubmitAsync(first, fixture.Default, "w300");
                await SubmitAsync(first, fixture.Build(platform: ReleasePlatforms.Mac), "m300");
                await SubmitAsync(first, fixture.Build(Release301), "w301");
                var store = first.Services.GetRequiredService<AppReleaseStore>();
                store.Latest!.Release.Should().Be(Release301);
                store.LatestFor(ReleasePlatforms.Mac)!.Release.Should().Be(fixture.Release);
            }
            await using var again = await StartHostAsync(fixture, dir);
            var reopened = again.Services.GetRequiredService<AppReleaseStore>();
            reopened.Latest!.Release.Should().Be(Release301);
            reopened.LatestFor(ReleasePlatforms.Mac)!.Release.Should().Be(fixture.Release);

            await reopened.WithdrawAsync(fixture.Release, CancellationToken.None);
            reopened.LatestFor(ReleasePlatforms.Mac).Should().BeNull();
            reopened.Latest!.Release.Should().Be(Release301);
        }
        finally
        {
            TempDir.TryDelete(dir);
        }
    }

    [Fact]
    public async Task Mac的電腦在Hello拿到Mac的最新版_Mac套件收進來時只通知Mac()
    {
        using var fixture = ReleasePackageFixture.Create();
        await using var host = await StartHostAsync(fixture);
        using var pc = await TestDevice.AddAsync(host, "Windows 的電腦");
        using var mac = await TestDevice.AddAsync(host, "Mac 的電腦");
        var observed = DeviceHubClient.ObservedSpki(host);
        await SubmitAsync(host, fixture.Default, "w300");
        await using var pcClient = await DeviceHubClient.ConnectAsync(host, pc.Token);
        var (pcHello, _) = await pcClient.HandshakeAsync(pc, observed, features: [DeviceFeatureRules.Update1]);
        pcHello.LatestApp!.Release.Should().Be(fixture.Release);
        await using var macClient = await DeviceHubClient.ConnectAsync(host, mac.Token);
        var (macHello, _) = await macClient.HandshakeAsync(mac, observed, features: [DeviceFeatureRules.Update1, DeviceFeatureRules.Mac1]);
        macHello.LatestApp.Should().BeNull("這一版還沒有 Mac 的套件");

        await SubmitAsync(host, fixture.Build(platform: ReleasePlatforms.Mac), "m300");

        (await macClient.WaitForAsync<ServerNotice>(n => n.Kind == ServerNoticeKinds.AppRelease)).Release.Should().Be(fixture.Release);
        await Task.Delay(300);
        while (pcClient.Received.Reader.TryRead(out var message))
            (message as ServerNotice)?.Kind.Should().NotBe(ServerNoticeKinds.AppRelease);
    }
}
