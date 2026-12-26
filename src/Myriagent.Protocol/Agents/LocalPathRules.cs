namespace Myriagent.Agents;

/// <summary>本機完整路徑的兩種寫法（Windows 版與 Mac 版一起維護，兩種電腦可以互相遠端操作）</summary>
internal enum LocalPathStyle
{
    /// <summary>「磁碟代號:\」開頭，分隔字元「\」（「/」也收）</summary>
    Windows,

    /// <summary>「/」開頭，分隔字元只有「/」（檔名裡可以有「\」）</summary>
    Posix,
}

/// <summary>
/// 本機完整路徑的純字串規則：寫法由字串本身看得出來，所以同一套規則兩種電腦的路徑都判斷得了（瀏覽器版的伺服器、看其他電腦的對話時要用）。
/// 會碰這台檔案系統的地方一律先以 <see cref="IsHostPath"/> 確認是這台的寫法：Windows 上「/a/b」是目前磁碟的 \a\b、Mac 上「C:\a」是目前資料夾裡的一個檔名，
/// 都不是代理說的那個檔
/// </summary>
internal static class LocalPathRules
{
    /// <summary>這台電腦的寫法</summary>
    public static readonly LocalPathStyle Host = OperatingSystem.IsWindows() ? LocalPathStyle.Windows : LocalPathStyle.Posix;

    /// <summary>
    /// 是哪一種完整路徑；都不是回 null。UNC（\\server\share）與「//」開頭的一律不算：光是檢查檔案存不存在就會對該主機發起 SMB 連線、
    /// 送出 Windows 登入雜湊，代理回覆裡的 UNC 路徑可能來自惡意網頁
    /// </summary>
    public static LocalPathStyle? StyleOf(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        if (path[0] == '/')
            return path.Length == 1 || path[1] is not ('/' or '\\') ? LocalPathStyle.Posix : null;
        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is ('\\' or '/') ? LocalPathStyle.Windows : null;
    }

    /// <summary>這台電腦的本機完整路徑</summary>
    public static bool IsHostPath(string? path) => StyleOf(path) == Host;

    /// <summary>任何一種電腦的本機完整路徑（只能拿來顯示、轉給那台電腦，不能碰這台的檔案系統）</summary>
    public static bool IsAnyPath(string? path) => StyleOf(path) != null;

    public static char SeparatorOf(LocalPathStyle style) => style == LocalPathStyle.Windows ? '\\' : '/';

    /// <summary>這個字元在這種寫法裡是不是分隔字元</summary>
    public static bool IsSeparator(char c, LocalPathStyle style) => c == '/' || (c == '\\' && style == LocalPathStyle.Windows);

    /// <summary>根的長度：「C:\」是 3、「/」是 1</summary>
    public static int RootLength(LocalPathStyle style) => style == LocalPathStyle.Windows ? 3 : 1;

    /// <summary>連續的分隔字元統一成一個這種寫法的分隔字元（照 CommonMark 寫成「\\」的 Windows 路徑也是同一個檔案）；不是完整路徑照原樣</summary>
    public static string Unify(string path)
    {
        if (StyleOf(path) is not { } style)
            return path;
        var separator = SeparatorOf(style);
        var result = new System.Text.StringBuilder(path.Length);
        foreach (var c in path)
        {
            if (!IsSeparator(c, style))
                result.Append(c);
            else if (result.Length == 0 || result[^1] != separator)
                result.Append(separator);
        }
        return result.ToString();
    }

    /// <summary>相對路徑接在完整路徑的資料夾底下，「.」「..」以字串解掉（不碰檔案系統）；資料夾不是完整路徑、「..」超出根回 null</summary>
    public static string? Resolve(string? directory, string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        if (StyleOf(directory) is not { } style)
            return null;
        var segments = new List<string>();
        foreach (var segment in Segments(directory!, style).Concat(relative.Split('/', '\\')))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment != "..")
            {
                segments.Add(segment);
                continue;
            }
            if (segments.Count == 0)
                return null;
            segments.RemoveAt(segments.Count - 1);
        }
        return Root(directory!, style) + string.Join(SeparatorOf(style), segments);
    }

    /// <summary>資料夾接上一個名稱（結尾有沒有分隔字元都可以）；不是完整路徑的資料夾照 Windows 的寫法接</summary>
    public static string Join(string directory, string name)
    {
        var style = StyleOf(directory) ?? LocalPathStyle.Windows;
        var separator = SeparatorOf(style);
        return directory.Length > 0 && IsSeparator(directory[^1], style) ? directory + name : directory + separator + name;
    }

    /// <summary>資料夾接上相對路徑（兩種分隔字元都認，換成資料夾那台的寫法；不解「.」「..」）</summary>
    public static string JoinRelative(string directory, string relative)
    {
        ArgumentNullException.ThrowIfNull(relative);
        var separator = SeparatorOf(StyleOf(directory) ?? LocalPathStyle.Windows);
        return Join(directory, relative.Replace('\\', separator).Replace('/', separator).TrimStart(separator));
    }

    /// <summary>path 在 folder 底下（不含 folder 本身；只比字串、不分大小寫、兩個要是同一種寫法）</summary>
    public static bool IsUnder(string path, string folder)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder))
            return false;
        var separator = SeparatorOf(StyleOf(folder) ?? LocalPathStyle.Windows);
        var prefix = folder.TrimEnd(separator) + separator;
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>問磁碟種類、可用空間時給系統的路徑：Windows 是磁碟的根，Mac 沒有磁碟代號、外接磁碟掛在 /Volumes 底下，要用整個路徑</summary>
    public static string VolumeQuery(string path)
        => Host == LocalPathStyle.Windows ? Path.GetPathRoot(path) is { Length: > 0 } root ? root : path : path;

    /// <summary>最後一段的名稱（結尾的分隔字元不算）；根回空字串。相對路徑兩種分隔字元都認</summary>
    public static string NameOf(string path)
    {
        var style = StyleOf(path) ?? LocalPathStyle.Windows;
        var end = path.Length;
        while (end > 0 && IsSeparator(path[end - 1], style))
            end--;
        var start = end;
        while (start > 0 && !IsSeparator(path[start - 1], style))
            start--;
        var name = path[start..end];
        return StyleOf(path) == LocalPathStyle.Windows && start == 0 ? string.Empty : name;
    }

    /// <summary>上層資料夾；根或不是完整路徑回 null</summary>
    public static string? ParentOf(string path)
    {
        if (StyleOf(path) is not { } style)
            return null;
        var segments = Segments(path, style).Where(s => s.Length > 0).ToList();
        if (segments.Count == 0)
            return null;
        return Root(path, style) + string.Join(SeparatorOf(style), segments.Take(segments.Count - 1));
    }

    /// <summary>是不是根（「C:\」「/」）</summary>
    public static bool IsRoot(string? path)
        => StyleOf(path) is { } style && Segments(path!, style).All(s => s.Length == 0);

    private static IEnumerable<string> Segments(string path, LocalPathStyle style)
        => style == LocalPathStyle.Windows ? path[3..].Split('\\', '/') : path.Split('/');

    private static string Root(string path, LocalPathStyle style) => style == LocalPathStyle.Windows ? path[..2] + @"\" : "/";
}
