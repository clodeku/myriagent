using Myriagent.Update;

namespace MyriagentHubUpdater.Tests;

/// <summary>安裝與自動更新的流程（以假的 macOS 與假的 GitHub 跑同一份程式）</summary>
public sealed class HubUpdaterTests : IDisposable
{
    private readonly TempFolder temp = new();
    private readonly PackageFactory packages = new();
    private readonly HubInstall install;
    private readonly FakeMac mac;
    private readonly FakeGitHub github;
    private readonly ListLog log = new();
    private bool portFree = true;

    public HubUpdaterTests()
    {
        install = new HubInstall(temp.Sub("app"), temp.Sub("data"), "app.test.hub");
        mac = new FakeMac(install);
        Directory.CreateDirectory(temp.Sub("web"));
        github = new FakeGitHub(temp.Sub("web"));
    }

    public void Dispose()
    {
        packages.Dispose();
        temp.Dispose();
    }

    private MacHubPlatform Platform() => mac.Platform(temp.Sub("daemons"));

    private HubUpdater Updater(PublicReleaseFeed? feed = null) => new(install, Platform(), packages.Source(), feed ?? github.Feed(), log, () => mac.Now, portFree: _ => portFree);

    private async Task InstallFirst(int patch = 100)
    {
        var (exit, message) = await Updater().InstallAsync(packages.Write(temp.Sub("setup" + patch), patch), new SetupRequest("hub.example.com", "me@example.com", null), default);
        exit.Should().Be(UpdaterExit.Ok, message + string.Join('\n', log.Lines));
    }

    private void Publish(int patch)
    {
        packages.Write(temp.Sub("web"), patch);
        github.Latest = PackageFactory.ReleaseOf(patch);
    }

