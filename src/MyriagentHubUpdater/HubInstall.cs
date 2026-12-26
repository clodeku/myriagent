namespace MyriagentHubUpdater;

/// <summary>Hub 裝在哪裡。程式（InstallRoot）只有系統管理員寫得進去、服務帳號只能讀；資料（DataRoot）服務帳號能改</summary>
/// <param name="ServiceName">Windows 的服務名稱；Mac 是 launchd 的標籤</param>
internal sealed record HubInstall(string InstallRoot, string DataRoot, string ServiceName)
{
    public static HubInstall Default => OperatingSystem.IsWindows()
        ? new HubInstall(@"C:\Services\MyriagentHub", @"C:\ProgramData\MyriagentHub", "MyriagentHub")
        : new HubInstall("/usr/local/myriagenthub", "/Library/Application Support/MyriagentHub", "app.myriagent.hub");

    public string ReleasesDir => Path.Combine(InstallRoot, "releases");

    /// <summary>目前的版本：Windows 是 junction、Mac 是符號連結，指到 releases 底下的一版</summary>
    public string CurrentLink => Path.Combine(InstallRoot, "current");

    public string LogsDir => Path.Combine(InstallRoot, "logs");

    /// <summary>下載與解開的暫存：只有系統管理員讀寫得到</summary>
    public string StagingDir => Path.Combine(InstallRoot, "staging");

    /// <summary>更新程式的狀態：服務讀得到、改不了（Hub 網頁顯示用）</summary>
    public string StateFile => Path.Combine(InstallRoot, "update", "status.json");

    /// <summary>服務寫的要求（擁有者在 Hub 網頁按「立即更新」、開關自動更新）：內容一律當成不可信，只認固定的幾個值</summary>
    public string RequestFile => Path.Combine(DataRoot, "updater", "request.json");

    public string ConfigFile => Path.Combine(DataRoot, "config", "appsettings.Production.json");

    /// <summary>第一次登入的密碼（<see cref="InitialLogin"/>）；檔名和 Hub 的 InitialPassword 相同</summary>
    public string InitialPasswordFile => Path.Combine(DataRoot, "secrets", "initial-admin-password");

    public string StatusDir => Path.Combine(DataRoot, "status");

    public string ReleaseDir(string release) => Path.Combine(ReleasesDir, release);

    public string ReleaseManifest(string release) => Path.Combine(ReleasesDir, release + ".manifest.json");
}
