namespace Myriagent.Update;

/// <summary>
/// 發佈套件是哪一個程式的：桌面 app 與 Hub 用同一套清單格式、簽章與檔名規則，簽的內容帶著各自的用途字串——
/// 桌面的套件不會被 Hub 的更新程式收下，反過來也一樣
/// </summary>
/// <param name="Name">清單的 <c>name</c></param>
/// <param name="FileStem">檔名開頭（<c>{stem}-{release}[-{platform}].zip</c>）</param>
/// <param name="SignaturePurpose">簽章的用途字串</param>
/// <param name="WindowsEntry">Windows 套件的執行檔</param>
/// <param name="MacEntry">Mac 套件的執行檔（桌面是整個 app 包的內容，Hub 是平的資料夾）</param>
/// <param name="RuntimeConfigFile">寫執行階段版本的檔</param>
internal sealed record ReleaseProduct(string Name, string FileStem, string SignaturePurpose, string WindowsEntry, string MacEntry, string RuntimeConfigFile)
{
    public static readonly ReleaseProduct Desktop = new("Myriagent", "myriagent", ReleaseManifestRules.SignaturePurpose,
        ReleasePackageRules.EntryExecutable, ReleasePackageRules.MacEntryExecutable, ReleaseRuntimeRules.RuntimeConfigFileName);

    /// <summary>Hub 的套件一律自帶 .NET，裡面另有負責安裝與更新的 MyriagentHubUpdater</summary>
    public static readonly ReleaseProduct Hub = new("MyriagentHub", "myriagenthub", "myriagent-hub-release-v1",
        "MyriagentHub.exe", "MyriagentHub", "MyriagentHub.runtimeconfig.json");

    /// <summary>這個平台的執行檔</summary>
    public string EntryOf(string? platform) => platform == ReleasePlatforms.Mac ? MacEntry : WindowsEntry;

    /// <summary>執行階段設定檔在套件裡的位置（桌面的 Mac 套件在 app 包的資源裡，其他都在根目錄）</summary>
    public string RuntimeConfigPath(string? platform)
        => platform == ReleasePlatforms.Mac && this == Desktop ? "Contents/Resources/app/" + RuntimeConfigFile : RuntimeConfigFile;
}
