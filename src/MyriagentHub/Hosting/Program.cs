using MyriagentHub.Admin;

namespace MyriagentHub.Hosting;

internal static class Program
{
    /// <summary>
    /// 進入點。<c>MyriagentHub.exe --data &lt;資料根&gt;</c> 執行伺服器（以 Windows 服務或主控台）；
    /// <c>MyriagentHub.exe admin &lt;指令&gt;</c> 是只能在主機上以管理員執行的管理工具（見 Admin/AdminCommandLine.cs）。
    /// </summary>
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "admin", StringComparison.OrdinalIgnoreCase))
            return await AdminCommandLine.RunAsync(args[1..], Console.Out);

        var app = HubApplication.Build(args);
        try
        {
            await app.RunAsync();
        }
        catch (OperationCanceledException) when (app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // 停止時有元件在 HostingRules.ShutdownTimeout 內沒停完，主機丟 OperationCanceledException（2026-11-27：部署停止服務時每日備份的
            // VACUUM INTO 還在跑）。以前沒接、變成未處理的例外（事件記錄 .NET Runtime 1026＋Application Error）；服務這時已經回報停止，
            // 部署接著就複製資料庫，所以照舊馬上結束、不等釋放（還在跑的那個元件可能卡著資料庫），只是不再當掉
            app.Logger.LogWarning("停止時有元件在 {Seconds} 秒內沒有停完（例如每日備份進行中）：直接結束", (int)HostingRules.ShutdownTimeout.TotalSeconds);
            Environment.Exit(Environment.ExitCode);
        }
        catch (OperationCanceledException ex) when (!app.Lifetime.ApplicationStarted.IsCancellationRequested)
        {
            // 啟動步驟還沒做完就被取消（部署的健康閘門逾時、回滾時停止服務；這時 ApplicationStopping 不一定已經設了）。
            // 以前沒接、變成未處理的例外（2026-12-14 實機：.NET Runtime 1026、Application Error、留下 WER 傾印）。
            // 和上面一樣直接結束、不等釋放（啟動到一半的元件可能卡著資料庫）；結束碼不是 0：服務沒有正常啟動過
            app.Logger.LogWarning(ex, "啟動途中被取消（服務被停止或啟動步驟被中止）：直接結束");
            Environment.Exit(1);
        }
        await app.DisposeAsync();
        return Environment.ExitCode;
    }
}
