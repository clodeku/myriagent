using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Myriagent.Security;
using Myriagent.Update;

namespace MyriagentHubUpdater.Tests;

/// <summary>用完就刪的暫存資料夾</summary>
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "myriagent-hubupdater-" + Guid.NewGuid().ToString("N"))).FullName;

    public string Sub(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal sealed class ListLog : ISetupLog
{
    public List<string> Lines { get; } = [];

    public void Step(int percent, string text) => Lines.Add($"@step {percent} {text}");

    public void Info(string text) => Lines.Add(text);

    public List<string> Logins { get; } = [];

    public List<string> Urls { get; } = [];

    public void Tell(string key, string value) => (key == SetupLog.LoginKey ? Logins : Urls).Add(value);
}

/// <summary>以測試金鑰簽的 Hub 套件</summary>
internal sealed class PackageFactory : IDisposable
{
    private readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public PackageFactory() => Key = new ReleaseKey(ReleaseManifestRules.ComputeKid(P256KeyRules.ExportSpki(key)), P256KeyRules.ExportSpki(key));

    public ReleaseKey Key { get; }

    public static string ReleaseOf(int patch) => $"0.2.{patch}-{patch:x7}";

    /// <summary>寫成三個檔，回資料夾</summary>
    public string Write(string folder, int patch, string? platform = ReleasePlatforms.Mac, ReleaseProduct? product = null, Dictionary<string, string>? extra = null)
    {
        product ??= ReleaseProduct.Hub;
        Directory.CreateDirectory(folder);
        ReleaseIdentity.TryParseRelease(ReleaseOf(patch), out var identity);
        var contents = new Dictionary<string, string>
        {
            [product.EntryOf(platform)] = "hub " + patch,
            [platform == null ? "MyriagentHubUpdater.exe" : "MyriagentHubUpdater"] = "updater " + patch,
            ["wwwroot/auth.html"] = "page",
        };
        foreach (var (path, text) in extra ?? [])
            contents[path] = text;
        var names = ReleasePackageRules.FileNames(ReleaseOf(patch), platform, product);
        var zipPath = Path.Combine(folder, names.Zip);
        var files = new List<ReleaseFile>();
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var (path, text) in contents.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(bytes);
                files.Add(new ReleaseFile(path, bytes.Length, ReleaseManifestRules.Sha256Hex(bytes)));
            }
        }
        var manifest = ReleaseManifestRules.Build(identity!, identity!.Build + new string('0', 33), DateTimeOffset.UnixEpoch, product.EntryOf(platform),
            new ReleaseRuntime(ReleaseRuntimeRules.BundledFramework, new ReleaseVersion(10, 0, 16)), 1, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zipPath))), files, platform, product);
        File.WriteAllBytes(Path.Combine(folder, names.Manifest), manifest);
        File.WriteAllText(Path.Combine(folder, names.Signature), ReleaseManifestRules.SerializeSignature(ReleaseManifestRules.Sign(manifest, key, product)));
        return folder;
    }

    public HubPackageSource Source(string? platform = ReleasePlatforms.Mac) => new([Key], platform);

    public void Dispose() => key.Dispose();
}

/// <summary>假的 GitHub Releases：<see cref="Latest"/> 指到資料夾裡的檔</summary>
internal sealed class FakeGitHub(string folder) : HttpMessageHandler
{
    public string? Latest { get; set; }

    public bool Down { get; set; }

    public int Downloads { get; private set; }

    public PublicReleaseFeed Feed() => new(new HttpClient(this, disposeHandler: false), "owner/app");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down)
            throw new HttpRequestException("沒有網路");
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/releases/latest", StringComparison.Ordinal))
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://github.com/owner/app/releases" + (Latest is null ? string.Empty : "/tag/v" + Latest));
            return Task.FromResult(redirect);
        }
        var file = Path.Combine(folder, Path.GetFileName(path));
        if (!File.Exists(file))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        Downloads++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(file)) });
    }
}

/// <summary>假的 launchd、dscl、curl 與 Hub：服務啟動時寫 running.json、selftest.json，/healthz 回 current 指到的那一版</summary>
internal sealed class FakeMac(HubInstall install) : ICommandRunner, IMacFiles
{
    private readonly HashSet<string> loaded = [];
    private readonly Dictionary<string, string> accounts = [];
    private string? link;
    private string runningBuild = string.Empty;

    public List<string> Commands { get; } = [];

    /// <summary>這幾版啟動之後不正常（healthz 沒回應）</summary>
    public HashSet<string> Broken { get; } = [];

    public bool PreflightFails { get; set; }

    /// <summary>還要叫幾次停止才停得下來（launchd 等它自己結束、超過時間才強制結束）</summary>
    public int StopsNeeded { get; set; } = 1;

    /// <summary>登記自動更新的排程失敗</summary>
    public bool UpdaterRejected { get; set; }

    /// <summary>macOS 不讓沒有「完全取用磁碟」的程式刪帳號</summary>
    public bool AccountsProtected { get; set; }

