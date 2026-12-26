using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Myriagent.Agents;
using Myriagent.Cli;
using Myriagent.Core;
using Myriagent.Platform;
using Myriagent.Remote;
using Myriagent.Schedules;
using Myriagent.Security;
using Myriagent.Sync;
using Xunit;
using R = Myriagent.Sync.RemoteFileGuardReasons;

namespace Myriagent.Mac.Tests;

/// <summary>別的裝置來讀這台的檔（守門員）、這台的秘密與金鑰、launchd 的排程、找 CLI</summary>
public sealed class FilesAndSecretsTests : IDisposable
{
    private readonly TestFolder temp = new();
    private readonly string home;
    private readonly string repo;

    public FilesAndSecretsTests()
    {
        home = temp.Dir("home");
        repo = temp.Dir("home/repo");
        AppPaths.Override(temp.Dir("home/Library/Application Support/Myriagent"));
    }

    public void Dispose()
    {
        AppPaths.Override(null);
        temp.Dispose();
    }

    private async Task<string?> OpenAsync(string path, RemoteFilePurpose purpose = RemoteFilePurpose.List)
    {
        var folders = new RemoteFolderContext(home, Path.Combine(home, "Library/Application Support"), null, AppPaths.Root, []);
        var scope = new RemoteFileScope("c1", [repo], new HashSet<string>([path]), folders);
        var opened = await RemoteFileGuard.CreateDefault().OpenAsync(path, purpose, scope, 1024 * 1024, TestContext.Current.CancellationToken);
        opened.File?.Dispose();
        return opened.Reason;
    }

