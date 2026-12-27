using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Diagnostics;

/// <summary>問題的種類（寫進記錄的值不能改名；不認得的照原文顯示）</summary>
internal static class ProblemKinds
{
    /// <summary>沒被接住的例外、上次沒有正常結束</summary>
    public const string Crash = "crash";

    public const string Error = "error";

    public const string Warning = "warn";

    /// <summary>網頁的例外、圖片與影片載入失敗（clientError）</summary>
    public const string Web = "web";

    /// <summary>顯示給使用者的錯誤提示：操作沒有成功</summary>
    public const string Shown = "shown";

    /// <summary>代理的一輪失敗</summary>
    public const string Turn = "turn";

    /// <summary>畫面停住</summary>
    public const string Slow = "slow";

    public static string Label(string kind) => kind switch
    {
        Crash => "當掉",
        Error => "錯誤",
        Warning => "警告",
        Web => "畫面錯誤",
        Shown => "操作失敗",
        Turn => "代理失敗",
        Slow => "畫面停住",
        _ => kind,
    };

    /// <summary>列出來的先後：越前面越要緊</summary>
    public static int Rank(string kind) => kind switch { Crash => 0, Slow => 1, Error => 2, Shown => 3, Turn => 4, Web => 5, _ => 6 };
}

/// <summary>記錄檔的一行：一個問題（或同一個問題在一段時間內的次數）</summary>
/// <param name="At">發生的時間</param>
/// <param name="Version">當時的版本</param>
/// <param name="Message">遮蔽過的說明（單行）</param>
/// <param name="Detail">遮蔽過的細節（呼叫堆疊）；沒有是 null</param>
/// <param name="Steps">之前的幾個操作（指令的名稱，沒有內容）</param>
internal sealed record ProblemEntry(DateTimeOffset At, string Version, string Kind, string Message, string? Detail = null, int Count = 1, IReadOnlyList<string>? Steps = null);

/// <summary>同一個問題合起來：次數、第一次與最後一次、出現過的版本</summary>
internal sealed record ProblemGroup(string Kind, string Message, string? Detail, int Count, DateTimeOffset FirstAt, DateTimeOffset LastAt, IReadOnlyList<string> Versions, IReadOnlyList<string> Steps);

/// <summary>
/// 使用問題記錄（2026-12-27 使用者要求：記下使用者的使用問題，作為之後優化與修正之用）。桌面寫 <c>logs/problems/yyyy-MM.jsonl</c>、
/// 伺服器從自己的記錄檔整理，共用這裡的格式、合併與報告。只存在本機、不自動送出；寫下的內容先經 <see cref="ProblemRedactor"/>。純函式
/// </summary>
internal static partial class ProblemLogRules
{
    public const int MaxMessageLength = 400;

    public const int MaxDetailLength = 3000;

    public const int MaxSteps = 10;

    /// <summary>GitHub 的新議題網址最長多少（太長時瀏覽器或 GitHub 會拒絕）</summary>
    public const int MaxIssueUrlLength = 7000;

    /// <summary>不算「操作」的指令：網頁自己送的、一直在送的</summary>
    private static readonly HashSet<string> QuietCommands = new(StringComparer.Ordinal)
    {
        "ready", "visible", "layout", "clientError", "monitor", "composerDraft", "conversationRead", "problems", "problemExport", "problemReport", "problemClear",
        "tabDrag", "tabDragEnd", "healthCheck", "gitRefresh", "loadOlder", "draftSnapshot", "desk",
    };

    public static bool IsStep(string? command) => command is { Length: > 0 and <= 40 } && !QuietCommands.Contains(command) && command.All(char.IsAsciiLetterOrDigit);

    public static string FileName(DateTimeOffset at) => at.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".jsonl";

    /// <summary>截短、去掉控制字元（說明是單行；細節留換行）</summary>
    public static string Clean(string? text, int max, bool multiline = false)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var builder = new StringBuilder(Math.Min(text.Length, max + 8));
        foreach (var c in text.Trim())
        {
            if (builder.Length > max)
                break;
            if (c == '\r')
                continue;
            if (c == '\n')
                builder.Append(multiline ? '\n' : ' ');
            else
                builder.Append(char.IsControl(c) && c != '\t' ? ' ' : c);
        }

