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

    /// <summary>路徑到這些字元為止（Windows 檔名不能有的、引號，與中文標點）</summary>
    private const string PathEnd = @":*?""<>|\r\n\t'`,;()\[\]{}（）「」『』【】，、；。：｜→";

    /// <summary>一段路徑：中間的資料夾名稱可以有空白，最後一段有空白時要接得到副檔名才算（不然會吃掉後面的說明）</summary>
    private const string PathTail = @"(?:[^\\/" + PathEnd + @"]{1,255}[\\/]+)*(?:[^\\/\s" + PathEnd + @"]*(?:[ ][^\\/" + PathEnd + @"]{0,200}?\.[A-Za-z0-9]{1,6}(?![\w.]))?)";

    /// <summary>這幾個副檔名在 app 自己的資料夾裡是 app 自己的檔：檔名留著</summary>
    private static readonly HashSet<string> OwnExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".json", ".jsonl", ".log", ".db", ".tail", ".tmp", ".exe", ".dll", ".lock", ".sig", ".toml", ".plist" };

    /// <summary>原始碼的檔名留著（呼叫堆疊）</summary>
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".js", ".mjs", ".m" };

    /// <summary>家目錄底下各家 CLI 的設定資料夾：名稱留著</summary>
    private static readonly HashSet<string> CliFolders = new(StringComparer.OrdinalIgnoreCase) { ".claude", ".codex", ".gemini", ".grok" };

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
            var s = Quoted().Replace(text, "「…」");
            s = Urls().Replace(s, m => DescribeUrl(m.Value));
            s = Mails().Replace(s, "<信箱>");
            foreach (var (root, mark) in roots)
                s = ReplaceRoot(s, root, mark);
            s = MarkedPaths().Replace(s, m => DescribeMarked(m.Groups["mark"].Value, m.Groups["tail"].Value));
            s = AbsolutePaths().Replace(s, m => PathMark + SourceOrExtension(m.Value));
            s = Ids().Replace(s, "<id>");
            s = ScheduleRedactRules.Redact(s) ?? string.Empty;
            s = Addresses().Replace(s, m => m.Value == "127.0.0.1" ? m.Value : "<IP>");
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

    private static string DescribeMarked(string mark, string tail)
    {
        if (tail.Length == 0)
            return mark;
        var parts = tail.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return mark;
        if (mark is HomeMark or TempMark)
            return mark + (parts.Length > 1 && CliFolders.Contains(parts[0]) ? "/" + parts[0] : string.Empty) + "/…" + SourceOrExtension(tail);
        // app 自己的資料夾：固定的資料夾名稱與 app 自己的檔留著，使用者的檔（附件、代理產出的檔）只留副檔名
        var shown = parts[..^1].Select(p => Plain().IsMatch(p) ? p : "…").ToList();
        var last = parts[^1];
        var extension = Path.GetExtension(last);
        var own = Plain().IsMatch(last) && (extension.Length == 0 || OwnExtensions.Contains(extension)) && !parts.Contains("attachments", StringComparer.OrdinalIgnoreCase);
        shown.Add(own ? last : "…" + SourceOrExtension(last));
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
        var known = PublicHosts.Any(h => uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));
        return known ? $"{uri.Scheme}://{uri.Host}{(uri.AbsolutePath.Length > 1 ? "/…" : string.Empty)}" : "<網址>";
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

    [GeneratedRegex("「[^「」\r\n]*」", RegexOptions.None, TimeoutMs)]
    private static partial Regex Quoted();

    [GeneratedRegex(@"\b(?:https?|wss?)://[^\s""'<>（）「」，、；。｜]+", RegexOptions.IgnoreCase, TimeoutMs)]
    private static partial Regex Urls();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63})+", RegexOptions.None, TimeoutMs)]
    private static partial Regex Mails();

    [GeneratedRegex(@"(?<mark><(?:資料|程式|家目錄|暫存)>)(?<tail>(?:[\\/]+" + PathTail + ")?)", RegexOptions.None, TimeoutMs)]
    private static partial Regex MarkedPaths();

    /// <summary>Windows 的磁碟代號與 UNC、Mac 與 Linux 的常見根目錄。呼叫堆疊裡建置時換過的「/_/src/…」不是使用者的路徑，不算</summary>
    [GeneratedRegex(@"(?:(?<![A-Za-z0-9])[A-Za-z]:[\\/]+|(?<![\\\w])\\\\(?=[\w.])|(?<![\w/.…>])/(?:Users|home|Volumes|private|tmp|var|opt|usr|Applications|Library|mnt|root)/)" + PathTail,
        RegexOptions.None, TimeoutMs)]
    private static partial Regex AbsolutePaths();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}|[0-9a-fA-F]{24,64}|(?=[A-Z]*[0-9])[A-Z0-9]{22,64})(?![A-Za-z0-9])", RegexOptions.None, TimeoutMs)]
    private static partial Regex Ids();

    [GeneratedRegex(@"(?<![\w.])(?:\d{1,3}(?:\.\d{1,3}){3}|(?:[0-9a-fA-F]{1,4}:){4,7}[0-9a-fA-F]{1,4})(?![\w.])", RegexOptions.None, TimeoutMs)]
    private static partial Regex Addresses();

    [GeneratedRegex(@"^[A-Za-z0-9._ #<>-]{1,80}$", RegexOptions.None, TimeoutMs)]
    private static partial Regex Plain();
}
