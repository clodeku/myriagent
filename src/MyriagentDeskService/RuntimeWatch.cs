using Myriagent.Update;

namespace MyriagentDesk;

/// <summary>
/// 服務啟動時用的 .NET 被 .NET 更新移除之後，讓服務重新啟動（2026-12-17 查到：一台電腦的服務 12-09 02:53 以 10.0.15 啟動，
/// 03:25 .NET 更新成 10.0.16、10.0.15 整個被刪掉；之後這個程序第一次用到還沒載入的組件就載入失敗——每次自己更新都在處理更新時失敗，
/// 管道把那個例外〔FileNotFoundException 是 IOException〕當成用戶端斷線、連記錄都沒有，app 那邊 8 天都是「服務關掉了連線」，
/// 服務一直停在舊版。桌面 app 有同樣的處理〔RegistryRuntimeProbe、協調器的 RuntimeRestartWanted〕，服務以前沒有）。
/// 每分鐘看一次自己的框架資料夾：不在了、新的 .NET 連續裝好 3 分鐘、沒有擷取幫手在跑，就結束程序而不回報已停止——
/// 服務控制管理員當成當掉，照安裝時設的復原動作 5 秒後重新啟動（新的程序用新的 .NET）。新的一直沒裝好就照舊執行（寧可舊的撐著，不要結束了卻起不來）。
/// 檢查用到的東西在啟動時先跑一次（<see cref="Start"/>）：之後 .NET 被移除時只能用已經載入的組件
/// </summary>
internal sealed class RuntimeWatch : IDisposable
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>和桌面一樣（AppUpdateRestartRules.RuntimeSettle）：安裝程式一個元件接一個元件裝，看到資料夾在不代表裝完了</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(3);

    private readonly Func<bool> removed;
    private readonly Func<bool> replacementReady;
    private readonly Func<bool> busy;
    private readonly Action restart;
    private readonly Func<DateTime> clock;
    private readonly object gate = new();
    private Timer? timer;
    private DateTime? readySince;
    private bool restarting;
    private bool loggedRemoved;
    private bool disposed;

    public RuntimeWatch(Func<bool> removed, Func<bool> replacementReady, Func<bool> busy, Action restart, Func<DateTime>? clock = null)
    {
        this.removed = removed;
        this.replacementReady = replacementReady;
        this.busy = busy;
        this.restart = restart;
        this.clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>服務用的版本：看這個程序載入的核心框架資料夾；不是從共用的 .NET 執行（找不到 CoreLib 的位置）時回 null、不看</summary>
    public static RuntimeWatch? ForThisProcess(Func<bool> busy, Action restart)
    {
        var framework = Path.GetDirectoryName(typeof(object).Assembly.Location);
        var shared = framework is null ? null : Path.GetDirectoryName(framework);
        var dotnet = shared is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(shared));
        if (string.IsNullOrEmpty(framework) || shared is null || dotnet is null)
            return null;
        var running = Environment.Version;
        return new RuntimeWatch(
            () => RuntimeRules.RemovedRuntime([framework], Directory.Exists) is not null,
            () => RuntimeRules.CoreReplacementReady(running, InstalledCore(shared), HasHostResolver(dotnet)),
            busy,
            restart);
    }

    /// <summary>先在呼叫端檢查一次（把檢查用到的組件都載入），之後每分鐘一次</summary>
    public void Start()
    {
        try
        {
            // 平常（沒被移除）不會走到這兩個，先各叫一次把它們用到的組件載入
            _ = replacementReady();
            _ = busy();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 讀不到不要緊
        }
        Check();
        lock (gate)
        {
            if (!disposed)
                timer = new Timer(_ => Check(), null, CheckEvery, CheckEvery);
        }
    }

    /// <summary>檢查一次；要重新啟動時呼叫 restart（只呼叫一次）。測試直接呼叫</summary>
    public void Check()
    {
        bool fire;
        lock (gate)
        {
            if (disposed || restarting)
                return;
            try
            {
                var gone = removed();
                var ready = gone && replacementReady();
                var (since, due) = RuntimeRules.ServiceRestartStep(readySince, gone, ready, gone && ready && busy(), clock(), Settle);
                if (gone && !loggedRemoved)
                {
                    loggedRemoved = true;
                    ServiceLog.Warn($"這個程序用的 .NET {Environment.Version} 已被移除：新的 .NET 裝好、沒有遠端桌面在用時重新啟動服務");
                }
                readySince = since;
                fire = due;
                restarting = due;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // 讀不到就當成這次沒看到，下次再看
                return;
            }
        }

        if (fire)
        {
            ServiceLog.Warn("新的 .NET 已經裝好：結束服務，由服務控制管理員重新啟動");
            restart();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            timer?.Dispose();
            timer = null;
        }
    }

    /// <summary>Microsoft.NETCore.App 底下裝好的版本：資料夾裡有 .deps.json 與 coreclr.dll 才算（安裝到一半的資料夾已經在了）</summary>
    private static List<string> InstalledCore(string shared)
    {
        var list = new List<string>();
        if (!Directory.Exists(shared))
            return list;
        foreach (var directory in Directory.EnumerateDirectories(shared))
        {
            if (File.Exists(Path.Combine(directory, "Microsoft.NETCore.App.deps.json")) && File.Exists(Path.Combine(directory, "coreclr.dll")))
                list.Add(Path.GetFileName(directory));
        }
        return list;
    }

    private static bool HasHostResolver(string dotnet)
    {
        var resolvers = Path.Combine(dotnet, "host", "fxr");
        if (!Directory.Exists(resolvers))
            return false;
        foreach (var directory in Directory.EnumerateDirectories(resolvers))
        {
            if (File.Exists(Path.Combine(directory, "hostfxr.dll")))
                return true;
        }
        return false;
    }
}
