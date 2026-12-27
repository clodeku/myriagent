using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Myriagent.Update;

namespace MyriagentHubUpdater;

/// <summary>要 root 或只有 macOS 才有的檔案操作（測試換成假的）</summary>
internal interface IMacFiles
{
    bool IsRoot { get; }

    /// <summary>符號連結指到哪裡；不是連結、不存在回 null</summary>
    string? LinkTarget(string path);

    /// <summary>讓 <paramref name="link"/> 指到 <paramref name="target"/>：先建新的再整個換過去，中間沒有「不存在」的一刻</summary>
    void ReplaceLink(string link, string target);

    /// <summary>拿掉符號連結（指到的資料夾不動）；沒有就算了</summary>
    void RemoveLink(string link);

    /// <summary>擁有者（帳號名稱，null＝root）與模式（八進位的文字，例 755）；<paramref name="recursive"/> 時底下全部</summary>
    void Own(string path, string? user, string mode, bool recursive = false);
}

/// <summary>
/// Mac：服務是 launchd 的 LaunchDaemon，以沒有家目錄、不能登入的帳號 <c>_myriagenthub</c> 執行（macOS 讓一般帳號聽 443）；
/// 程式在 /usr/local/myriagenthub（root 的，服務只能讀），資料在 /Library/Application Support/MyriagentHub（只有服務帳號與 root 進得去）。
/// 換版的順序和 Windows 的 Install-MyriagentHubRelease.ps1 相同
/// </summary>
internal sealed class MacHubPlatform(HubInstall install, ICommandRunner run, IMacFiles files, Func<DateTimeOffset>? clock = null, Action<TimeSpan>? sleep = null) : IHubPlatform
{
    internal const string ServiceUser = "_myriagenthub";
    internal const string DaemonsDirectory = "/Library/LaunchDaemons";

    private const int KeepReleases = 3;
    private const int KeepPredeploy = 2;

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PreflightTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(40);

    /// <summary>啟動之後多久內要通過健康檢查</summary>
    internal static readonly TimeSpan HealthWait = TimeSpan.FromSeconds(90);

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>測試換到別的資料夾</summary>
    internal string PlistDirectory { get; init; } = DaemonsDirectory;

    /// <summary>資料夾所在磁碟的可用空間（測試換成假的）</summary>
    internal Func<string, long?> Free { get; init; } = FreeBytes;

    /// <summary>測試時不建系統帳號（以執行測試的人跑）</summary>
    internal string? RunAs { get; init; } = ServiceUser;

    private string UpdaterLabel => install.ServiceName + ".updater";

    private string ServicePlist => Path.Combine(PlistDirectory, install.ServiceName + ".plist");

