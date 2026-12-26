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
    public void 讀得到這台真的launchd()
    {
        var running = LaunchdRules.ParseList(MacTool.Run("/bin/launchctl", "list"));
        Assert.True(running.Count > 50, $"只讀到 {running.Count} 個");
        Assert.Contains(running, p => p.Value.Pid > 0);
    }
}
