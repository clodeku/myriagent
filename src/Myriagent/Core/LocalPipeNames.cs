namespace Myriagent.Core;

/// <summary>
/// 本機管道的名稱：Windows 是具名管道的名稱；Mac 的 .NET 以 Unix socket 做具名管道，預設放在 TMPDIR——代理的 CLI 可能換掉 TMPDIR、
/// 系統也會清掉三天沒動的暫存檔，所以一律給使用者自己的資料夾裡的完整路徑（.NET 遇到「/」開頭的名稱就直接用它當 socket 的路徑）
/// </summary>
internal static class LocalPipeNames
{
    /// <summary>Unix socket 路徑的長度上限（含結尾的 0）</summary>
    private const int MaxSocketPath = 104;

    /// <summary>放 socket 與單一實例鎖檔的資料夾（Mac；只有使用者自己進得去）</summary>
    public static string SocketFolder
    {
        get
        {
            var folder = Path.Combine(AppPaths.DefaultRoot, "run");
            if (folder.Length + 40 > MaxSocketPath)
                folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".myriagent-agent");   // 使用者名稱很長：換一個短的地方
            if (!Directory.Exists(folder) && !OperatingSystem.IsWindows())
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return folder;
        }
    }

    /// <summary>名稱（英數字與「-」，不超過 32 個字）→ 這台電腦的管道名稱</summary>
    public static string For(string name) => OperatingSystem.IsWindows() ? name : Path.Combine(SocketFolder, name);

    /// <summary>管道名稱最後的那一段（檢查格式用）；不在 <see cref="SocketFolder"/> 裡的路徑回 null</summary>
    public static string? BaseName(string pipeName)
    {
        if (OperatingSystem.IsWindows())
            return pipeName;
        return Path.GetDirectoryName(pipeName) == SocketFolder ? Path.GetFileName(pipeName) : null;
    }
}
