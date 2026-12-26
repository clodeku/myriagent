using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Myriagent.Update;

namespace MyriagentHubUpdater;

/// <summary>
/// Hub 的安裝與自動更新。指令：
/// <list type="bullet">
/// <item><c>install --from 資料夾 [--domain 網域] [--email 信箱] [--port 443]</c>：安裝程式呼叫（資料夾裡是套件的三個檔）。</item>
/// <item><c>tick</c>：系統排程定時呼叫；平常只在凌晨檢查與換版。</item>
/// <item><c>update [--check]</c>：現在就檢查（有新版就換）。</item>
/// <item><c>auto on|off</c>：開關自動更新。<c>status</c>：目前的狀態（JSON，不必系統管理員）。</item>
/// <item><c>uninstall [--delete-data]</c>：移除；沒有加 --delete-data 時資料留著，之後再安裝會沿用。</item>
/// </list>
/// </summary>
internal static class Program
{
    public const string RepositoryKey = "ReleaseRepository";

    public static async Task<int> Main(string[] args)
    {
        if (Console.IsOutputRedirected)
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        if (RunFromRealFolder(args) is { } exitCode)
            return exitCode;
        using var log = new SetupLog(Console.Out);
        try
        {
            var options = Options.Parse(args);
            var runner = new CommandRunner();
            IHubPlatform platform = OperatingSystem.IsWindows() ? new WindowsHubPlatform(options.Install, runner) : new MacHubPlatform(options.Install, runner, new MacFiles(runner));
            if (options.Command == "status")
            {
                PrintStatus(options.Install, platform);
                return UpdaterExit.Ok;
            }
            if (!platform.IsElevated)
            {
                // Windows「設定 → 應用程式」的解除安裝以一般權限叫：自己要求提高權限（UAC 會問使用者）
                if (options.Command == "uninstall" && OperatingSystem.IsWindows())
                    return RelaunchElevated(args);
                log.Done(false, OperatingSystem.IsWindows() ? "請以系統管理員身分執行。" : "請以 sudo 執行。");
                return UpdaterExit.NotElevated;
            }
            void AttachLog() => log.Attach(options.Install.LogsDir, DateTimeOffset.Now, writeProgress: options.Command == "install");
            // Windows 第一次安裝時，程式資料夾由安裝腳本建立並收好權限，之後才寫得了記錄（HubUpdater 建好服務之後叫）
            var logAfterPrepare = options.Command == "install" && OperatingSystem.IsWindows() && platform.CurrentRelease is null;
            if (options.Command != "uninstall" && !logAfterPrepare && (platform.CurrentRelease is not null || options.Command == "install"))
                AttachLog();
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Cancel();
            };
            var feed = Repository is { } repository ? new PublicReleaseFeed(PublicReleaseFeed.CreateClient(), repository, options.FeedOrigin) : null;
            var updater = new HubUpdater(options.Install, platform, new HubPackageSource(ReleaseKeys.Production, ReleasePlatforms.Current), feed, log, prepared: logAfterPrepare ? AttachLog : null);
            var (exit, message) = options.Command switch
            {
                "install" => await updater.InstallAsync(options.From!, new SetupRequest(options.Domain, options.Email, options.Port), stop.Token),
                "tick" => await updater.TickAsync(stop.Token),
                "update" => await updater.UpdateAsync(options.CheckOnly, stop.Token),
                "auto" => SetAuto(options.Install, options.Auto),
                "uninstall" => Uninstall(platform, options.DeleteData, log),
                _ => throw new UsageException("不認得的指令：" + options.Command),
            };
            if (message.Length > 0)
                log.Done(exit == UpdaterExit.Ok, message);
            return exit;
        }
        catch (UsageException ex)
        {
            log.Done(false, ex.Message);
            return UpdaterExit.Usage;
        }
        catch (OperationCanceledException)
        {
            log.Done(false, "已取消。");
            return UpdaterExit.Failed;
        }
        catch (Exception ex)
        {
            log.Info(ex.ToString());
            log.Done(false, ex.Message);
            return UpdaterExit.Failed;
        }
    }

    /// <summary>這份組建的公開發佈在哪個專案（建置時的 -p:ReleaseRepository）；沒有就不自動更新</summary>
    internal static string? Repository { get; } = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == RepositoryKey)?.Value is { } value
        && PublicReleaseRules.IsRepository(value) ? value : null;

    /// <summary>
    /// Windows 的排程從 current（junction）啟動：換版途中 current 會改指到新版，之後才載入的組件就會是新版的。改從那一版真正的資料夾執行一份、等它做完。
    /// Mac 的執行檔本來就會先解開符號連結
    /// </summary>
    private static int? RunFromRealFolder(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var folder = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        if (folder.LinkTarget is not { } target || !File.Exists(Path.Combine(target, "MyriagentHubUpdater.exe")))
            return null;
        var info = new ProcessStartInfo(Path.Combine(target, "MyriagentHubUpdater.exe")) { UseShellExecute = false };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        process.WaitForExit();
        return process.ExitCode;
    }

    private static int RelaunchElevated(string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info)!;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return UpdaterExit.NotElevated;   // 使用者在 UAC 按了「否」
        }
    }

    private static (int, string) SetAuto(HubInstall install, bool on)
    {
        UpdaterFiles.SaveState(install, UpdaterFiles.LoadState(install) with { Auto = on });
        return (UpdaterExit.Ok, on ? "自動更新已開啟。" : "自動更新已關閉。");
    }

    private static (int, string) Uninstall(IHubPlatform platform, bool deleteData, ISetupLog log)
    {
        platform.Uninstall(deleteData, log);
        return (UpdaterExit.Ok, deleteData ? "Hub 與它的資料都已移除。" : "Hub 已移除；資料還留著，之後再安裝會沿用。");
    }

    private static void PrintStatus(HubInstall install, IHubPlatform platform)
    {
        var state = UpdaterFiles.LoadState(install);
        var current = platform.CurrentRelease;
        string? domain = null;
        var port = 443;
        try
        {
            (domain, port, _) = HubConfig.Read(File.Exists(install.ConfigFile) ? File.ReadAllText(install.ConfigFile) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 設定檔只有系統管理員讀得到
        }
        Console.Out.WriteLine(JsonSerializer.Serialize(new
        {
            installed = current is not null,
            release = current,
            version = current is null ? null : HubUpdater.VersionOf(current),
            url = domain is null ? null : HubConfig.UrlOf(domain, port),
            auto = state.Auto,
            latest = state.Latest,
            checkedAt = state.CheckedAt,
            result = state.Result,
            resultAt = state.ResultAt,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}

internal sealed class UsageException(string message) : Exception(message);

/// <summary>命令列的選項</summary>
internal sealed record Options(string Command, HubInstall Install, string? From, string? Domain, string? Email, int? Port, bool CheckOnly, bool Auto, bool DeleteData, Uri? FeedOrigin)
{
    public static Options Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            throw new UsageException("用法：MyriagentHubUpdater install|update|tick|auto|status|uninstall");
        var command = args[0].ToLowerInvariant();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        string? word = null;
        for (var i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--check" or "--delete-data":
                    flags.Add(args[i]);
                    break;
                case "--from" or "--domain" or "--email" or "--port" or "--install-root" or "--data-root" or "--service-name" or "--feed-origin":
                    if (i + 1 >= args.Count)
                        throw new UsageException(args[i] + " 少了值");
                    values[args[i]] = args[++i];
                    break;
                case "on" or "off" when command == "auto" && word is null:
                    word = args[i];
                    break;
                default:
                    throw new UsageException("不認得的參數：" + args[i]);
            }
        }
        if (command == "auto" && word is null)
            throw new UsageException("auto 要接 on 或 off");
        if (command == "install" && !values.ContainsKey("--from"))
            throw new UsageException("install 少了 --from");
        string? domain = null, email = null;
        // 安裝畫面沒填就傳空字串：沿用原本的設定
        if (values.TryGetValue("--domain", out var d) && d.Trim().Length > 0)
            domain = HubConfig.NormalizeDomain(d) ?? throw new UsageException($"「{d.Trim()}」不是公開的網域名稱。要填像 hub.example.com 這樣、DNS 指到這台電腦的名稱。");
        if (values.TryGetValue("--email", out var e) && e.Trim().Length > 0)
            email = HubConfig.NormalizeEmail(e) ?? throw new UsageException($"「{e.Trim()}」不是電子郵件。");
        int? port = null;
        if (values.TryGetValue("--port", out var p))
            port = int.TryParse(p, out var n) && n is > 0 and <= 65535 ? n : throw new UsageException("--port 要是 1～65535");
        var defaults = HubInstall.Default;
        var install = new HubInstall(values.GetValueOrDefault("--install-root", defaults.InstallRoot), values.GetValueOrDefault("--data-root", defaults.DataRoot),
            values.GetValueOrDefault("--service-name", defaults.ServiceName));
        if (!Path.IsPathFullyQualified(install.InstallRoot) || !Path.IsPathFullyQualified(install.DataRoot))
            throw new UsageException("資料夾要是完整路徑");
        // 端到端測試用的本機來源：簽章照樣只認內建的金鑰，來源換到哪裡都裝不了別人簽的東西
        var origin = values.TryGetValue("--feed-origin", out var o) ? Uri.TryCreate(o, UriKind.Absolute, out var uri) && uri.IsLoopback ? uri : throw new UsageException("--feed-origin 只收這台電腦上的網址") : null;
        return new Options(command, install, values.GetValueOrDefault("--from"), domain, email, port, flags.Contains("--check"), word != "off", flags.Contains("--delete-data"), origin);
    }
}
