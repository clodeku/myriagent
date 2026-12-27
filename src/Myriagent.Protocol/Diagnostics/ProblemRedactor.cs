using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Myriagent.Schedules;

namespace Myriagent.Diagnostics;

/// <summary>
/// 使用問題記錄（<see cref="ProblemLogRules"/>）寫下之前的遮蔽：記錄是要能交給開發者看的，所以只留「哪裡、為什麼壞」，
/// 使用者自己的東西一律換掉——路徑（只留副檔名；app 自己的資料夾與檔案留著）、網址（只留公開服務的主機名稱）、信箱、IP、
/// 識別碼、權杖，與「」裡的文字（多半是對話標題、檔名）。寧可多遮：遮錯了只是少一點線索。純函式、任何執行緒
/// </summary>
internal sealed partial class ProblemRedactor
{
    public const string DataMark = "<資料>";

    public const string ProgramMark = "<程式>";

    public const string HomeMark = "<家目錄>";

    public const string TempMark = "<暫存>";

    private const string PathMark = "<路徑>";

    private const string NameMark = "<名稱>";

    private const string HostMark = "<主機>";

    /// <summary>路徑一定到這些字元為止（檔名不能有的、對話標題的引號、箭頭）</summary>
    private const string HardEnd = ":*?\"<>|\r\n\t「」『』｜→";

    /// <summary>沒有副檔名的最後一段到這些字元為止（後面多半是說明）；前面的資料夾名稱可以有這些字</summary>
    private const string SoftEnd = "，、；。：（）()[]{}'`,;";

    /// <summary>一條路徑最多看這麼長</summary>
    private const int MaxPathLength = 1024;

