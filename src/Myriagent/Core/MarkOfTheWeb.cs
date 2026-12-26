using System.Runtime.InteropServices;
using System.Text;

namespace Myriagent.Core;

/// <summary>
/// 從其他電腦、瀏覽器版（含協作人）來的檔案標成「從網際網路下載」（NTFS 替代資料流 Zone.Identifier，ZoneId=3，和瀏覽器下載的一樣）：
/// 用預設程式開時 Office 以保護的檢視開啟、封鎖網路來的巨集，SmartScreen 照樣提醒（2026-11-07 資安檢查：以前這些檔沒有標記，
/// 在 app 裡點了就以完整信任開啟）。只標記、不擋；寫不了（不是 NTFS、權限）就算了。
/// Mac 的對應是延伸屬性 com.apple.quarantine（和瀏覽器下載的一樣：第一次打開程式時系統會問、檢查公證）
/// </summary>
internal static partial class MarkOfTheWeb
{
#if MACOS
    public const string AttributeName = "com.apple.quarantine";

    [LibraryImport("libSystem.dylib", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int setxattr(string path, string name, byte[] value, nuint size, uint position, int options);

    /// <summary>屬性的內容：旗標（0081＝從網路下載、還沒檢查過）、時間（十六進位的 Unix 秒）、哪個程式存的、事件編號（沒有）</summary>
    internal static string Quarantine(DateTimeOffset at) => $"0081;{at.ToUnixTimeSeconds():x8};{UI.ShellRules.AppTitle};";

#else
    public const string StreamName = "Zone.Identifier";

    /// <summary>Zone.Identifier 的內容（InternetZone）</summary>
    public const string Content = "[ZoneTransfer]\r\nZoneId=3\r\n";
#endif

    /// <summary>標記一個本機檔；成功回 true</summary>
    public static bool Mark(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return false;
#if MACOS
        var value = Encoding.UTF8.GetBytes(Quarantine(DateTimeOffset.UtcNow));
        return setxattr(path, AttributeName, value, (nuint)value.Length, 0, 0) == 0;
#else
        try
        {
            File.WriteAllText(path + ":" + StreamName, Content);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
#endif
    }
}