    public IReadOnlyDictionary<string, string> Accounts => accounts;

    public long FreeSpace { get; set; } = 100L << 30;

    public bool Root { get; set; } = true;

    public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 4, 30, 0, TimeSpan.FromHours(8));

    public Dictionary<string, string> Owners { get; } = [];

    public bool ServiceRunning => loaded.Contains(install.ServiceName);

    public bool IsRoot => Root;

    public string? LinkTarget(string path) => path == install.CurrentLink ? link : null;

    public void ReplaceLink(string path, string target) => link = target;

    public void RemoveLink(string path) => link = null;

    public void Own(string path, string? user, string mode, bool recursive = false) => Owners[path] = $"{user ?? "root"} {mode}{(recursive ? " -R" : string.Empty)}";

    public MacHubPlatform Platform(string daemons)
    {
        Directory.CreateDirectory(daemons);
        return new MacHubPlatform(install, this, this, () => Now, time => Now += time) { PlistDirectory = daemons, Free = _ => FreeSpace };
    }

    public CommandResult Run(string file, IReadOnlyList<string> args, TimeSpan timeout, string? user = null, IReadOnlyDictionary<string, string>? environment = null, Action<string>? onLine = null)
    {
        Commands.Add($"{(user is null ? string.Empty : user + "$ ")}{Path.GetFileName(file)} {string.Join(' ', args)}");
        switch (Path.GetFileName(file))
        {
            case "launchctl":
                var label = args[1].Replace("system/", string.Empty, StringComparison.Ordinal);
                switch (args[0])
                {
                    case "print":
                        return loaded.Contains(label) ? new CommandResult(0, "state = running\n\tpid = 42\n") : new CommandResult(113, "Could not find service");
                    case "bootout":
                        if (!loaded.Contains(label))
                            return new CommandResult(3, "No such process");
                        if (label == install.ServiceName && StopsNeeded > 1)
                        {
                            StopsNeeded--;
                            return new CommandResult(0, "");
                        }
                        loaded.Remove(label);
                        if (label == install.ServiceName)
                        {
                            // 正常停下時 SQLite 併回主檔並刪掉這兩個
                            foreach (var name in new[] { "hub.db-wal", "hub.db-shm" })
                                File.Delete(Path.Combine(install.DataRoot, "db", name));
                        }
                        return new CommandResult(0, "");
                    default:
                        var service = Path.GetFileNameWithoutExtension(args[2]);
                        if (UpdaterRejected && service != install.ServiceName)
                            return new CommandResult(5, "Input/output error");
                        loaded.Add(service);
                        if (service == install.ServiceName)
                            StartHub();
                        return new CommandResult(0, "");
                }
            case "dscl":
                switch (args[1])
                {
                    case "-create" when args.Count == 5 && args[3] == "PrimaryGroupID":
                        accounts[args[2]] = args[4];
                        break;
                    case "-delete" when AccountsProtected && args[2].StartsWith("/Users/", StringComparison.Ordinal):
                        return new CommandResult(40, "eDSPermissionError");
                    case "-delete":
                        accounts.Remove(args[2]);
                        break;
                }
                return args[1] switch
                {
                    "-read" => accounts.TryGetValue(args[2], out var gid) ? new CommandResult(0, "PrimaryGroupID: " + gid + "\n") : new CommandResult(56, "eDSRecordNotFound"),
                    "-list" => new CommandResult(0, args[2] == "/Users" ? "_www 70\nroot 0\nnobody -2\n_x 400\n" : "staff 20\n_y 399\n"),
                    _ => new CommandResult(0, ""),
                };
            case "curl":
                return loaded.Contains(install.ServiceName) && !Broken.Contains(runningBuild) ? new CommandResult(0, $"{{\"status\":\"ok\",\"build\":\"{runningBuild}\"}}") : new CommandResult(7, "");
            case "MyriagentHub":
                return PreflightFails ? new CommandResult(1, "{\"ok\":false}") : new CommandResult(0, "{\"ok\":true}");
            default:
                return new CommandResult(0, "");
        }
    }

    private void StartHub()
    {
        var release = Path.GetFileName(link!);
        runningBuild = release[(release.IndexOf('-') + 1)..];
        Directory.CreateDirectory(install.StatusDir);
        Directory.CreateDirectory(Path.Combine(install.DataRoot, "db"));
        File.WriteAllText(Path.Combine(install.DataRoot, "db", "hub.db"), "資料 " + release);
        foreach (var name in new[] { "hub.db-wal", "hub.db-shm" })
            File.WriteAllText(Path.Combine(install.DataRoot, "db", name), "執行中才有");
        var at = Now.ToUnixTimeMilliseconds();
        File.WriteAllText(Path.Combine(install.StatusDir, "running.json"), JsonSerializer.Serialize(new { state = "running", build = runningBuild, startedAt = at }));
        File.WriteAllText(Path.Combine(install.StatusDir, "selftest.json"), JsonSerializer.Serialize(new { ok = true, at, checks = Array.Empty<object>() }));
    }
}
