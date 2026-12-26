namespace Myriagent.Core;

/// <summary>作業系統裡各種東西的叫法（給人看的文字）：兩個平台共用同一句話，只換名稱</summary>
internal static class OsText
{
    private static readonly bool Mac = OperatingSystem.IsMacOS();

    public static readonly string System = Mac ? "macOS" : "Windows";

    /// <summary>檔案總管／Finder（一律用在句子中間：英文名稱前後自帶空白）</summary>
    public static readonly string FileManager = Mac ? " Finder " : "檔案總管";

    /// <summary>系統匣／選單列（app 常駐的圖示在哪裡）</summary>
    public static readonly string Tray = Mac ? "選單列" : "系統匣";

    /// <summary>CLI 把登入憑證放在哪裡</summary>
    public static readonly string CredentialStore = Mac ? "鑰匙圈" : "Windows 認證管理員";

    /// <summary>接在中文後面時：英數字開頭的前面留一個空白</summary>
    public static string AfterText(string name) => char.IsAscii(name[0]) ? " " + name : name;

    /// <summary>執行檔的檔名（Mac 沒有副檔名）</summary>
    public static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;
}
