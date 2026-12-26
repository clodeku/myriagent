namespace Myriagent.Update;

/// <summary>
/// 桌面版的平台：同一個版本號（同一個提交）各平台一個套件。Windows 的套件不帶平台名稱（null）——只有 Windows 版的時候就是這樣，
/// 檔名與 manifest 都不變；Mac 的套件附在同一個版本上（manifest 的 <c>platform</c>、檔名多一段、端點帶 <c>?platform=</c>）
/// </summary>
internal static class ReleasePlatforms
{
    /// <summary>Apple 晶片的 Mac（.NET 的 RID）</summary>
    public const string Mac = "osx-arm64";

    /// <summary>執行中的這個程式要哪個平台的套件</summary>
    public static string? Current { get; } = OperatingSystem.IsMacOS() ? Mac : null;

    /// <summary>伺服器收到的 <c>platform</c>：沒有、空的是 Windows；不認得的回 false</summary>
    public static bool TryParse(string? text, out string? platform)
    {
        platform = string.IsNullOrEmpty(text) ? null : text;
        return platform is null or Mac;
    }

    /// <summary>給人看的名稱</summary>
    public static string Describe(string? platform) => platform == Mac ? "Mac" : "Windows";
}
