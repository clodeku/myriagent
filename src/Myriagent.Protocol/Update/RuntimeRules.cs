namespace Myriagent.Update;

/// <summary>
/// 共用執行階段版本的純函式規則（設計 8.4 第 3 步）。桌面與鎖定畫面支援的服務（MyriagentDesk）共用：兩個都是框架相依的程序，
/// .NET 更新刪掉它們啟動時用的修補版之後都要自己重新啟動
/// </summary>
internal static class RuntimeRules
{
    /// <summary>
    /// 已安裝的版本（登錄的值名稱，例如「10.0.2」「10.0.0-rc.2.25502.107」）裡有一個夠新就好；
    /// 預覽版比同號的正式版小，只在要求的版本嚴格小於它的三段數字時才算數
    /// </summary>
    public static bool Satisfies(IEnumerable<string> installed, ReleaseVersion required)
    {
        foreach (var name in installed)
        {
            var dash = name.IndexOf('-');
            var core = dash >= 0 ? name[..dash] : name;
            if (!ReleaseVersion.TryParse(core, out var version))
                continue;
            if (dash < 0 ? version >= required : version > required)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 執行中的程序載入的框架資料夾（Microsoft.NETCore.App\10.0.13、Microsoft.WindowsDesktop.App\10.0.13）有沒有被移除：.NET 更新時安裝程式把舊的修補版
    /// 整個刪掉（2026-10-27 實例：05:34 更新成 10.0.14，04:13 啟動的 app 還在用 10.0.13），之後這個程序第一次用到還沒載入的組件（解壓新版用的
    /// System.IO.Compression.ZipFile）就載入失敗、例外訊息還是空的，app 再也裝不了新版。回被移除的那一個資料夾的名稱（版本）；都還在回 null
    /// </summary>
    public static string? RemovedRuntime(IEnumerable<string?> directories, Func<string, bool> exists)
    {
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            var trimmed = Path.TrimEndingDirectorySeparator(directory);
            if (!exists(trimmed))
                return Path.GetFileName(trimmed);
        }
        return null;
    }

    /// <summary>
    /// 現在重新啟動，新的程序起得來嗎：共用架構的兩個資料夾（Microsoft.NETCore.App、Microsoft.WindowsDesktop.App）各有一個裝好的、
    /// 和執行中的同主次版本而且不比它舊的版本，host\fxr 也有 hostfxr.dll。.NET 更新不是一步完成的——2026-11-28 實例：Visual Studio 更新
    /// 02:53:01 移除 Desktop Runtime 10.0.14、02:54:12 才裝好 10.0.15，app 在 02:53:05 看到舊的被移除就馬上重新啟動，新的程序起不來，
    /// app 停了 21 小時到有人手動開。預覽版（10.0.0-rc.2…）與版本讀不懂的不算；寧可不重新啟動（照舊執行），不要結束了卻起不來
    /// </summary>
    /// <param name="running">執行中的程序的 .NET 版本（Environment.Version）</param>
    /// <param name="coreVersions">Microsoft.NETCore.App 底下裝好的版本（資料夾名稱）</param>
    /// <param name="desktopVersions">Microsoft.WindowsDesktop.App 底下裝好的版本</param>
    /// <param name="hostResolver">host\fxr 底下有 hostfxr.dll</param>
    public static bool ReplacementReady(Version running, IEnumerable<string> coreVersions, IEnumerable<string> desktopVersions, bool hostResolver)
    {
        ArgumentNullException.ThrowIfNull(running);
        return hostResolver && HasUsable(coreVersions, running) && HasUsable(desktopVersions, running);
    }

    /// <summary>
    /// 只用到核心框架（Microsoft.NETCore.App）的程序版本的 <see cref="ReplacementReady"/>：鎖定畫面支援的服務不是 WindowsDesktop 程式
    /// </summary>
    public static bool CoreReplacementReady(Version running, IEnumerable<string> coreVersions, bool hostResolver)
    {
        ArgumentNullException.ThrowIfNull(running);
        return hostResolver && HasUsable(coreVersions, running);
    }

    /// <summary>
    /// 服務的 .NET 被移除之後，每次檢查的下一步：回新的「從何時起一直看到新的 .NET 裝好」與現在要不要重新啟動。
    /// 沒被移除、或新的還沒裝好時歸零（.NET 更新先移除舊版、過一陣子才裝好新版，中間要從頭等）；裝好滿 <paramref name="settle"/>、
    /// 而且服務沒有正在用的工作（<paramref name="busy"/>：遠端桌面的擷取幫手還活著）才重新啟動——忙的時候照舊執行、下次再看
    /// </summary>
    public static (DateTime? ReadySince, bool Restart) ServiceRestartStep(DateTime? readySince, bool removed, bool replacementReady, bool busy, DateTime now, TimeSpan settle)
    {
        if (!removed || !replacementReady)
            return (null, false);
        var since = readySince ?? now;
        return (since, !busy && now - since >= settle);
    }

    private static bool HasUsable(IEnumerable<string> versions, Version running)
    {
        foreach (var name in versions)
        {
            if (Version.TryParse(name, out var version) && version.Major == running.Major && version.Minor == running.Minor
                && version.Build >= Math.Max(0, running.Build))
                return true;
        }
        return false;
    }

    /// <summary>有新版要裝、執行中的程序的 .NET 卻已被移除時的說明（更新橫幅「新版 X 無法安裝：…」、設定頁）</summary>
    public static string RemovedDetail(string removed)
        => $"這台的 .NET 已更新，app 啟動時用的 {removed} 已被移除，要重新啟動 app 才能安裝（閒置時會自動重新啟動）";
}