    private string UpdaterPlist => Path.Combine(PlistDirectory, UpdaterLabel + ".plist");

    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.Now))();

    private void Wait(TimeSpan time) => (sleep ?? Thread.Sleep)(time);

    public bool IsElevated => files.IsRoot;

    public bool PrepareOnUpdate => true;

    public string? CurrentRelease
        => files.LinkTarget(install.CurrentLink) is { } target && Path.GetFileName(Path.TrimEndingDirectorySeparator(target)) is var name && ReleaseIdentity.TryParseRelease(name, out _)
            ? name
            : null;

    // ───── 第一次安裝 ─────

    public string CreatePrivateFolder()
    {
        Directory.CreateDirectory(install.InstallRoot);
        files.Own(install.InstallRoot, null, "755");
        var folder = Path.Combine(install.InstallRoot, "setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        files.Own(folder, null, "700");
        return folder;
    }

    public void Prepare(HubPackage package, SetupRequest request, ISetupLog log)
    {
        var existing = File.Exists(install.ConfigFile) ? File.ReadAllText(install.ConfigFile, Encoding.UTF8) : null;
        if (request.Domain is null && HubConfig.Read(existing).Domain is null)
            throw new HubSetupException("還沒有設定網域名稱。");
        var config = HubConfig.Build(existing, request.Domain, request.Email, install.DataRoot, request.Port);

        if (RunAs == ServiceUser)
            EnsureServiceUser(log);
        foreach (var (dir, mode) in new[] { (install.InstallRoot, "755"), (install.ReleasesDir, "755"), (install.LogsDir, "755"), (Path.GetDirectoryName(install.StateFile)!, "755"), (install.StagingDir, "700") })
        {
            Directory.CreateDirectory(dir);
            files.Own(dir, null, mode);
        }
        // 資料夾先收好權限才放東西進去；底下的由服務自己建
        Directory.CreateDirectory(install.DataRoot);
        files.Own(install.DataRoot, RunAs, "700");
        foreach (var dir in new[] { Path.GetDirectoryName(install.ConfigFile)!, Path.Combine(install.DataRoot, "tmp"), Path.Combine(install.DataRoot, "secrets"), Path.Combine(install.DataRoot, "backups"), Path.Combine(install.DataRoot, "admin-inbox"), Path.Combine(install.DataRoot, "admin-inbox", "deploy") })
        {
            Directory.CreateDirectory(dir);
            files.Own(dir, RunAs, "700");
        }
        if (!HubConfig.SameSettings(existing, config))
            WriteFile(install.ConfigFile, config, RunAs, "600");
        log.Info("設定檔：" + install.ConfigFile);
        if (InitialLogin.Needed(install))
            WriteFile(install.InitialPasswordFile, InitialLogin.Generate() + "\n", RunAs, "600");

        WriteFile(ServicePlist, ServiceDefinition(), null, "644");
    }

    /// <summary>帳號與群組各自看有沒有：以前移除時可能只刪掉了群組（macOS 不讓沒有「完全取用磁碟」的程式刪帳號）</summary>
    private void EnsureServiceUser(ISetupLog log)
    {
        var id = IdOf("/Users/" + ServiceUser, "PrimaryGroupID");
        var hasGroup = IdOf("/Groups/" + ServiceUser, "PrimaryGroupID") is not null;
        if (id is not null && hasGroup)
            return;
        // 名稱以底線開頭、編號在 200～400：macOS 的服務帳號都這樣，不會出現在登入畫面與「使用者與群組」
        List<string[]> steps = [];
        var hasUser = id is not null;
        if (id is null)
        {
            var users = run.Run("/usr/bin/dscl", [".", "-list", "/Users", "UniqueID"], Quick);
            var groups = run.Run("/usr/bin/dscl", [".", "-list", "/Groups", "PrimaryGroupID"], Quick);
            if (!users.Ok || !groups.Ok)
                throw new HubSetupException("讀不到系統的帳號清單：" + users.Output + groups.Output);
            id = PickFreeId(users.Output + "\n" + groups.Output)?.ToString(CultureInfo.InvariantCulture) ?? throw new HubSetupException("找不到可以給服務帳號用的編號。");
        }
        steps.AddRange(
        [
            [".", "-create", "/Groups/" + ServiceUser],
            [".", "-create", "/Groups/" + ServiceUser, "PrimaryGroupID", id],
            [".", "-create", "/Groups/" + ServiceUser, "RealName", "Myriagent Hub"],
            [".", "-create", "/Groups/" + ServiceUser, "Password", "*"],
        ]);
        if (!hasUser)
        {
            steps.AddRange(
            [
                [".", "-create", "/Users/" + ServiceUser],
                [".", "-create", "/Users/" + ServiceUser, "UniqueID", id],
                [".", "-create", "/Users/" + ServiceUser, "PrimaryGroupID", id],
                [".", "-create", "/Users/" + ServiceUser, "RealName", "Myriagent Hub"],
                [".", "-create", "/Users/" + ServiceUser, "NFSHomeDirectory", "/var/empty"],
                [".", "-create", "/Users/" + ServiceUser, "UserShell", "/usr/bin/false"],
                [".", "-create", "/Users/" + ServiceUser, "Password", "*"],
                [".", "-create", "/Users/" + ServiceUser, "IsHidden", "1"],
            ]);
        }
        foreach (var args in steps)
        {
            var result = run.Run("/usr/bin/dscl", args, Quick);
            if (!result.Ok)
                throw new HubSetupException("建立服務帳號沒有成功：" + result.Output.Trim());
        }
        log.Info($"服務帳號 {ServiceUser}（{id}）");
    }

    /// <summary>「PrimaryGroupID: 394」裡的編號；沒有這筆記錄回 null</summary>
    private string? IdOf(string record, string attribute)
        => run.Run("/usr/bin/dscl", [".", "-read", record, attribute], Quick) is { Ok: true } result
            && result.Output.Split('\n').FirstOrDefault(l => l.StartsWith(attribute + ":", StringComparison.Ordinal)) is { } line
            && int.TryParse(line[(attribute.Length + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
            ? id.ToString(CultureInfo.InvariantCulture)
            : null;

    /// <summary>「名稱 編號」的清單裡沒有人用的編號（400 往下找到 200）</summary>
    internal static int? PickFreeId(string listing)
    {
        var used = listing.Split('\n').Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length >= 2 && int.TryParse(p[^1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
            .Select(p => int.Parse(p[^1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)).ToHashSet();
        for (var id = 400; id >= 200; id--)
        {
            if (!used.Contains(id))
                return id;
        }
        return null;
    }

    /// <summary>
    /// 以 caffeinate 執行：Mac 閒置時預設會睡眠，睡著的 Hub 誰都連不上（只擋閒置睡眠；螢幕照常關、筆電闔上照常睡）。
    /// caffeinate 自己換成 Hub 的程序，launchd 看到的就是 Hub
    /// </summary>
    internal string ServiceDefinition() => Plist(install.ServiceName, ["/usr/bin/caffeinate", "-i", "-s", Path.Combine(install.CurrentLink, "MyriagentHub"), "--data", install.DataRoot], $"""
          <key>RunAtLoad</key><true/>
          <key>KeepAlive</key><true/>
          <key>ExitTimeOut</key><integer>35</integer>
          <key>ProcessType</key><string>Standard</string>
          <key>SoftResourceLimits</key><dict><key>NumberOfFiles</key><integer>8192</integer></dict>
          <key>HardResourceLimits</key><dict><key>NumberOfFiles</key><integer>16384</integer></dict>
          <key>EnvironmentVariables</key><dict>
            <key>MYRIAGENTHUB_SERVICE</key><string>1</string>
            <key>TMPDIR</key><string>{Xml(Path.Combine(install.DataRoot, "tmp") + "/")}</string>
            <key>DOTNET_CLI_TELEMETRY_OPTOUT</key><string>1</string>
          </dict>
        """ + (RunAs is null ? string.Empty : $"\n  <key>UserName</key><string>{Xml(RunAs)}</string>\n  <key>GroupName</key><string>{Xml(RunAs)}</string>"));

    /// <summary>每小時叫一次；Hub 網頁按「立即更新」時服務寫要求檔，launchd 看到就馬上叫</summary>
    internal string UpdaterDefinition() => Plist(UpdaterLabel, [Path.Combine(install.CurrentLink, "MyriagentHubUpdater"), "tick", .. RootArguments()], $"""
          <key>StartInterval</key><integer>3600</integer>
          <key>WatchPaths</key><array><string>{Xml(install.RequestFile)}</string></array>
          <key>ProcessType</key><string>Background</string>
        """);

    private IEnumerable<string> RootArguments()
        => install == HubInstall.Default ? [] : ["--install-root", install.InstallRoot, "--data-root", install.DataRoot, "--service-name", install.ServiceName];

    private static string Plist(string label, IEnumerable<string> arguments, string rest) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0"><dict>
          <key>Label</key><string>{Xml(label)}</string>
          <key>ProgramArguments</key><array>{string.Concat(arguments.Select(a => $"<string>{Xml(a)}</string>"))}</array>
        {rest}
        </dict></plist>

        """;

    private static string Xml(string text) => System.Security.SecurityElement.Escape(text);

    // ───── 換版 ─────

    public ApplyResult Apply(HubPackage package, ISetupLog log)
    {
        FileStream guard;
        try
        {
            guard = new FileStream(Path.Combine(install.InstallRoot, "deploy.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return new ApplyResult(ApplyOutcome.Refused, "另一個安裝正在進行");
        }
        using (guard)
        {
            try
            {
                return ApplyLocked(package, log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HubSetupException or InvalidDataException)
            {
                return new ApplyResult(ApplyOutcome.Refused, ex.Message);
            }
        }
    }

    private ApplyResult ApplyLocked(HubPackage package, ISetupLog log)
    {
        var release = package.Release;
        var previous = CurrentRelease;
        var (domain, port, minFree) = HubConfig.Read(File.ReadAllText(install.ConfigFile, Encoding.UTF8));
        if (domain is null)
            return new ApplyResult(ApplyOutcome.Refused, "設定檔裡沒有網域名稱");
        if (previous == release && !ConfigNewerThanService() && IsRunning() && Healthy(package.Build, domain, port, DateTimeOffset.MinValue, out _))
            return new ApplyResult(ApplyOutcome.Installed, "已經是這一版");

        log.Step(35, "正在解開檔案");
        var target = install.ReleaseDir(release);
        if (previous != release)
            Unpack(package, target);

        log.Step(50, "正在檢查新版能不能讀現有的資料");
        var preflight = run.Run(Path.Combine(target, "MyriagentHub"), ["admin", "preflight", "--data", install.DataRoot], PreflightTimeout, RunAs,
            new Dictionary<string, string> { ["TMPDIR"] = Path.Combine(install.DataRoot, "tmp") + "/", ["HOME"] = "/var/empty" });
        if (!preflight.Ok)
        {
            log.Info(preflight.Output);
            return new ApplyResult(ApplyOutcome.Refused, "預檢沒過，原本的版本照常執行");
        }

        var needed = Databases().Sum(SizeOf) + minFree;
        if (Free(install.DataRoot) is { } free && free < needed)
            return new ApplyResult(ApplyOutcome.Refused, $"磁碟空間不夠：剩 {free >> 30} GB，換版前要備份資料庫並保留 {minFree >> 30} GB");

        log.Step(60, "正在停止 Hub");
        if (IsRunning())
        {
            Drain(release);
            // launchd 等 ExitTimeOut 之後會強制結束它，停不下來是一時的：什麼都還沒換，把原本的啟動回來，下次再試
            if (!Stop())
                return Rollback(previous, domain, port, "Hub 停不下來", log) with { Retry = true };
        }

        try
        {
            // 停下之後才列：正常停下時 SQLite 會把 -wal、-shm 併回去並刪掉
            log.Step(65, "正在備份資料庫");
            CopyDatabases(Databases(), release);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Rollback(previous, domain, port, "備份資料庫沒有成功（" + ex.Message + "）", log) with { Retry = true };
        }
        try
        {
            files.ReplaceLink(install.CurrentLink, target);
            log.Step(72, "正在啟動新版");
            var since = Now.AddSeconds(-2);
            Start(target);
            if (WaitHealthy(package.Build, domain, port, since, log) is { } problem)
                return Rollback(previous, domain, port, problem, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HubSetupException)
        {
            return Rollback(previous, domain, port, ex.Message, log);
        }
        Prune(release, previous);
        return new ApplyResult(ApplyOutcome.Installed, $"{release} 執行中");
    }

    /// <summary>服務啟動之後設定檔改過（安裝程式改了網域、使用者自己編輯）：重新啟動才會用到</summary>
    private bool ConfigNewerThanService()
        => Number(ReadJson(Path.Combine(install.StatusDir, "running.json")), "startedAt") is > 0 and var startedAt
            && new DateTimeOffset(File.GetLastWriteTimeUtc(install.ConfigFile)).ToUnixTimeMilliseconds() > startedAt;

    private string[] Databases() => Path.Combine(install.DataRoot, "db") is var folder && Directory.Exists(folder) ? Directory.GetFiles(folder) : [];

    /// <summary>服務還在執行：-wal、-shm 隨時可能不見</summary>
    private static long SizeOf(string file)
    {
        try
        {
            return new FileInfo(file).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private void Unpack(HubPackage package, string target)
    {
        var partial = Path.Combine(install.ReleasesDir, $".partial-{package.Release}-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(partial);
            using (var zip = ZipFile.OpenRead(package.ZipPath))
            {
                foreach (var file in package.Manifest.Files)
                {
                    var destination = Path.Combine(partial, file.Path.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    (zip.GetEntry(file.Path) ?? throw new InvalidDataException("套件裡少了 " + file.Path)).ExtractToFile(destination);
                    using var stream = File.OpenRead(destination);
                    if (Convert.ToHexStringLower(SHA256.HashData(stream)) != file.Sha256)
                        throw new InvalidDataException("解開的檔案雜湊不符：" + file.Path);
                }
            }
            files.Own(partial, null, "u=rwX,go=rX", recursive: true);
            foreach (var program in new[] { "MyriagentHub", "MyriagentHubUpdater" })
                files.Own(Path.Combine(partial, program), null, "755");
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);   // 上次裝到一半留下的（不是目前這一版：呼叫的一方已經確認）
            Directory.Move(partial, target);
            File.Copy(package.ManifestPath, install.ReleaseManifest(package.Release), overwrite: true);
        }
        finally
        {
            if (Directory.Exists(partial))
                Directory.Delete(partial, recursive: true);
        }
    }

    private bool IsRunning() => run.Run("/bin/launchctl", ["print", "system/" + install.ServiceName], Quick) is { Ok: true } state && state.Output.Contains("pid = ", StringComparison.Ordinal);

    private bool IsLoaded(string label) => run.Run("/bin/launchctl", ["print", "system/" + label], Quick).Ok;

    /// <summary>請服務先通知各電腦等一下再連；沒回應也照常往下（服務停止時各電腦自己會重連）</summary>
    private void Drain(string release)
    {
        var id = $"drain-{release}-{Now:yyyyMMddHHmmss}";
        var file = Path.Combine(install.DataRoot, "admin-inbox", "deploy", id + ".json");
        WriteFile(file, JsonSerializer.Serialize(new { id, command = "drain", at = Now.ToUnixTimeMilliseconds() }), RunAs, "600");
        for (var waited = TimeSpan.Zero; waited < DrainWait; waited += TimeSpan.FromMilliseconds(500))
        {
            if (ReadJson(Path.Combine(install.StatusDir, "drain.json")) is { } ack && ack.TryGetProperty("id", out var acked) && acked.GetString() == id)
                return;
            Wait(TimeSpan.FromMilliseconds(500));
        }
        File.Delete(file);
    }

    private bool Stop()
    {
        run.Run("/bin/launchctl", ["bootout", "system/" + install.ServiceName], StopWait);
        for (var waited = TimeSpan.Zero; waited < StopWait; waited += TimeSpan.FromSeconds(1))
        {
            if (!IsLoaded(install.ServiceName))
                return true;
            Wait(TimeSpan.FromSeconds(1));
        }
        return false;
    }

    private void Start(string releaseDir)
    {
        AllowThroughFirewall(Path.Combine(releaseDir, "MyriagentHub"));
        for (var attempt = 1; ; attempt++)
        {
            var result = run.Run("/bin/launchctl", ["bootstrap", "system", ServicePlist], Quick);
            if (result.Ok || IsLoaded(install.ServiceName))
                return;
            // 剛 bootout 完，launchd 還在收尾時會回 5（Input/output error）
            if (attempt >= 5)
                throw new HubSetupException("launchd 不肯啟動服務：" + result.Output.Trim());
            Wait(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>「系統設定 → 網路 → 防火牆」開著時，沒登記的程式收不到連線（每一版的路徑不同，每次都要登記）。防火牆關著時也登記得了</summary>
    private void AllowThroughFirewall(string program)
    {
        const string tool = "/usr/libexec/ApplicationFirewall/socketfilterfw";
        run.Run(tool, ["--add", program], Quick);
        run.Run(tool, ["--unblockapp", program], Quick);
    }

    private void CopyDatabases(IReadOnlyList<string> databases, string release)
    {
        if (databases.Count == 0)
            return;
        var folder = Path.Combine(install.DataRoot, "backups", "predeploy-" + release);
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        // 服務已經停了：-wal 也一起，還原時整組放回去。APFS 上複製是瞬間的（共用磁碟區塊）
        foreach (var file in databases)
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        files.Own(folder, RunAs, "u=rwX,go=", recursive: true);
    }

    private ApplyResult Rollback(string? previous, string domain, int port, string reason, ISetupLog log)
    {
        log.Info("新版沒有通過：" + reason);
        Stop();
        if (previous is null)
        {
            // 第一次安裝：沒有可以退回去的，停在沒有執行，讓人看得到原因、修好再裝一次。連結與服務定義拿掉：
            // 不然重新開機時 launchd 會照樣啟動它，再裝一次也會被當成「已經裝過這一版」
            files.RemoveLink(install.CurrentLink);
            File.Delete(ServicePlist);
            return new ApplyResult(ApplyOutcome.RolledBack, "第一次啟動沒有成功：" + reason);
        }
        log.Step(90, "新版沒有通過檢查，正在換回原本的版本");
        try
        {
            var target = install.ReleaseDir(previous);
            files.ReplaceLink(install.CurrentLink, target);
            var since = Now.AddSeconds(-2);
            Start(target);
            var build = ReleaseIdentity.TryParseRelease(previous, out var identity) ? identity!.Build : string.Empty;
            if (WaitHealthy(build, domain, port, since, log) is not { } problem)
                return new ApplyResult(ApplyOutcome.RolledBack, reason);
            return new ApplyResult(ApplyOutcome.Broken, $"換回 {previous} 之後還是不正常（{problem}）；原因：{reason}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HubSetupException)
        {
            return new ApplyResult(ApplyOutcome.Broken, $"換不回 {previous}：{ex.Message}；原因：{reason}");
        }
    }

    // ───── 健康檢查 ─────

    /// <summary>通過回 null，等到時限還沒過就回最後的原因</summary>
    private string? WaitHealthy(string build, string domain, int port, DateTimeOffset since, ISetupLog log)
    {
        string? why = null;
        var limit = Now + HealthWait;
        do
        {
            if (Healthy(build, domain, port, since, out why))
            {
                log.Info("健康檢查通過");
                return null;
            }
            Wait(TimeSpan.FromSeconds(1));
        }
        while (Now < limit);
        return why;
    }

    /// <summary>三項都要成立：這次啟動寫的 running.json 是這一版、隔離自檢通過、/healthz 回的也是這一版（憑證這時可能還是自簽的，只連自己這台）</summary>
    private bool Healthy(string build, string domain, int port, DateTimeOffset since, out string? why)
    {
        var running = ReadJson(Path.Combine(install.StatusDir, "running.json"));
        if (Text(running, "build") != build || Text(running, "state") != "running" || Number(running, "startedAt") < since.ToUnixTimeMilliseconds())
        {
            why = "服務還沒啟動完成";
            return false;
        }
        var selftest = ReadJson(Path.Combine(install.StatusDir, "selftest.json"));
        if (selftest is null || Number(selftest, "at") < since.ToUnixTimeMilliseconds())
        {
            why = "隔離自檢還沒做完";
            return false;
        }
        if (!selftest.Value.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
        {
            why = "隔離自檢沒過：" + string.Join("、", Failures(selftest.Value));
            return false;
        }
        var health = run.Run("/usr/bin/curl", ["-sk", "--noproxy", "*", "--max-time", "5", "--resolve", $"{domain}:{port}:127.0.0.1", $"https://{domain}:{port}/healthz"], Quick);
        if (!health.Ok || !health.Output.Contains($"\"build\":\"{build}\"", StringComparison.Ordinal))
        {
            why = "/healthz 沒有回應這一版" + (health.Output.Trim() is { Length: > 0 } text ? "：" + text[..Math.Min(text.Length, 200)] : string.Empty);
            return false;
        }
        why = null;
        return true;
    }

    private static IEnumerable<string> Failures(JsonElement selftest) => selftest.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Array
        ? checks.EnumerateArray().Where(c => c.TryGetProperty("pass", out var pass) && pass.ValueKind == JsonValueKind.False)
            .Select(c => c.TryGetProperty("name", out var name) ? name.GetString() ?? "?" : "?").Take(5)
        : [];

    private static string? Text(JsonElement? json, string name) => json is { } o && o.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long Number(JsonElement? json, string name) => json is { } o && o.TryGetProperty(name, out var value) && value.TryGetInt64(out var n) ? n : 0;

    private static JsonElement? ReadJson(string path)
    {
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path, Encoding.UTF8)) is { ValueKind: JsonValueKind.Object } json ? json : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    // ───── 收尾 ─────

    private void Prune(string current, string? previous)
    {
        try
        {
            var releases = Directory.GetDirectories(install.ReleasesDir).Select(d => Path.GetFileName(d)!)
                .Where(n => ReleaseIdentity.TryParseRelease(n, out _))
                .OrderByDescending(n => ReleaseIdentity.TryParseRelease(n, out var id) ? id!.Version : default).ToList();
            foreach (var old in releases.Where(r => r != current && r != previous).Skip(KeepReleases - 2))
            {
                run.Run("/usr/libexec/ApplicationFirewall/socketfilterfw", ["--remove", Path.Combine(install.ReleaseDir(old), "MyriagentHub")], Quick);
                Directory.Delete(install.ReleaseDir(old), recursive: true);
                File.Delete(install.ReleaseManifest(old));
            }
            var backups = Path.Combine(install.DataRoot, "backups");
            foreach (var old in Directory.GetDirectories(backups, "predeploy-*").OrderByDescending(Directory.GetCreationTimeUtc).Skip(KeepPredeploy))
                Directory.Delete(old, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清不掉舊版不影響新版，下次再清
        }
    }

    public void RegisterSchedule(string version, ISetupLog log)
    {
        // WatchPaths 要有資料夾才看得到裡面的檔出現
        var requests = Path.GetDirectoryName(install.RequestFile)!;
        Directory.CreateDirectory(requests);
        files.Own(requests, RunAs, "700");
        var definition = UpdaterDefinition();
        if (File.Exists(UpdaterPlist) && File.ReadAllText(UpdaterPlist, Encoding.UTF8) == definition && IsLoaded(UpdaterLabel))
            return;
        WriteFile(UpdaterPlist, definition, null, "644");
        // 自己就是這個工作叫起來的時候不能重新登記自己（會把自己結束掉）：檔案換好，下次開機生效
        if (Environment.GetEnvironmentVariable("XPC_SERVICE_NAME") == UpdaterLabel)
            return;
        run.Run("/bin/launchctl", ["bootout", "system/" + UpdaterLabel], Quick);
        var result = run.Run("/bin/launchctl", ["bootstrap", "system", UpdaterPlist], Quick);
        if (!result.Ok && !IsLoaded(UpdaterLabel))
            throw new HubSetupException("登記自動更新沒有成功：" + result.Output.Trim());
        log.Info("自動更新已登記：" + UpdaterLabel);
    }

    public void Uninstall(bool deleteData, ISetupLog log)
    {
        log.Step(20, "正在停止 Hub");
        if (IsLoaded(install.ServiceName) && !Stop())
            throw new HubSetupException("Hub 停不下來");
        // 每一版各登記過一次（路徑不同），留著的舊版也要一起拿掉
        foreach (var release in Directory.Exists(install.ReleasesDir) ? Directory.GetDirectories(install.ReleasesDir) : [])
            run.Run("/usr/libexec/ApplicationFirewall/socketfilterfw", ["--remove", Path.Combine(release, "MyriagentHub")], Quick);
        log.Step(60, "正在移除檔案");
        run.Run("/bin/launchctl", ["bootout", "system/" + UpdaterLabel], Quick);
        File.Delete(ServicePlist);
        File.Delete(UpdaterPlist);
        if (Directory.Exists(install.InstallRoot))
            Directory.Delete(install.InstallRoot, recursive: true);
        if (!deleteData)
            return;
        if (Directory.Exists(install.DataRoot))
            Directory.Delete(install.DataRoot, recursive: true);
        if (RunAs == ServiceUser)
        {
            // macOS 只讓有「完全取用磁碟」的程式刪帳號：刪不掉就和群組一起留著（隱藏、不能登入、沒有檔案），再安裝時沿用
            if (run.Run("/usr/bin/dscl", [".", "-delete", "/Users/" + ServiceUser], Quick).Ok)
                run.Run("/usr/bin/dscl", [".", "-delete", "/Groups/" + ServiceUser], Quick);
            else
                log.Info($"服務帳號 {ServiceUser} 留在這台（macOS 不允許安裝程式刪除帳號）。");
        }
    }

    private void WriteFile(string path, string content, string? user, string mode)
    {
        var temp = path + ".tmp";
        File.Delete(temp);
        // 先收好權限才寫內容（初始密碼不能有一瞬間別人讀得到）
        using (File.Create(temp))
        {
        }
        files.Own(temp, user, mode);
        File.WriteAllText(temp, content, Utf8);
        File.Move(temp, path, overwrite: true);
    }

    private static long? FreeBytes(string path)
    {
        try
        {
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>真的 macOS</summary>
internal sealed class MacFiles(ICommandRunner run) : IMacFiles
{
    public bool IsRoot => geteuid() == 0;

    public string? LinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void ReplaceLink(string link, string target)
    {
        var temp = link + ".new";
        File.Delete(temp);
        File.CreateSymbolicLink(temp, target);
        if (rename(temp, link) != 0)
            throw new IOException($"換不了 {link}（errno {Marshal.GetLastPInvokeError()}）");
    }

    public void RemoveLink(string link)
    {
        if (LinkTarget(link) is not null)
            File.Delete(link);
    }

    public void Own(string path, string? user, string mode, bool recursive = false)
    {
        // -h、-P：遇到符號連結改的是連結本身，不跟過去
        string[] depth = recursive ? ["-R", "-P"] : ["-h"];
        Check(run.Run("/usr/sbin/chown", [.. depth, user is null ? "root:wheel" : user + ":" + user, path], TimeSpan.FromMinutes(2)));
        Check(run.Run("/bin/chmod", [.. recursive ? new[] { "-R", "-P" } : ["-h"], mode, path], TimeSpan.FromMinutes(2)));
    }

    private static void Check(CommandResult result)
    {
        if (!result.Ok)
            throw new IOException("改不了檔案的權限：" + result.Output.Trim());
    }

    [DllImport("libSystem.dylib")]
    private static extern uint geteuid();

    [DllImport("libSystem.dylib", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int rename(string from, string to);
}