        if (builder.Length <= max)
            return builder.ToString().TrimEnd();
        var cut = char.IsHighSurrogate(builder[max - 1]) ? max - 1 : max;
        return builder.ToString(0, cut) + "…";
    }

    /// <summary>同一個問題的鍵：數字、識別碼不同算同一個</summary>
    public static string Fingerprint(string kind, string message)
    {
        var text = message.Length > 200 ? message[..200] : message;
        return kind + "|" + Digits().Replace(text, "#");
    }

    public static string ToLine(ProblemEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var json = new JObject
        {
            ["t"] = entry.At.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
            ["v"] = entry.Version,
            ["kind"] = entry.Kind,
            ["message"] = entry.Message,
        };
        if (entry.Count > 1)
            json["count"] = entry.Count;
        if (entry.Steps is { Count: > 0 })
            json["steps"] = new JArray(entry.Steps);
        if (!string.IsNullOrEmpty(entry.Detail))
            json["detail"] = entry.Detail;
        return json.ToString(Formatting.None);
    }

    /// <summary>讀一行；不是這個格式的回 null（被截斷的最後一行、手動改過的）</summary>
    public static ProblemEntry? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            using var reader = new JsonTextReader(new StringReader(line)) { DateParseHandling = DateParseHandling.None, MaxDepth = 8 };
            if (JToken.ReadFrom(reader) is not JObject json || Text(json, "kind") is not { } kind || Text(json, "message") is not { } message
                || !DateTimeOffset.TryParse(Text(json, "t"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                return null;
            var count = json["count"] is { Type: JTokenType.Integer } n ? Math.Clamp((long)n, 1, int.MaxValue) : 1;
            var steps = (json["steps"] as JArray)?.Where(s => s.Type == JTokenType.String).Select(s => (string)s!).Take(MaxSteps).ToList();
            return new ProblemEntry(at, Text(json, "v") ?? string.Empty, kind, message, Text(json, "detail"), (int)count, steps);
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JObject json, string name) => json[name] is { Type: JTokenType.String } value ? (string?)value : null;
    }

    /// <summary>不同的問題最多留這麼多種，留最近發生的（伺服器的記錄檔可能很大：一筆一筆併進來，不把每一行留在記憶體）</summary>
    public const int MaxGroups = 2000;

    /// <summary>合併成一個問題一筆，最近發生的在前面；說明、細節與之前的操作取最近一次有的</summary>
    public static IReadOnlyList<ProblemGroup> Group(IEnumerable<ProblemEntry> entries)
    {
        Dictionary<string, Merged> byKey = new(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var key = Fingerprint(entry.Kind, entry.Message);
            if (!byKey.TryGetValue(key, out var merged))
            {
                // 記錄從舊的讀到新的：滿了丟掉最久沒發生的一半，不是不收新的
                if (byKey.Count >= MaxGroups * 2)
                    byKey = byKey.OrderByDescending(p => p.Value.LastAt).Take(MaxGroups).ToDictionary(StringComparer.Ordinal);
                byKey[key] = merged = new Merged(entry);
            }

            merged.Add(entry);
        }

        return byKey.Values.Select(m => m.ToGroup()).OrderByDescending(g => g.LastAt).Take(MaxGroups).ToList();
    }

    private sealed class Merged(ProblemEntry first)
    {
        private readonly List<string> versions = [];
        private ProblemEntry last = first;
        private ProblemEntry? detail;
        private ProblemEntry? steps;
        private DateTimeOffset firstAt = first.At;
        private long count;

        public DateTimeOffset LastAt => last.At;

        public void Add(ProblemEntry entry)
        {
            count += entry.Count;
            if (entry.At < firstAt)
                firstAt = entry.At;
            if (entry.At >= last.At)
                last = entry;
            if (!string.IsNullOrEmpty(entry.Detail) && (detail is null || entry.At >= detail.At))
                detail = entry;
            if (entry.Steps is { Count: > 0 } && (steps is null || entry.At >= steps.At))
                steps = entry;
            if (entry.Version.Length > 0 && !versions.Contains(entry.Version))
                versions.Add(entry.Version);
        }

        public ProblemGroup ToGroup() => new(last.Kind, last.Message, detail?.Detail, (int)Math.Min(int.MaxValue, count), firstAt, last.At,
            versions.TakeLast(4).ToList(), steps?.Steps ?? []);
    }

    /// <summary>連續重複的操作寫成「open ×3」</summary>
    public static string DescribeSteps(IReadOnlyList<string> steps)
    {
        List<(string Name, int Times)> shown = [];
        foreach (var step in steps)
        {
            if (shown.Count > 0 && shown[^1].Name == step)
                shown[^1] = (step, shown[^1].Times + 1);
            else
                shown.Add((step, 1));
        }

        return string.Join(" → ", shown.Select(s => s.Times > 1 ? $"{s.Name} ×{s.Times}" : s.Name));
    }

    /// <summary>匯出的文字檔：先說這是什麼、沒有什麼，再一個一個列（要緊的在前面）</summary>
    public static string Report(string title, IEnumerable<(string Name, string Value)> environment, IReadOnlyList<ProblemGroup> groups, DateTimeOffset now, ProblemRedactor? redactor = null)
    {
        string Safe(string text) => redactor is null ? text : redactor.Redact(text);
        var text = new StringBuilder();
        text.Append(title).Append('\n').Append("產生時間：").Append(Time(now)).Append('\n');
        foreach (var (name, value) in environment)
            text.Append(name).Append('：').Append(value).Append('\n');
        text.Append('\n').Append("這份檔案是這台電腦上記下的問題。對話內容、檔案名稱、網址、帳戶與電腦名稱都已經換掉；交給別人之前仍然可以先看過一遍，刪掉不想給的部分。\n");
        if (groups.Count == 0)
            text.Append("\n沒有記到問題。\n");
        var number = 0;
        foreach (var group in groups.OrderBy(g => ProblemKinds.Rank(g.Kind)).ThenByDescending(g => g.LastAt))
        {
            text.Append('\n').Append(++number).Append(". [").Append(ProblemKinds.Label(group.Kind)).Append("] ").Append(Safe(group.Message)).Append('\n');
            text.Append("   ").Append(group.Count).Append(" 次；");
            text.Append(group.Count > 1 ? $"第一次 {Time(group.FirstAt)}，最後一次 {Time(group.LastAt)}" : Time(group.LastAt));
            if (group.Versions.Count > 0)
                text.Append("；版本 ").Append(string.Join("、", group.Versions));
            text.Append('\n');
            if (group.Steps.Count > 0)
                text.Append("   之前的操作：").Append(DescribeSteps(group.Steps)).Append('\n');
            if (group.Detail is { Length: > 0 } detail)
            {
                foreach (var line in Safe(detail).Split('\n'))
                    text.Append("      ").Append(line.TrimEnd()).Append('\n');
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// GitHub 新議題的網址：標題與內容先填好（環境、最要緊的幾個問題），使用者在自己的瀏覽器看過、改過才自己送出。
    /// 放不下時從後面的問題開始拿掉
    /// </summary>
    /// <param name="attach">怎麼取得完整的記錄（網址放不下全部）</param>
    public static string IssueUrl(string repository, IEnumerable<(string Name, string Value)> environment, IReadOnlyList<ProblemGroup> groups, ProblemRedactor? redactor, string attach)
    {
        string Safe(string text) => redactor is null ? text : redactor.Redact(text);
        var lines = environment.Select(e => $"- {e.Name}：{e.Value}").ToList();
        var items = groups.OrderBy(g => ProblemKinds.Rank(g.Kind)).ThenByDescending(g => g.LastAt).Take(12).Select(g =>
        {
            var item = $"- **{ProblemKinds.Label(g.Kind)}**（{g.Count} 次，最後 {Time(g.LastAt)}）：`{Safe(Clean(g.Message, 200)).Replace('`', '\'')}`";
            if (g.Steps.Count > 0)
                item += $"\n  - 之前的操作：{DescribeSteps(g.Steps)}";
            return item;
        }).ToList();
        while (true)
        {
            var body = "### 發生了什麼事\n\n（請寫下你在做什麼、看到什麼、原本希望怎樣）\n\n### 環境\n\n" + string.Join('\n', lines)
                + (items.Count == 0 ? string.Empty : "\n\n### 這台電腦記下的問題\n\n" + string.Join('\n', items) + "\n\n" + attach);
            var url = $"https://github.com/{repository}/issues/new?title={Uri.EscapeDataString("使用問題：")}&body={Uri.EscapeDataString(body)}";
            if (url.Length <= MaxIssueUrlLength || items.Count == 0)
                return url;
            items.RemoveAt(items.Count - 1);
        }
    }

    private static string Time(DateTimeOffset at) => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"[0-9a-fA-F]*\d[0-9a-fA-F]*")]
    private static partial Regex Digits();
}
