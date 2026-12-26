using System.Text;
using MyriagentHub.Hosting;

namespace MyriagentHub.Auth;

/// <summary>
/// 安裝程式（公開版的 MyriagentHubUpdater）替擁有者帳號產生的初始密碼：<c>secrets\initial-admin-password</c>，一行。第一次啟動時用它建帳號，
/// 沒有這個檔（自己建置安裝的）就用預設密碼。檔案留到擁有者換了密碼或重設帳號為止：安裝畫面關掉之後，系統管理員還查得到
/// </summary>
internal static class InitialPassword
{
    /// <summary>沒有、讀不到、不合密碼規則（<see cref="PasswordRules.CheckNew"/>）都是 null</summary>
    public static string? Read(HubPaths paths)
    {
        try
        {
            var file = new FileInfo(paths.InitialPasswordFile);
            if (!file.Exists || file.LinkTarget is not null || file.Length > 1024)
                return null;
            var password = File.ReadAllText(file.FullName, Encoding.UTF8).Trim();
            return PasswordRules.CheckNew(password, current: null) is null ? password : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>已經不是目前的密碼了。刪不掉不影響別的（那個密碼已經沒有用）</summary>
    public static void Delete(HubPaths paths)
    {
        try
        {
            File.Delete(paths.InitialPasswordFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