    [Fact]
    public async Task 第一次安裝_建帳號_設定檔_服務_自動更新都就緒()
    {
        await InstallFirst();

        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(100));
        mac.ServiceRunning.Should().BeTrue();
        HubConfig.Read(File.ReadAllText(install.ConfigFile)).Should().Be(("hub.example.com", 443, HubConfig.DefaultMinFreeBytes));
        mac.Commands.Should().Contain("dscl . -create /Users/_myriagenthub UniqueID 398", "400、399 已經有人用");
        mac.Commands.Should().Contain("dscl . -create /Users/_myriagenthub UserShell /usr/bin/false");
        mac.Commands.Should().Contain(c => c.StartsWith("_myriagenthub$ MyriagentHub admin preflight", StringComparison.Ordinal), "預檢以服務帳號跑，不會留下 root 的檔");
        mac.Owners[install.DataRoot].Should().Be("_myriagenthub 700");
        mac.Owners[install.InstallRoot].Should().Be("root 755");
        var service = File.ReadAllText(Path.Combine(temp.Sub("daemons"), "app.test.hub.plist"));
        service.Should().Contain("<key>UserName</key><string>_myriagenthub</string>").And.Contain("<key>MYRIAGENTHUB_SERVICE</key><string>1</string>").And.Contain("<key>KeepAlive</key><true/>")
            .And.Contain("<string>/usr/bin/caffeinate</string><string>-i</string><string>-s</string>", "閒置時不能睡著");
        File.ReadAllText(Path.Combine(temp.Sub("daemons"), "app.test.hub.updater.plist")).Should().Contain("<string>tick</string>").And.Contain("<integer>3600</integer>");
        var state = UpdaterFiles.LoadState(install);
        state.Current.Should().Be(PackageFactory.ReleaseOf(100));
        state.Auto.Should().BeTrue();
        Directory.GetDirectories(install.InstallRoot, "setup-*").Should().BeEmpty("安裝用的暫存刪掉");
        File.ReadAllText(Path.Combine(install.ReleaseDir(PackageFactory.ReleaseOf(100)), "wwwroot", "auth.html")).Should().Be("page");
    }

    [Fact]
    public async Task 連接埠被別的程式占著_先說清楚_什麼都不建立()
    {
        portFree = false;
        var (exit, message) = await Updater().InstallAsync(packages.Write(temp.Sub("setup"), 100), new SetupRequest("hub.example.com", null, null), default);
        exit.Should().Be(UpdaterExit.Failed);
        message.Should().Contain("443").And.Contain("其他程式");
        mac.Commands.Should().BeEmpty();
        Directory.Exists(install.DataRoot).Should().BeFalse();

        portFree = true;
        await InstallFirst();
        portFree = false;
        Publish(101);
        (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Ok, "更新時占著連接埠的是 Hub 自己");
    }

    [Fact]
    public async Task 備份資料庫失敗_不換版_換回原本的_下次再試同一版()
    {
        await InstallFirst();
        Publish(101);
        var blocked = Path.Combine(install.DataRoot, "backups", "predeploy-" + PackageFactory.ReleaseOf(101));
        File.WriteAllText(blocked, "占著同名的檔，資料夾建不起來");
        var (exit, message) = await Updater().UpdateAsync(checkOnly: false, default);
        exit.Should().Be(UpdaterExit.RolledBack);
        message.Should().Contain("備份資料庫沒有成功").And.Contain("已換回 0.2.100");
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(100));
        mac.ServiceRunning.Should().BeTrue();
        UpdaterFiles.LoadState(install).Bad.Should().BeEmpty();

        File.Delete(blocked);
        (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Ok);
        Directory.GetFiles(blocked).Select(Path.GetFileName).Should().Equal("hub.db");
    }

    [Fact]
    public void 看得出連接埠有沒有人在用()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        HubUpdater.IsPortFree(port).Should().BeFalse();
        listener.Stop();
        HubUpdater.IsPortFree(port).Should().BeTrue();
    }

    [Fact]
    public async Task 沒有網域就不安裝_簽章不對的也不裝()
    {
        var folder = packages.Write(temp.Sub("setup"), 100);
        await FluentActions.Awaiting(() => Updater().InstallAsync(folder, new SetupRequest(null, null, null), default)).Should().ThrowAsync<HubSetupException>().WithMessage("*網域*");

        using var other = new PackageFactory();
        var foreign = other.Write(temp.Sub("foreign"), 101);
        await FluentActions.Awaiting(() => Updater().InstallAsync(foreign, new SetupRequest("hub.example.com", null, null), default)).Should().ThrowAsync<HubSetupException>().WithMessage("*signature*");
        var desktop = packages.Write(temp.Sub("desktop"), 102, product: ReleaseProduct.Desktop, extra: new() { ["Contents/x"] = "x" });
        await FluentActions.Awaiting(() => Updater().InstallAsync(desktop, new SetupRequest("hub.example.com", null, null), default)).Should().ThrowAsync<HubSetupException>().WithMessage("*signature*", "桌面的套件用途不同");
        mac.ServiceRunning.Should().BeFalse();
        Platform().CurrentRelease.Should().BeNull();
    }

    [Fact]
    public async Task 有新版就在凌晨換上_設定與資料留著_舊資料庫有備份()
    {
        await InstallFirst();
        Publish(101);
        mac.Now = mac.Now.AddDays(1);   // 隔天凌晨 4:30

        var (exit, message) = await Updater().TickAsync(default);

        exit.Should().Be(UpdaterExit.Ok, message);
        message.Should().Contain("0.2.101");
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(101));
        HubConfig.Read(File.ReadAllText(install.ConfigFile)).Domain.Should().Be("hub.example.com");
        File.ReadAllText(Path.Combine(install.DataRoot, "backups", "predeploy-" + PackageFactory.ReleaseOf(101), "hub.db")).Should().Be("資料 " + PackageFactory.ReleaseOf(100));
        mac.Commands.Should().Contain(c => c.Contains("bootout system/app.test.hub", StringComparison.Ordinal));
        Directory.EnumerateFileSystemEntries(install.StagingDir).Should().BeEmpty("下載的暫存用完就清");

        mac.Now = mac.Now.AddHours(1);
        var before = github.Downloads;
        (await Updater().TickAsync(default)).Message.Should().BeEmpty("同一晚不再查");
        github.Downloads.Should().Be(before);
    }

    [Fact]
    public async Task 新版起不來就換回原本的_而且不再自動裝那一版()
    {
        await InstallFirst();
        Publish(101);
        mac.Broken.Add("0000065");

        var (exit, message) = await Updater().UpdateAsync(checkOnly: false, default);

        exit.Should().Be(UpdaterExit.RolledBack);
        message.Should().Contain("已換回 0.2.100");
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(100));
        mac.ServiceRunning.Should().BeTrue();
        UpdaterFiles.LoadState(install).Bad.Should().Equal(PackageFactory.ReleaseOf(101));

        (await Updater().UpdateAsync(checkOnly: false, default)).Message.Should().Contain("裝不起來");
        Publish(102);
        (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Ok);
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(102));
    }

    [Fact]
    public async Task 預檢沒過就不停服務()
    {
        await InstallFirst();
        Publish(101);
        mac.PreflightFails = true;
        mac.Commands.Clear();

        (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Failed);

        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(100));
        mac.Commands.Should().NotContain(c => c.Contains("bootout system/app.test.hub", StringComparison.Ordinal) && !c.Contains("updater", StringComparison.Ordinal));
        UpdaterFiles.LoadState(install).Bad.Should().BeEmpty("可能是這台的問題（空間、設定），下次再試");
    }

    [Fact]
    public async Task 空間不夠就不停服務_說清楚剩多少()
    {
        await InstallFirst();
        Publish(101);
        mac.FreeSpace = 5L << 30;
        var (exit, message) = await Updater().UpdateAsync(checkOnly: false, default);
        exit.Should().Be(UpdaterExit.Failed);
        message.Should().Contain("剩 5 GB").And.Contain("10 GB");
        mac.ServiceRunning.Should().BeTrue();
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(100));
    }

    [Fact]
    public async Task 沒有網路_自動更新關著_網頁的要求()
    {
        await InstallFirst();
        github.Down = true;
        (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Failed);
        UpdaterFiles.LoadState(install).Phase.Should().Be(UpdatePhases.Failed);
        github.Down = false;

        Publish(101);
        void Request(string id, string action)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(install.RequestFile)!);
            File.WriteAllText(install.RequestFile, $$"""{"id":"{{id}}","action":"{{action}}"}""");
        }
        Request("r1", UpdateRequest.AutoOff);
        mac.Now = mac.Now.AddDays(1);
        (await Updater().TickAsync(default)).Message.Should().Contain("有新版 0.2.101");
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(100), "自動更新關著：只說有新版");
        UpdaterFiles.LoadState(install).Auto.Should().BeFalse();

        Request("r2", UpdateRequest.Now);
        mac.Now = mac.Now.AddHours(8);   // 白天
        (await Updater().TickAsync(default)).Exit.Should().Be(UpdaterExit.Ok);
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(101));
        (await Updater().TickAsync(default)).Message.Should().BeEmpty("同一個要求只做一次");
    }

    [Fact]
    public async Task 安裝程式_重跑同一版_比較新_比較舊()
    {
        await InstallFirst();
        (await Updater().InstallAsync(packages.Write(temp.Sub("again"), 100), new SetupRequest("new.example.com", null, null), default)).Exit.Should().Be(UpdaterExit.Ok);
        HubConfig.Read(File.ReadAllText(install.ConfigFile)).Domain.Should().Be("new.example.com", "重跑可以改網域");
        await InstallFirst(105);
        var (exit, message) = await Updater().InstallAsync(packages.Write(temp.Sub("older"), 103), new SetupRequest(null, null, null), default);
        exit.Should().Be(UpdaterExit.Failed);
        message.Should().Contain("較新的版本");
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(105));
    }

    [Fact]
    public async Task 重跑同一版_改了設定或沒在執行才重新啟動()
    {
        await InstallFirst();
        // 假的時鐘和檔案的修改時間對齊：設定檔在服務啟動之前寫的
        void ConfigWrittenAt(DateTimeOffset at) => File.SetLastWriteTimeUtc(install.ConfigFile, at.UtcDateTime);
        ConfigWrittenAt(mac.Now.AddMinutes(-1));
        var written = File.GetLastWriteTimeUtc(install.ConfigFile);
        int Starts() => mac.Commands.Count(c => c.StartsWith("launchctl bootstrap system", StringComparison.Ordinal) && c.EndsWith("app.test.hub.plist", StringComparison.Ordinal));
        var starts = Starts();
        async Task Again(string? domain)
        {
            var (exit, message) = await Updater().InstallAsync(packages.Write(temp.Sub("again" + Guid.NewGuid().ToString("N")), 100), new SetupRequest(domain, null, null), default);
            exit.Should().Be(UpdaterExit.Ok, message);
            message.Should().Contain("執行中");
        }

        await Again("hub.example.com");
        Starts().Should().Be(starts, "什麼都沒變");
        File.GetLastWriteTimeUtc(install.ConfigFile).Should().Be(written, "內容沒變就不重寫");

        await Again("new.example.com");
        Starts().Should().Be(starts + 1, "服務啟動時才讀設定：以前說安裝成功，網域卻還是舊的");
        mac.Commands.Should().Contain(c => c.StartsWith("curl", StringComparison.Ordinal) && c.Contains("--resolve new.example.com:443:127.0.0.1", StringComparison.Ordinal) && c.Contains("--noproxy *", StringComparison.Ordinal));
        ConfigWrittenAt(mac.Now.AddMinutes(-1));
        await Again(null);
        Starts().Should().Be(starts + 1);

        mac.Run("launchctl", ["bootout", "system/app.test.hub"], default);
        await Again(null);
        mac.ServiceRunning.Should().BeTrue("沒在執行就啟動它");
        Starts().Should().Be(starts + 2);
    }

    [Fact]
    public async Task 停得比較慢_換回原本的繼續執行_下次再試同一版()
    {
        await InstallFirst();
        Publish(101);
        mac.StopsNeeded = 2;
        var (exit, message) = await Updater().UpdateAsync(checkOnly: false, default);
        exit.Should().Be(UpdaterExit.RolledBack);
        message.Should().Contain("停不下來").And.Contain("已換回 0.2.100");
        mac.ServiceRunning.Should().BeTrue("以前就停在沒有執行");
        UpdaterFiles.LoadState(install).Bad.Should().BeEmpty();
        (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Ok);
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(101));
    }

    [Fact]
    public async Task 第一次啟動失敗_不留下開機會啟動的服務_修好再裝一次()
    {
        mac.Broken.Add("0000064");
        var (exit, message) = await Updater().InstallAsync(packages.Write(temp.Sub("setup"), 100), new SetupRequest("hub.example.com", null, null), default);
        exit.Should().Be(UpdaterExit.RolledBack);
        message.Should().Contain("沒有啟動成功");
        mac.ServiceRunning.Should().BeFalse();
        Platform().CurrentRelease.Should().BeNull();
        File.Exists(Path.Combine(temp.Sub("daemons"), "app.test.hub.plist")).Should().BeFalse("重新開機時 launchd 會照樣啟動它");

        mac.Broken.Clear();
        await InstallFirst();
        mac.ServiceRunning.Should().BeTrue();
    }

    [Fact]
    public async Task 自動更新登記不了_照樣說安裝完成並給第一次登入的密碼()
    {
        mac.UpdaterRejected = true;
        var (exit, message) = await Updater().InstallAsync(packages.Write(temp.Sub("setup"), 100), new SetupRequest("hub.example.com", null, null), default);
        exit.Should().Be(UpdaterExit.Ok);
        message.Should().Contain("安裝完成").And.Contain("登記自動更新沒有成功");
        log.Logins.Should().ContainSingle();
        log.Urls.Should().ContainSingle();
    }

    [Fact]
    public async Task 下載失敗_一小時後再試_不必等到隔天()
    {
        await InstallFirst();
        mac.Now = mac.Now.AddDays(1).AddMinutes(-20);   // 隔天凌晨 4:10
        packages.Write(temp.Sub("web"), 101);
        github.Latest = PackageFactory.ReleaseOf(101);
        var zip = Directory.GetFiles(temp.Sub("web"), "*.zip").Single();
        File.Move(zip, zip + ".gone");
        (await Updater().TickAsync(default)).Exit.Should().Be(UpdaterExit.Failed);
        File.Move(zip + ".gone", zip);
        mac.Now = mac.Now.AddMinutes(30);
        (await Updater().TickAsync(default)).Message.Should().BeEmpty("剛失敗過");
        mac.Now = mac.Now.AddMinutes(40);   // 5:20
        (await Updater().TickAsync(default)).Exit.Should().Be(UpdaterExit.Ok);
        Platform().CurrentRelease.Should().Be(PackageFactory.ReleaseOf(101));
    }

    [Fact]
    public async Task 公開的專案還沒有發佈_不說成已經是最新版()
    {
        await InstallFirst();
        var (exit, message) = await Updater().UpdateAsync(checkOnly: true, default);
        exit.Should().Be(UpdaterExit.Ok);
        message.Should().Contain("還沒有公開的發佈");
    }

    [Fact]
    public async Task 只留最近幾版()
    {
        await InstallFirst(100);
        foreach (var patch in new[] { 101, 102, 103, 104 })
        {
            Publish(patch);
            (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Ok);
        }
        Directory.GetDirectories(install.ReleasesDir).Select(Path.GetFileName).Should().BeEquivalentTo(new[] { 102, 103, 104 }.Select(PackageFactory.ReleaseOf));
        Directory.GetDirectories(Path.Combine(install.DataRoot, "backups"), "predeploy-*").Should().HaveCount(2);
    }

    [Fact]
    public async Task 移除_資料預設留著()
    {
        await InstallFirst();
        Platform().Uninstall(deleteData: false, log);
        mac.ServiceRunning.Should().BeFalse();
        Directory.Exists(install.InstallRoot).Should().BeFalse();
        Directory.GetFiles(temp.Sub("daemons")).Should().BeEmpty();
        File.Exists(install.ConfigFile).Should().BeTrue();
        mac.Commands.Should().NotContain(c => c.Contains("-delete", StringComparison.Ordinal));
        Platform().Uninstall(deleteData: true, log);
        Directory.Exists(install.DataRoot).Should().BeFalse();
        mac.Commands.Should().Contain("dscl . -delete /Users/_myriagenthub");
        mac.Accounts.Should().BeEmpty();
    }

    [Fact]
    public async Task 移除時_每一版的防火牆登記都拿掉()
    {
        await InstallFirst(100);
        Publish(101);
        (await Updater().UpdateAsync(checkOnly: false, default)).Exit.Should().Be(UpdaterExit.Ok);
        mac.Commands.Clear();
        Platform().Uninstall(deleteData: false, log);
        mac.Commands.Where(c => c.StartsWith("socketfilterfw --remove ", StringComparison.Ordinal)).Should().HaveCount(2, "換版後留著的前一版也登記過");
    }

    [Fact]
    public async Task 系統不讓刪服務帳號時_連群組一起留著_再安裝沿用()
    {
        await InstallFirst();
        mac.AccountsProtected = true;
        Platform().Uninstall(deleteData: true, log);
        mac.Accounts.Should().HaveCount(2, "只刪掉群組的話，之後改檔案擁有者會失敗");

        mac.Commands.Clear();
        await InstallFirst(101);
        mac.Commands.Should().NotContain(c => c.Contains("dscl . -create", StringComparison.Ordinal));
        Platform().Uninstall(deleteData: true, log);

        // 只剩帳號（舊版的移除刪掉了群組）：補回同一個編號的群組
        mac.AccountsProtected = false;
        mac.Run("dscl", [".", "-delete", "/Groups/_myriagenthub"], default);
        mac.Commands.Clear();
        await InstallFirst(102);
        mac.Commands.Should().Contain("dscl . -create /Groups/_myriagenthub PrimaryGroupID 398").And.NotContain(c => c.Contains("-create /Users/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 第一次安裝_產生隨機的初始密碼_只給安裝畫面()
    {
        await InstallFirst();
        log.Urls.Should().Equal("https://hub.example.com/");
        var login = log.Logins.Should().ContainSingle().Which.Split(' ');
        login[0].Should().Be("admin");
        var password = login[1];
        password.Should().MatchRegex("^[a-z2-9]{4}(-[a-z2-9]{4}){3}$");
        File.ReadAllText(install.InitialPasswordFile).Trim().Should().Be(password);
        mac.Owners[install.InitialPasswordFile + ".tmp"].Should().Be("_myriagenthub 600");
        log.Lines.Should().NotContain(l => l.Contains(password, StringComparison.Ordinal), "記錄檔不能有密碼");

        // 還沒換密碼時重裝：顯示同一組
        await InstallFirst(101);
        log.Logins.Should().HaveCount(2).And.OnlyContain(l => l == "admin " + password);

        // Hub 在擁有者換密碼時刪掉檔案：之後的安裝不再產生、不再顯示
        File.Delete(install.InitialPasswordFile);
        await InstallFirst(102);
        log.Logins.Should().HaveCount(2);
        File.Exists(install.InitialPasswordFile).Should().BeFalse();
    }

    [Fact]
    public async Task 自己建置的沒有公開發佈_說清楚()
    {
        await InstallFirst();
        var (exit, message) = await new HubUpdater(install, Platform(), packages.Source(), null, log).UpdateAsync(false, default);
        exit.Should().Be(UpdaterExit.Failed);
        message.Should().Contain("自己建置");
        Program.Repository.Should().BeNull("一般建置沒有寫公開發佈的位置");
    }
}
