using Microsoft.Extensions.Hosting.WindowsServices;

namespace MyriagentHub.Hosting;

/// <summary>執行環境資訊（啟動後不會改變，算一次就好：判斷是否為服務要查父程序）</summary>
internal static class HostInfo
{
    /// <summary>Mac 的 launchd 工作（LaunchDaemon）帶這個環境變數＝1：以系統服務執行（launchd 沒有像 SCM 那樣問得到的狀態）</summary>
    public const string ServiceVariable = "MYRIAGENTHUB_SERVICE";

    private static readonly Lazy<bool> Service = new(() => OperatingSystem.IsWindows()
        ? WindowsServiceHelpers.IsWindowsService()
        : Environment.GetEnvironmentVariable(ServiceVariable) == "1");

    /// <summary>是否以系統服務執行（Windows 是 SCM 啟動的服務，Mac 是 LaunchDaemon）</summary>
    public static bool IsService => Service.Value;

    /// <summary>資料根的上層：Windows 是 %ProgramData%，Mac 是 /Library/Application Support</summary>
    public static string CommonDataDirectory => OperatingSystem.IsWindows()
        ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        : "/Library/Application Support";

    /// <summary>沒有 --data、Hub:DataDir 時正式環境的資料根</summary>
    public static string DefaultDataDirectory => Path.Combine(CommonDataDirectory, "MyriagentHub");
}
