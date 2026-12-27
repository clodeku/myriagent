using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Myriagent.Update;

namespace MyriagentHubUpdater;

/// <summary>
/// Windows：安裝與換版的每一步都是套件裡帶的 PowerShell 腳本（<c>setup/</c>，和 docs/hub-setup.md 從原始碼安裝時用的是同一份），
/// 這裡只負責取出、執行、解讀結果。腳本從驗過的套件取出、放在只有系統管理員寫得進去的資料夾
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsHubPlatform(HubInstall install, ICommandRunner run) : IHubPlatform
{
    private const string SetupFolder = "setup";

    private const string ErrorPrefix = "ERROR ";

    /// <summary>服務隔離自檢與憑證都要時間，另外大的資料庫要複製：整個換版最多等這麼久</summary>
    private static readonly TimeSpan ApplyTimeout = TimeSpan.FromMinutes(40);

    private static readonly TimeSpan StepTimeout = TimeSpan.FromMinutes(10);

    public bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public bool PrepareOnUpdate => false;

    public string? CurrentRelease
    {
        get
        {
            try
            {
                var target = new DirectoryInfo(install.CurrentLink).LinkTarget;
                var name = target is null ? null : Path.GetFileName(Path.TrimEndingDirectorySeparator(target));
                return ReleaseIdentity.TryParseRelease(name, out _) ? name : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    public void Prepare(HubPackage package, SetupRequest request, ISetupLog log)
    {
        var existing = File.Exists(install.ConfigFile) ? File.ReadAllText(install.ConfigFile, Encoding.UTF8) : null;
        var domain = request.Domain ?? HubConfig.Read(existing).Domain ?? throw new HubSetupException("還沒有設定網域名稱。");
        var config = HubConfig.Build(existing, request.Domain, request.Email, install.DataRoot, request.Port);
        List<string> args = ["-InstallRoot", install.InstallRoot, "-DataRoot", install.DataRoot, "-ServiceName", install.ServiceName, "-Domain", domain];
        var result = Script(package, "Setup-MyriagentHub.ps1", args, StepTimeout, log);
        if (!result.Ok)
            throw new HubSetupException("建立服務沒有成功：" + Reason(result.Output));
        // 設定檔由這裡寫（腳本只在沒有時寫一份最小的）：資料夾這時已經收好權限
        if (!HubConfig.SameSettings(existing, config))
        {
            var temp = install.ConfigFile + ".tmp";
            File.WriteAllText(temp, config, new UTF8Encoding(false));
            File.Move(temp, install.ConfigFile, overwrite: true);
        }
        if (InitialLogin.Needed(install))
            File.WriteAllText(install.InitialPasswordFile, InitialLogin.Generate() + "\n", new UTF8Encoding(false));
    }

    public ApplyResult Apply(HubPackage package, ISetupLog log)
    {
        var free = HubConfig.Read(File.Exists(install.ConfigFile) ? File.ReadAllText(install.ConfigFile, Encoding.UTF8) : null).MinFreeBytes;
        (string Detail, bool Retry)? summary = null;
        var result = Script(package, "Install-MyriagentHubRelease.ps1",
        [
            "-Zip", package.ZipPath, "-Manifest", package.ManifestPath,
            "-ZipSha256", package.Manifest.ZipSha256, "-ManifestSha256", ReleaseManifestRules.Sha256Hex(File.ReadAllBytes(package.ManifestPath)),
            "-ExpectedBuild", package.Build, "-InstallRoot", install.InstallRoot, "-DataRoot", install.DataRoot, "-ServiceName", install.ServiceName,
            "-MinFreeGB", Math.Clamp((free + (1L << 30) - 1) >> 30, 1, 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-HealthTimeoutSec", "90",
        ], ApplyTimeout, log, line => summary = ResultOf(line) ?? summary);
        var detail = summary?.Detail ?? Reason(result.Output);
        var retry = summary?.Retry ?? false;
        return result.ExitCode switch
        {
            0 => new ApplyResult(ApplyOutcome.Installed, detail),
            1 => new ApplyResult(ApplyOutcome.Refused, detail),
            2 => new ApplyResult(ApplyOutcome.RolledBack, detail, retry),
            _ => new ApplyResult(ApplyOutcome.Broken, detail, retry),
        };
    }

    public void RegisterSchedule(string version, ISetupLog log)
    {
        var folder = Path.Combine(install.CurrentLink, SetupFolder);
        var result = PowerShell(Path.Combine(folder, "Register-HubUpdater.ps1"),
            ["-InstallRoot", install.InstallRoot, "-DataRoot", install.DataRoot, "-ServiceName", install.ServiceName, "-Version", version], StepTimeout, log);
        if (!result.Ok)
            throw new HubSetupException("登記自動更新沒有成功：" + Reason(result.Output));
    }

    public void Uninstall(bool deleteData, ISetupLog log)
    {
        // 自己就在要刪的資料夾裡：腳本先複製到只有系統管理員寫得進去的暫存資料夾再執行，由它等這個程序結束後刪資料夾
        var temp = CreatePrivateFolder();
        var script = Path.Combine(temp, "Uninstall-MyriagentHub.ps1");
        foreach (var name in new[] { "Uninstall-MyriagentHub.ps1", "HubSetupCommon.ps1" })
            File.Copy(Path.Combine(install.CurrentLink, SetupFolder, name), Path.Combine(temp, name));
        List<string> args = ["-InstallRoot", install.InstallRoot, "-DataRoot", install.DataRoot, "-ServiceName", install.ServiceName, "-WaitForProcess",
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        if (deleteData)
            args.Add("-DeleteData");
        var result = PowerShell(script, args, StepTimeout, log);
        if (!result.Ok)
            throw new HubSetupException("移除沒有完成：" + Reason(result.Output));
    }

    /// <summary>安裝腳本最後一行「RESULT {json}」裡的說明，與是不是這台一時的問題（下次再試同一版）</summary>
    internal static (string Detail, bool Retry)? ResultOf(string line)
    {
        var at = line.IndexOf("RESULT {", StringComparison.Ordinal);
        if (at < 0)
            return null;
        try
        {
            using var json = JsonDocument.Parse(line[(at + "RESULT ".Length)..]);
            return json.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String
                ? (detail.GetString()!, json.RootElement.TryGetProperty("retry", out var retry) && retry.ValueKind == JsonValueKind.True)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private CommandResult Script(HubPackage package, string name, IReadOnlyList<string> args, TimeSpan timeout, ISetupLog log, Action<string>? onLine = null)
    {
        var folder = Path.Combine(Path.GetDirectoryName(package.ZipPath)!, SetupFolder);
        foreach (var file in new[] { name, "HubSetupCommon.ps1" })
            package.Extract(SetupFolder + "/" + file, Path.Combine(folder, file));
        return PowerShell(Path.Combine(folder, name), args, timeout, log, onLine);
    }

    private CommandResult PowerShell(string script, IReadOnlyList<string> args, TimeSpan timeout, ISetupLog log, Action<string>? onLine = null)
        => run.Run(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, .. args], timeout, onLine: line =>
            {
                log.Info(line);
                onLine?.Invoke(line);
            });

    public string CreatePrivateFolder()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "MyriagentHub-" + Guid.NewGuid().ToString("N"));
        FileSystemAclExtensions.Create(new DirectoryInfo(path), security);
        return path;
    }

    /// <summary>腳本為什麼失敗：腳本自己印的「ERROR 原因」那一行；沒有（腳本根本沒跑起來）就用最後一行</summary>
    internal static string Reason(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.LastOrDefault(l => l.StartsWith(ErrorPrefix, StringComparison.Ordinal))?[ErrorPrefix.Length..] ?? lines.LastOrDefault() ?? "沒有說明";
    }
}