    /// <summary>這幾個副檔名在 app 自己的資料夾裡是 app 自己的檔：檔名留著</summary>
    private static readonly HashSet<string> OwnExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".json", ".jsonl", ".log", ".db", ".tail", ".tmp", ".exe", ".dll", ".lock", ".sig", ".toml", ".plist" };

    /// <summary>原始碼的檔名留著（呼叫堆疊）</summary>
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".js", ".mjs", ".m" };

    /// <summary>家目錄底下各家 CLI 的設定資料夾：名稱留著</summary>
    private static readonly HashSet<string> CliFolders = new(StringComparer.OrdinalIgnoreCase) { ".claude", ".codex", ".gemini", ".grok" };

    /// <summary>資料資料夾裡放使用者的檔的資料夾：從這裡以下的名稱都不留（專案名稱、匯入的檔名）</summary>
    private static readonly HashSet<string> UserFolders = new(StringComparer.OrdinalIgnoreCase) { "attachments", "projects", "import", "scratch" };

    /// <summary>對話資料夾裡 app 自己的資料夾：名稱留著</summary>
    private static readonly HashSet<string> OwnConversationFolders = new(StringComparer.OrdinalIgnoreCase) { "attachments", ".kept", "fork-source" };

    /// <summary>看起來像「主機:埠」、其實是「檔名:行號」的結尾</summary>
    private static readonly HashSet<string> FileSuffixes = new(StringComparer.OrdinalIgnoreCase)
        { "cs", "js", "mjs", "cjs", "ts", "css", "html", "json", "py", "ps1", "sh", "m", "md", "txt", "dll", "exe", "log" };

    /// <summary>公開服務的主機：網址只留到主機。其他主機（使用者自己的伺服器、內部網站）整個換掉</summary>
    private static readonly string[] PublicHosts =
    [
        "github.com", "githubusercontent.com", "anthropic.com", "claude.ai", "claude.com", "openai.com", "chatgpt.com", "x.ai", "google.com", "googleapis.com",
        "npmjs.org", "microsoft.com", "windows.net", "nuget.org", "apple.com", "letsencrypt.org", "localhost", "127.0.0.1", "myriagent.local",
    ];

    private readonly (string Text, string Mark)[] roots;
    private readonly string[] names;

    /// <param name="roots">資料夾與它的記號（<see cref="DataMark"/> 等）；空的、太短的略過</param>
    /// <param name="names">另外要換掉的字（電腦名稱、使用者名稱、帳戶名稱、對話標題…）</param>
    public ProblemRedactor(IEnumerable<(string? Path, string Mark)> roots, IEnumerable<string?>? names = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        this.roots = roots.Select(r => (Text: (r.Path ?? string.Empty).TrimEnd('\\', '/'), r.Mark)).Where(r => r.Text.Length >= 4)
            .OrderByDescending(r => r.Text.Length).ToArray();
        this.names = (names ?? []).Where(IsName).Select(n => n!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length).ToArray();
    }

    private ProblemRedactor((string Text, string Mark)[] roots, string[] names)
    {
        this.roots = roots;
        this.names = names;
    }

    /// <summary>再加上一批要換掉的字（匯出時才知道的：目前的帳戶名稱、對話標題）</summary>
    public ProblemRedactor WithNames(IEnumerable<string?> more) =>
        new(roots, names.Concat(more.Where(IsName).Select(n => n!.Trim())).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length).ToArray());

    /// <summary>太短的字會把無關的內容也換掉；代理的名稱不是私人資訊</summary>
    private static bool IsName(string? name) =>
        name?.Trim() is { } n && n.Length >= (n.All(char.IsAscii) ? 3 : 2) && n.Length <= 200
        && n.ToLowerInvariant() is not ("claude" or "claude code" or "codex" or "grok" or "grok build" or "antigravity" or "gemini" or "user" or "admin" or "root" or "hub");

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        try
        {
            var s = HideQuoted(text);
            s = Urls().Replace(s, m => DescribeUrl(m.Value));
            s = Mails().Replace(s, "<信箱>");
            foreach (var (root, mark) in roots)
                s = ReplaceRoot(s, root, mark);
            s = HidePaths(s);
            s = Ids().Replace(s, "<id>");
            s = NamedSecrets().Replace(s, m => m.Groups["name"].Value + ScheduleRedactRules.Mask);
            s = ScheduleRedactRules.Redact(s) ?? string.Empty;
            s = Hosts().Replace(s, m => DescribeHost(m.Groups["host"].Value) + m.Groups["port"].Value);
            s = Addresses().Replace(s, m => m.Value == "127.0.0.1" ? m.Value : "<IP>");
            s = AddressesV6().Replace(s, m => IsV6(m.Value) ? "<IP>" : m.Value);
            foreach (var name in names)
                s = ReplaceName(s, name);
            return s;
        }
        catch (RegexMatchTimeoutException)
        {
            // 電腦很忙時逾時：看不出安不安全就不留內容
            return "（內容太長，沒有記下）";
        }
    }

    private static string ReplaceRoot(string text, string root, string mark)
    {
        foreach (var form in new[] { root, root.Replace('\\', '/'), root.Replace(@"\", @"\\") }.Distinct(StringComparer.Ordinal))
        {
            for (var at = text.IndexOf(form, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(form, at, StringComparison.OrdinalIgnoreCase))
            {
                // 「C:\Users\Amy」不能把「C:\Users\Amy2」認成同一個
                var end = at + form.Length;
                if (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '-' or '.'))
                {
                    at = end;
                    continue;
                }

                text = string.Concat(text.AsSpan(0, at), mark, text.AsSpan(end));
                at += mark.Length;
            }
        }

        return text;
    }

    /// <summary>「」『』裡的文字換掉；裡面還有「」的算到最外層的結尾，沒有結尾的（說明被截短）到那一行為止都換掉</summary>
    private static string HideQuoted(string text)
    {
        if (text.AsSpan().IndexOfAny('「', '『') < 0)
            return text;
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('「' or '『'))
            {
                result.Append(text[i]);
                continue;
            }

            var (open, close) = text[i] == '「' ? ('「', '」') : ('『', '』');
            var depth = 0;
            var end = i;
            for (; end < text.Length && text[end] is not ('\r' or '\n'); end++)
            {
                if (text[end] == open)
                    depth++;
                else if (text[end] == close && --depth == 0)
                    break;
            }

            result.Append(open).Append('…');
            if (depth == 0)
                result.Append(close);
            i = depth == 0 ? end : end - 1;
        }

        return result.ToString();
    }

    /// <summary>
    /// 路徑換成記號。路徑在引號裡（.NET 的例外訊息都是）就到右引號為止；沒有引號時最後一段可能有空白、括號：
    /// 找得到副檔名就到副檔名為止，找不到就到標點或那一行的結尾（後面的說明一起換掉——分不出是檔名還是說明時寧可多遮）
    /// </summary>
    private static string HidePaths(string text)
    {
        var starts = PathStarts().Matches(text);
        if (starts.Count == 0)
            return text;
        var result = new StringBuilder(text.Length);
        var done = 0;
        for (var n = 0; n < starts.Count; n++)
        {
            var start = starts[n];
            if (start.Index < done)
                continue;
            result.Append(text, done, start.Index - done);
            var mark = start.Groups["mark"].Value;
            var body = start.Index + start.Length;
            // 記號後面沒有接著路徑：就是那個資料夾本身
            var end = body;
            if (mark.Length == 0 || (body < text.Length && text[body] is '\\' or '/'))
            {
                // 同一行的下一條路徑（「從 C:\a 搬到 D:\b」）另外算；跳脫過的反斜線（C:\\a (1)\\b）不是新的一條
                var next = n + 1;
                while (next < starts.Count && text[starts[next].Index] == '\\' && !char.IsWhiteSpace(text[starts[next].Index - 1]))
                    next++;
                var limit = Math.Min(body + MaxPathLength, next < starts.Count ? starts[next].Index : text.Length);
                end = PathEnd(text, start.Index, body, limit, mark);
            }

            var tail = text[body..end];
            result.Append(mark.Length > 0 ? DescribeMarked(mark, tail) : PathMark + SourceOrExtension(tail));
            done = end;
        }

        return result.Append(text, done, text.Length - done).ToString();
    }

    /// <param name="limit">最多看到這裡（同一行下一條路徑的開頭）</param>
    private static int PathEnd(string text, int start, int body, int limit, string mark)
    {
        limit = Math.Min(limit, text.Length);
        if (start > 0 && text[start - 1] is '\'' or '"' or '`')
        {
            var quote = text[start - 1];
            for (var i = body; i < limit && text[i] is not ('\r' or '\n'); i++)
            {
                // 檔名裡可以有單引號（Bob's list.txt）：後面還接著字的不是結尾
                if (text[i] == quote && (i + 1 >= text.Length || !char.IsLetterOrDigit(text[i + 1])))
                    return i;
            }
        }

        var hard = body;
        while (hard < limit && !HardEnd.Contains(text[hard]))
            hard++;
        if (hard == body)
            return body;

        // Windows 的檔名不能有斜線：最後一個反斜線之後找得到副檔名就是它，後面的斜線是說明（「讀/寫失敗」）
        var back = text.LastIndexOf('\\', hard - 1, hard - body);
        if (back >= 0 && ExtensionEnd(text, back + 1, hard) is { } found)
            return found;
        var name = Math.Max(text.LastIndexOfAny(['\\', '/'], hard - 1, hard - body) + 1, body);
        if (ExtensionEnd(text, name, hard) is { } end)
            return end;

        var own = IsOwnFolder(mark, text[body..name]);
        end = name;
        while (end < hard && !SoftEnd.Contains(text[end]) && !(own && text[end] == ' '))
            end++;
        while (end > name && text[end - 1] is ' ' or '.')
            end--;
        return end;
    }

    /// <summary>檔名到副檔名為止；緊接著還有一個副檔名（「v1.final 2026.xlsx」）就到最後那個。沒有副檔名是 null</summary>
    private static int? ExtensionEnd(string text, int name, int hard)
    {
        int? end = null;
        for (var at = name; at < hard;)
        {
            var match = FileExtension().Match(text, at, hard - at);
            if (!match.Success || (end is not null && (match.Length > 40 || match.ValueSpan.IndexOfAny(SoftEnd) >= 0)))
                break;
            end = at = match.Index + match.Length;
        }

        return end;
    }

    /// <summary>這個資料夾裡的名稱是 app 取的（沒有空白）：沒有副檔名的最後一段到空白為止就好，後面的說明留著</summary>
    private static bool IsOwnFolder(string mark, string folder)
    {
        if (mark is not (DataMark or ProgramMark))
            return false;
        var parts = folder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return !parts.Any(UserFolders.Contains) && !(parts.Length >= 2 && IsConversations(mark, parts[0]));
    }

    private static bool IsConversations(string mark, string folder) => mark == DataMark && folder.StartsWith("conversations", StringComparison.OrdinalIgnoreCase);

    private static string DescribeHost(string host) =>
        FileSuffixes.Contains(host[(host.LastIndexOf('.') + 1)..]) || IsPublicHost(host) ? host : HostMark;

    private static bool IsPublicHost(string host) =>
        PublicHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    /// <summary>IPv6（含縮寫的）；本機自己的 ::1 留著。時間（12:34:56）不是</summary>
    private static bool IsV6(string text) =>
        text is not ("::1" or "::") && IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6;

    private static string DescribeMarked(string mark, string tail)
    {
        if (tail.Length == 0)
            return mark;
        var parts = tail.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return mark;
        if (mark is HomeMark or TempMark)
            return mark + (parts.Length > 1 && CliFolders.Contains(parts[0]) ? "/" + parts[0] : string.Empty) + "/…" + SourceOrExtension(tail);
        // app 自己的資料夾：固定的資料夾名稱與 app 自己的檔留著，使用者的檔與資料夾（附件、代理產出的檔、專案名稱）只留副檔名
        var shown = new List<string>(parts.Length);
        var conversation = IsConversations(mark, parts[0]);
        var user = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var last = i == parts.Length - 1;
            var extension = Path.GetExtension(part);
            var plain = Plain().IsMatch(part) && (!last || extension.Length == 0 || OwnExtensions.Contains(extension));
            // 對話資料夾底下只有根目錄的狀態檔與 app 自己的資料夾是 app 取的名稱
            if (conversation && i >= 2)
                plain = plain && (OwnConversationFolders.Contains(part) || (last && i == 2 && extension.Length > 0));
            shown.Add(plain && !user ? part : "…" + (last ? SourceOrExtension(part) : string.Empty));
            user |= mark == DataMark && UserFolders.Contains(part) && !OwnConversationFolders.Contains(part);
        }

        return mark + "/" + string.Join('/', shown);
    }

    /// <summary>原始碼檔留檔名，其他只留副檔名</summary>
    private static string SourceOrExtension(string path)
    {
        var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
        var extension = Path.GetExtension(name);
        if (extension.Length is < 2 or > 7 || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
            return string.Empty;
        return SourceExtensions.Contains(extension) && Plain().IsMatch(name) ? "/" + name : extension.ToLowerInvariant();
    }

    private static string DescribeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "<網址>";
        return IsPublicHost(uri.Host) ? $"{uri.Scheme}://{uri.Host}{(uri.AbsolutePath.Length > 1 ? "/…" : string.Empty)}" : "<網址>";
    }

    /// <summary>英數字的名稱要是完整的字（電腦叫 PC-1 時不動 PC-10）；中文沒有字的邊界，直接換</summary>
    private static string ReplaceName(string text, string name)
    {
        for (var at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = at < text.Length ? text.IndexOf(name, at, StringComparison.OrdinalIgnoreCase) : -1)
        {
            var end = at + name.Length;
            if ((at > 0 && char.IsAsciiLetterOrDigit(text[at - 1]) && char.IsAsciiLetterOrDigit(name[0]))
                || (end < text.Length && char.IsAsciiLetterOrDigit(text[end]) && char.IsAsciiLetterOrDigit(name[^1])))
            {
                at = end;
                continue;
            }

            text = string.Concat(text.AsSpan(0, at), NameMark, text.AsSpan(end));
            at += NameMark.Length;
        }

        return text;
    }

    private const int TimeoutMs = 2000;

    [GeneratedRegex(@"\b(?:https?|wss?)://[^\s""'<>（）「」，、；。｜]+", RegexOptions.IgnoreCase, TimeoutMs)]
    private static partial Regex Urls();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63})+", RegexOptions.None, TimeoutMs)]
    private static partial Regex Mails();

    /// <summary>
    /// 路徑的開頭：換過的資料夾、Windows 的磁碟代號與 UNC、Mac 與 Linux 的常見根目錄。
    /// 呼叫堆疊裡建置時換過的「/_/src/…」不是使用者的路徑，不算
    /// </summary>
    [GeneratedRegex(@"(?<mark><(?:資料|程式|家目錄|暫存)>)|(?<![A-Za-z0-9])[A-Za-z]:[\\/]+|(?<![\\\w])\\\\(?=[\w.?])|(?<![\w/.…>])/(?:Users|home|Volumes|private|tmp|var|opt|usr|Applications|Library|mnt|root)/",
        RegexOptions.None, TimeoutMs)]
    private static partial Regex PathStarts();

    /// <summary>最後一段裡的第一個副檔名（版本號的「.2」、「Mr. 」不算）</summary>
    [GeneratedRegex(@"\G[^\\/]{0,255}?\.(?:[A-Za-z][A-Za-z0-9]{1,6}|[chm]|7z|3gp)(?![\w.])", RegexOptions.None, TimeoutMs)]
    private static partial Regex FileExtension();

    /// <summary>「主機:埠」（例外訊息裡沒有 https://）</summary>
    [GeneratedRegex(@"(?<![\w.@/-])(?<host>[A-Za-z0-9_-]{1,63}(?:\.[A-Za-z0-9_-]{1,63}){0,8}\.[A-Za-z][A-Za-z0-9-]{1,62})(?<port>:\d{2,5})(?!\w)", RegexOptions.None, TimeoutMs)]
    private static partial Regex Hosts();

    /// <summary>寫成「名稱: 值」的秘密（JSON、標頭）；值在引號裡就到右引號為止</summary>
    [GeneratedRegex(@"(?<name>(?:\b(?:password|passwd|pwd|secret|api[ _-]?key|(?:access|refresh|auth|id)[_-]?token|token|authorization)\b[""']?|密碼)\s*[:=：]\s*(?:(?:bearer|basic)\s+)?|\bbearer\s+)(?:""[^""\r\n]*""?|'[^'\r\n]*'?|[\x21\x23-\x26\x28-\x2B\x2D-\x3A\x3C-\x7E]{4,})", RegexOptions.IgnoreCase, TimeoutMs)]
    private static partial Regex NamedSecrets();

    [GeneratedRegex(@"(?<![\w:.])(?=[0-9a-fA-F:]*:[0-9a-fA-F:]*:)[0-9a-fA-F:]{2,39}(?:\.\d{1,3}){0,3}(?![\w:])", RegexOptions.None, TimeoutMs)]
    private static partial Regex AddressesV6();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}|[0-9a-fA-F]{24,64}|(?=[A-Z]*[0-9])[A-Z0-9]{22,64})(?![A-Za-z0-9])", RegexOptions.None, TimeoutMs)]
    private static partial Regex Ids();

    [GeneratedRegex(@"(?<![\w.])\d{1,3}(?:\.\d{1,3}){3}(?![\w.])", RegexOptions.None, TimeoutMs)]
    private static partial Regex Addresses();

    [GeneratedRegex(@"^[A-Za-z0-9._ #<>-]{1,80}$", RegexOptions.None, TimeoutMs)]
    private static partial Regex Plain();
}