    private static void Ln(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/ln", arguments))!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task 守門員_工作資料夾裡的給_連到別處的不給()
    {
        Assert.Null(await OpenAsync(temp.File("home/repo/圖 1.png")));
        Assert.Equal(R.NotFound, await OpenAsync(Path.Combine(repo, "沒有.png")));
        Assert.Equal(R.Scope, await OpenAsync(temp.File("home/other/a.txt")));

        var secret = temp.File("home/.ssh/id_ed25519", "私鑰");
        Assert.NotNull(await OpenAsync(secret, RemoteFilePurpose.Media));
        // 換個名字連進工作資料夾：符號連結、整個資料夾的連結、硬連結
        Ln("-s", secret, Path.Combine(repo, "a.png"));
        Assert.Equal(R.Reparse, await OpenAsync(Path.Combine(repo, "a.png")));
        Ln("-s", Path.Combine(home, "other"), Path.Combine(repo, "folder"));
        Assert.Equal(R.Reparse, await OpenAsync(Path.Combine(repo, "folder", "a.txt")));
        Ln(secret, Path.Combine(repo, "b.txt"));
        Assert.Equal(R.HardLink, await OpenAsync(Path.Combine(repo, "b.txt")));
    }

    [Fact]
    public void 秘密加密存放_只有自己讀得到_動過就解不開()
    {
        byte[] entropy = [1, 2, 3], plain = Encoding.UTF8.GetBytes("權杖");
        var sealed1 = MacSecrets.Protect(plain, entropy);
        Assert.Equal(plain, MacSecrets.Unprotect(sealed1, entropy));
        Assert.NotEqual(sealed1, MacSecrets.Protect(plain, entropy));
        Assert.ThrowsAny<CryptographicException>(() => MacSecrets.Unprotect(sealed1, [9]));
        sealed1[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => MacSecrets.Unprotect(sealed1, entropy));
        Assert.ThrowsAny<CryptographicException>(() => MacSecrets.Unprotect([1], entropy));
        Assert.Equal(MacSecrets.Private, File.GetUnixFileMode(Path.Combine(MacSecrets.Folder, "secrets.key")));
    }

    [Fact]
    public void 金鑰檔壞掉時說出來_不悄悄換一把()
    {
        byte[] entropy = [1];
        var sealed1 = MacSecrets.Protect([7], entropy);
        var path = Path.Combine(MacSecrets.Folder, "secrets.key");
        var key = File.ReadAllBytes(path);
        AppPaths.Override(temp.Dir("home/other-data"));   // 換資料夾：記在記憶體的那一把不算
        var other = Path.Combine(MacSecrets.Folder, "secrets.key");
        Directory.CreateDirectory(MacSecrets.Folder);
        File.WriteAllBytes(other, key[..8]);
        Assert.ThrowsAny<CryptographicException>(() => MacSecrets.Protect([7], entropy));
        Assert.Equal(8, new FileInfo(other).Length);
        File.WriteAllBytes(other, key);
        Assert.Equal([7], MacSecrets.Unprotect(sealed1, entropy));
    }

    [Fact]
    public void 其他電腦來的檔標成從網路下載_不多出一個檔()
    {
        var path = temp.File("home/repo/報表.xlsx");
        Assert.True(MarkOfTheWeb.Mark(path));
        Assert.StartsWith("0081;", MacTool.Run("/usr/bin/xattr", "-p", "com.apple.quarantine", path));
        Assert.Equal([path], Directory.GetFiles(repo));
        Assert.False(MarkOfTheWeb.Mark(Path.Combine(repo, "沒有.docx")));
    }

    [Fact]
    public void 裝置金鑰_建立_重新開啟_刪除()
    {
        var name = DeviceKey.NewKeyName();
        string spki;
        using (var key = DeviceKey.Create(name, tryTpm: true))
            spki = key.PublicSpki;
        Assert.Equal(MacSecrets.Private, File.GetUnixFileMode(Path.Combine(MacSecrets.Folder, name + ".p8")));
        using (var again = DeviceKey.Open(name, PairingRules.KeyStorageSoftware))
            Assert.Equal(spki, again!.PublicSpki);
        Assert.True(DeviceKey.Delete(name, PairingRules.KeyStorageSoftware));
        Assert.Null(DeviceKey.Open(name, PairingRules.KeyStorageSoftware));
    }

    [Fact]
    public void 找得到真的CLI_npm裝的跟著連結走()
    {
        var bin = temp.Dir("home/.local/bin");
        var real = temp.File("home/.local/share/claude/versions/2.1.358");
        Ln("-s", real, Path.Combine(bin, "claude"));
        string? Target(string p) => new FileInfo(p).ResolveLinkTarget(true)?.FullName;
        var native = CliLocator.Resolve(AgentProvider.Claude, [temp.Dir("empty"), bin], File.Exists, Target, bin, "/none")!;
        Assert.Equal((CliInstallKind.Native, Path.Combine(bin, "claude")), (native.Kind, native.Launcher.FileName));

        var prefix = temp.Dir("home/npm");
        var script = temp.File("home/npm/lib/node_modules/@openai/codex/bin/codex.js");
        temp.File("home/npm/bin/node");
        Ln("-s", script, Path.Combine(prefix, "bin", "codex"));
        var npm = CliLocator.Resolve(AgentProvider.Codex, [Path.Combine(prefix, "bin")], File.Exists, Target, bin, "/none")!;
        Assert.Equal((CliInstallKind.Npm, prefix, Path.Combine(prefix, "bin", "node")), (npm.Kind, npm.NpmPrefix, npm.Launcher.FileName));
        Assert.Null(CliLocator.NpmPrefixOf("/opt/homebrew/bin/codex"));
    }

    [Fact]
    public void 從Finder打開時補上登入殼層的PATH()
    {
        var merged = MacEnvironment.Merge("/usr/bin:/bin", "/opt/homebrew/bin:/usr/bin", "/Users/me", p => p != "/usr/local/bin").Split(':');
        Assert.Contains("/opt/homebrew/bin", merged);
        Assert.Equal(merged.Distinct(), merged);
        Assert.DoesNotContain("/usr/local/bin", merged);
        Assert.False(MacEnvironment.LaunchedFromShell("/usr/bin:/bin:/usr/sbin:/sbin"));
    }

    [Fact]
    public void 登入殼層的PATH_讀到第二個記號就好_不等輸出結束()
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", $"echo 歡迎; printf '%s/a:/b%s' {MacEnvironment.Marker} {MacEnvironment.Marker}; sleep 20"]) { RedirectStandardOutput = true })!;
        var clock = Stopwatch.StartNew();
        Assert.Equal("/a:/b", MacEnvironment.ReadBetweenMarkers(process.StandardOutput, TimeSpan.FromSeconds(8), out var timedOut));
        Assert.False(timedOut);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 4);
        Assert.Null(MacEnvironment.ReadBetweenMarkers(process.StandardOutput, TimeSpan.FromMilliseconds(300), out timedOut));
        Assert.True(timedOut);
        process.Kill();
        Assert.Null(MacEnvironment.ReadBetweenMarkers(new StringReader("沒有記號"), TimeSpan.FromSeconds(1), out timedOut));
        Assert.False(timedOut);
    }

    [Fact]
    public void launchd的次數變了就是執行過()
    {
        var now = new DateTime(2026, 12, 26, 9, 0, 0);
        var tracker = new LaunchdRunTracker();
        Assert.Equal((null, true), tracker.Observe("a", new LaunchdService(12, true), false, now));   // 第一次看到：跑過，不知道什麼時候
        Assert.Equal((null, true), tracker.Observe("a", new LaunchdService(12, true), false, now.AddMinutes(1)));
        Assert.Equal((now.AddMinutes(2), true), tracker.Observe("a", new LaunchdService(13, true), false, now.AddMinutes(2)));
        Assert.Equal((now.AddMinutes(2), true), tracker.Observe("a", new LaunchdService(13, true), false, now.AddMinutes(3)));
        Assert.Equal((now.AddMinutes(2), true), tracker.Observe("a", new LaunchdService(0, false), false, now.AddMinutes(4)));   // 重新載入
        Assert.Equal((now.AddMinutes(5), true), tracker.Observe("a", new LaunchdService(1, true), false, now.AddMinutes(5)));
        Assert.Equal((null, false), tracker.Observe("b", new LaunchdService(0, false), false, now));
        Assert.Equal((null, false), tracker.Observe("c", null, false, now));

        Assert.Equal(new LaunchdService(12793, true), LaunchdRules.ParseService("gui/501/x = {\n\tstate = not running\n\truns = 12793\n\tlast exit code = 0\n\tspawn type = daemon\n}"));
        Assert.Equal(new LaunchdService(1, false), LaunchdRules.ParseService("x = {\n\truns = 1\n\tpid = 3\n\tlast exit code = (never exited)\n}"));
        Assert.Null(LaunchdRules.ParseService(null));
        // 沒寫的欄位是「每一個」；Day 與 Weekday 都寫是任一個符合；下次執行由這些推算，StartInterval 不知道基準
        static ScheduleDefinition Job(params (string Key, long Value)[] calendar)
            => LaunchdRules.ToDefinition(new() { ["StartCalendarInterval"] = calendar.ToDictionary(c => c.Key, c => (object?)c.Value) });
        var noon = DateTime.Today.AddHours(12);
        Assert.Equal("每天 03:30", ScheduleTriggerRules.Describe(Job(("Hour", 3), ("Minute", 30)).Triggers));
        Assert.Equal(DateTime.Today.AddDays(1).AddHours(3.5), LaunchdRules.NextRun(Job(("Hour", 3), ("Minute", 30)), noon));
        Assert.Equal("每天 03:00 起 每 1 分鐘，持續 1 小時", ScheduleTriggerRules.Describe(Job(("Hour", 3)).Triggers));
        Assert.Equal(noon.AddMinutes(5), LaunchdRules.NextRun(Job(("Minute", 5)), noon));
        Assert.Equal(2, Job(("Day", 1), ("Weekday", 1), ("Hour", 3), ("Minute", 0)).Triggers.Count);
        Assert.True(LaunchdRules.NextRun(Job(("Day", 1), ("Hour", 3), ("Minute", 0)), noon) is { Day: 1, Hour: 3 });
        var interval = LaunchdRules.ToDefinition(new() { ["StartInterval"] = 300L });
        Assert.Equal("每 5 分鐘", ScheduleTriggerRules.Describe(interval.Triggers));
        Assert.Null(LaunchdRules.NextRun(interval, noon));
        Assert.Equal((0, 78, ScheduleResultRules.Terminated, 139), (LaunchdRules.ResultOf(0), LaunchdRules.ResultOf(78), LaunchdRules.ResultOf(-15), LaunchdRules.ResultOf(-11)));
    }

    /// <summary>真的 launchd：在暫存的家目錄放一個工作（檔名和名稱不同），啟用、執行、讀、停用，最後卸下</summary>
    [Fact]
    public async Task launchd的工作_啟用_執行_讀到結果_停用()
    {
        const string label = "app.myriagent.test";
        var agents = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
        Assert.SkipUnless(agents.StartsWith("/private/tmp/", StringComparison.Ordinal), agents);
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents, "別的檔名.plist"), $"<plist version=\"1.0\"><dict><key>Label</key><string>{label}</string><key>ProgramArguments</key><array><string>/bin/sh</string><string>-c</string><string>exit 3</string></array></dict></plist>");
        IScheduleReader reader = new LaunchdReader();
        ScheduledTaskInfo Read() => Assert.Single(reader.Scan(TestContext.Current.CancellationToken).Tasks, t => t.Path == "\\" + label);
        try
        {
            reader.SetEnabled("\\" + label, true);
            reader.SetEnabled("\\" + label, true);   // 已經載入的再按一次不是錯誤
            var before = Read();
            Assert.Equal((ScheduledTaskState.Ready, true, false), (before.State, before.Enabled, before.Ran));
            reader.Run("\\" + label);
            Assert.True(await TestFolder.UntilAsync(() => Read() is { Ran: true, LastResult: 3 }));
            Assert.NotNull(Read().LastRun);
            reader.SetEnabled("\\" + label, false);
            Assert.Equal((ScheduledTaskState.Disabled, false), (Read().State, Read().Enabled));
            Assert.Throws<InvalidOperationException>(() => reader.Run("\\" + label));
        }
        finally
        {
            File.Delete(Path.Combine(agents, "別的檔名.plist"));
            reader.SetEnabled("\\" + label, false);
            reader.SetEnabled("\\" + label, true);   // 檔已經刪了，不會再載入：只把「停用」的登記改回來
        }
    }

    [Fact]
    public void 讀得到這台真的launchd()
    {
        var running = LaunchdRules.ParseList(MacTool.Run("/bin/launchctl", "list"));
        Assert.True(running.Count > 50, $"只讀到 {running.Count} 個");
        Assert.Contains(running, p => p.Value.Pid > 0);
    }
}
