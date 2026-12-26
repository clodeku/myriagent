using System.Security.Cryptography;
using System.Text;

namespace MyriagentHubUpdater;

/// <summary>
/// 第一次安裝時替擁有者帳號產生的密碼：Hub 一上線就在網際網路上，不能用原始碼裡人人知道的預設密碼。寫在資料資料夾（只有系統管理員與服務讀得到），
/// 服務第一次啟動時用它建帳號、擁有者換了密碼就刪掉；安裝畫面最後顯示一次
/// </summary>
internal static class InitialLogin
{
    public const string UserName = "admin";

    /// <summary>不含容易看錯的 0/o、1/l/i</summary>
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>四組四碼（約 79 位元）：抄得下來、也猜不到</summary>
    public static string Generate() => string.Join('-', Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetString(Alphabet, 4)));

    /// <summary>還沒有資料庫（帳號還沒建立）而且還沒產生過才需要</summary>
    public static bool Needed(HubInstall install) => !File.Exists(Path.Combine(install.DataRoot, "db", "hub.db")) && !File.Exists(install.InitialPasswordFile);

    /// <summary>擁有者還沒換掉的初始密碼；換過了、不是安裝程式裝的都是 null</summary>
    public static string? Read(HubInstall install)
    {
        try
        {
            return File.Exists(install.InitialPasswordFile) && File.ReadAllText(install.InitialPasswordFile, Encoding.UTF8).Trim() is { Length: > 0 } password ? password : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
