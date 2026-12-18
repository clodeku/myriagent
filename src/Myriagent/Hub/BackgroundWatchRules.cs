using Myriagent.Agents;
using Myriagent.Background;

namespace Myriagent.Hub;

/// <summary>
/// 背景工作健檢：什麼時候自動請代理檢查、給代理的訊息（AgentHub.BackgroundHealth.cs；設定 backgroundWatch）。
/// 2026-12-19 使用者要求：偶爾有跑了非常久的背景工作，懷疑是壞掉了，要有檢查機制，真的壞掉就去檢查與修正。
/// 跑很久的背景工作多半是正常結束的——跑很久多半是正當的，app 自己判斷不了壞了沒有，
/// 所以這裡只挑出可疑的（<see cref="Due"/>），把看得到的證據交給那個對話的代理確認與處理，次數有上限（每一輪都用額度）
/// </summary>
internal static class BackgroundWatchRules
{
    /// <summary>程序不在了、CLI 卻還列為執行中：過這麼久（等晚到的結束通知）才請代理確認，只請一次</summary>
    internal static readonly TimeSpan GoneGrace = TimeSpan.FromMinutes(3);

    /// <summary>連續沒有動靜這麼久就請代理檢查；第幾次檢查用第幾個（檢查過一次、代理說沒事的，下一次等更久）</summary>
    internal static readonly TimeSpan[] QuietSteps = [TimeSpan.FromMinutes(45), TimeSpan.FromHours(3), TimeSpan.FromHours(12)];

    /// <summary>
    /// 已經執行這麼久就請代理確認（有動靜的也算：一直輪詢、等一個不會來的東西的迴圈有動靜卻不會結束；看不到程序的只能靠這個）
    /// </summary>
    internal static readonly TimeSpan[] LongSteps = [TimeSpan.FromHours(4), TimeSpan.FromHours(12), TimeSpan.FromHours(36)];

    /// <summary>一個背景工作最多自動檢查幾次</summary>
    internal const int MaxChecksPerWork = 3;

    /// <summary>同一個背景工作兩次檢查之間、同一個對話兩次自動檢查之間至少隔這麼久</summary>
    internal static readonly TimeSpan MinGap = TimeSpan.FromMinutes(30);

    /// <summary>一個對話 24 小時內最多自動檢查幾次</summary>
    internal const int MaxPerDay = 6;

    /// <summary>帳戶的每週額度剩不到這個百分比就不自動檢查（同排程失敗的自動診斷）</summary>
    internal const double MinWeeklyRemaining = 10;

    /// <summary>訊息裡最多列幾個背景工作</summary>
    internal const int MaxListed = 8;

    /// <summary>
    /// 一個背景工作現在看到的樣子：<paramref name="StartedAt"/> 是開始的時間（對得到程序時取根程序的建立時間與回報的開始時間較早的：
    /// app 重開、接回程序之後回報的開始時間會重來）；<paramref name="Since"/> 是進入這個狀態的時間（沒有動靜＝最後一次有動靜的時間）
    /// </summary>
    internal sealed record Work(string Key, string Label, BackgroundHealthState State, DateTime StartedAt, DateTime Since, IReadOnlyList<int> Ports,
        int? Pid = null, int Procs = 0);

    /// <summary>
    /// 這個背景工作現在要不要請代理檢查：要的話回原因（gone＝程序不在了、quiet＝很久沒有動靜、long＝執行很久），不要回 null。
    /// 伺服器一律不檢查（閒著、一直開著都是正常的）；<paramref name="checks"/>、<paramref name="checkedAt"/> 是這個背景工作檢查過幾次、上次什麼時候
    /// </summary>
    public static string? Due(Work work, int checks, DateTimeOffset? checkedAt, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (work.State == BackgroundHealthState.Server || checks >= MaxChecksPerWork)
            return null;
        if (checkedAt is { } at && new DateTimeOffset(now) - at < MinGap)
            return null;
        if (work.State == BackgroundHealthState.Gone)
            return checks == 0 && now - work.Since >= GoneGrace ? "gone" : null;
        if (work.State == BackgroundHealthState.Quiet && now - work.Since >= QuietSteps[checks])
            return "quiet";
        return now - work.StartedAt >= LongSteps[checks] ? "long" : null;
    }

    /// <summary>這個對話現在能不能再自動檢查一次（<paramref name="sent"/> 是之前自動檢查的時間）</summary>
    public static bool CanSend(IReadOnlyList<DateTimeOffset>? sent, DateTimeOffset now)
    {
        if (sent == null || sent.Count == 0)
            return true;
        if (now - sent.Max() < MinGap)
            return false;
        return sent.Count(s => now - s < TimeSpan.FromHours(24)) < MaxPerDay;
    }

    /// <summary>
    /// 這個背景工作檢查過幾次、上次什麼時候。紀錄以標頭的 key（工具名稱＋一行摘要）記：上次檢查比它開始得還早的，是以前另一個同樣說明的背景工作，不算
    /// </summary>
    public static (int Checks, DateTimeOffset? At) ChecksOf(BackgroundWatchLog? log, string key, DateTime startedAt)
    {
        var entry = log?.Works?.FirstOrDefault(w => w.Key == key);
        return entry == null || entry.At < new DateTimeOffset(startedAt) ? (0, null) : (entry.Checks, entry.At);
    }

    /// <summary>
    /// 記下這次檢查：<paramref name="checkedKeys"/> 的各加一次（<paramref name="fresh"/> 是其中要從頭算的：以前同樣說明的另一個背景工作留下的紀錄）；
    /// <paramref name="liveKeys"/> 以外的紀錄拿掉（那些背景工作已經結束）；自動的另外記進 Sent（只留 24 小時內的）
    /// </summary>
    public static BackgroundWatchLog Record(BackgroundWatchLog? log, IReadOnlyCollection<string> checkedKeys, IReadOnlyCollection<string> fresh,
        IReadOnlyCollection<string> liveKeys, DateTimeOffset now, bool automatic)
    {
        ArgumentNullException.ThrowIfNull(checkedKeys);
        ArgumentNullException.ThrowIfNull(fresh);
        ArgumentNullException.ThrowIfNull(liveKeys);
        var works = (log?.Works ?? []).Where(w => liveKeys.Contains(w.Key) && !checkedKeys.Contains(w.Key)).ToList();
        foreach (var key in checkedKeys.Distinct(StringComparer.Ordinal))
        {
            var before = fresh.Contains(key) ? 0 : log?.Works?.FirstOrDefault(w => w.Key == key)?.Checks ?? 0;
            works.Add(new BackgroundWatchEntry(key, before + 1, now));
        }
        var sent = (log?.Sent ?? []).Where(s => now - s < TimeSpan.FromHours(24)).ToList();
        if (automatic)
            sent.Add(now);
        return new BackgroundWatchLog(sent.ToArray(), works.ToArray());
    }

    /// <summary>背景工作在訊息與提示裡的名稱：一行摘要，沒有就用工具名稱</summary>
    public static string Label(AgentBackgroundTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var title = TextRules.FirstLine(tool.Title);
        return title.Length > 0 ? title : string.IsNullOrWhiteSpace(tool.ToolName) ? "背景工作" : tool.ToolName.Trim();
    }

    /// <summary>看得到的證據（一句話）：程序在不在、在做什麼</summary>
    public static string Evidence(Work work, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(work);
        string pid = work.Pid is { } p ? work.Procs > 1 ? $"（PID {p}，共 {work.Procs} 個程序）" : $"（PID {p}）" : string.Empty;
        return work.State switch
        {
            BackgroundHealthState.Server => $"程序還在{pid}，在監聽連接埠 {string.Join("、", work.Ports.Take(BackgroundHealthRules.MaxPorts))}——是伺服器，閒著是正常的",
            BackgroundHealthState.Active => $"程序還在{pid}，最近有 CPU 活動",
            BackgroundHealthState.Quiet => $"程序還在{pid}，但已經 {Duration(now - work.Since)}沒有 CPU 活動、也沒有開新的程序",
            BackgroundHealthState.Gone => $"它的程序已經不在了（{Duration(now - work.Since)}前就看不到），卻還列為執行中",
            BackgroundHealthState.Unknown => "找不到它對應的程序，看不出狀態",
            _ => throw new ArgumentOutOfRangeException(nameof(work), work.State, null),
        };
    }

    /// <summary>為什麼要確認（接在證據後面）</summary>
    private static string Concern(string reason) => reason switch
    {
        "gone" => "可能已經結束或當掉、結果沒有回報",
        "quiet" => "可能卡住了",
        "long" => "已經執行很久，請確認它還在往前進，不是空轉或在等一個不會來的東西",
        "asked" => "使用者想知道它是不是還正常",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
    };

    /// <summary>
    /// 給代理的檢查訊息（隱藏送出）：列出這個對話的背景工作與看得到的證據，要確認的標出來（<paramref name="reasons"/>：key → 原因；
    /// 使用者按「請代理檢查」的是 asked）。請它看了再決定：正常的不要動、壞了的停掉修好接著做
    /// </summary>
    public static string CheckText(IReadOnlyList<Work> works, IReadOnlyDictionary<string, string> reasons, DateTime now, bool manual)
    {
        ArgumentNullException.ThrowIfNull(works);
        ArgumentNullException.ThrowIfNull(reasons);
        var lines = new List<string>
        {
            manual
                ? "（系統通知：使用者按了背景工作的「請代理檢查」，這不是使用者打的訊息。）"
                : "（系統通知：Clode Myriagent 定時檢查這個對話的背景工作，有需要你確認的，這不是使用者送的訊息。）",
            "這個對話目前的背景工作（程序的狀態是 app 從作業系統看到的，只是線索）：",
        };
        // 要確認的排前面，列不下的省略
        var ordered = works.OrderBy(w => reasons.ContainsKey(w.Key) ? 0 : 1).Take(MaxListed).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            var work = ordered[i];
            var mark = reasons.TryGetValue(work.Key, out var reason) ? "【要確認】" : string.Empty;
            var concern = reason != null ? "；" + Concern(reason) : string.Empty;
            lines.Add($"{i + 1}. {mark}`{work.Label}`：已執行 {Duration(now - work.StartedAt)}；{Evidence(work, now)}{concern}。");
        }
        if (works.Count > ordered.Count)
            lines.Add($"（另外還有 {works.Count - ordered.Count} 個沒有列出。）");
        lines.Add("請檢查標了【要確認】的背景工作：看它的輸出、記錄檔、產出的檔案與程序的狀態，再決定——");
        lines.Add("- 還在正常進行，或本來就該一直開著：不要動它，簡短說明它在做什麼、在等什麼、大概什麼時候結束。");
        lines.Add("- 卡住了或壞了：停掉它，找出原因並修正，需要的話重新執行，接著完成原本的工作。");
        lines.Add("- 已經不需要了：停掉它，說明結果。");
        lines.Add("不要為了檢查而重跑還在正常執行的工作；沒有標記的不必處理。");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 對話裡那則提示（noticeKind backgroundTask；緊接著的一輪是隱藏送出的檢查訊息）：
    /// 「背景工作健檢：`node x.mjs` 已經 52 分鐘沒有動靜，請代理檢查是不是卡住了。」
    /// </summary>
    public static string Notice(IReadOnlyList<Work> works, IReadOnlyDictionary<string, string> reasons, DateTime now, bool manual)
    {
        ArgumentNullException.ThrowIfNull(works);
        ArgumentNullException.ThrowIfNull(reasons);
        var due = works.Where(w => reasons.ContainsKey(w.Key)).ToList();
        if (manual)
            return "已請代理檢查背景工作：" + string.Join("、", due.Take(3).Select(w => $"`{w.Label}`")) + (due.Count > 3 ? $" 等 {due.Count} 個" : string.Empty) + "。";
        var parts = due.Take(3).Select(w => reasons[w.Key] switch
        {
            "gone" => $"`{w.Label}` 的程序已經不在了、卻還列為執行中",
            "quiet" => $"`{w.Label}` 已經 {Duration(now - w.Since)}沒有動靜",
            _ => $"`{w.Label}` 已經執行 {Duration(now - w.StartedAt)}",
        }).ToList();
        return "背景工作健檢：" + string.Join("；", parts) + (due.Count > 3 ? $"（共 {due.Count} 個）" : string.Empty) + "，請代理檢查是不是還正常。";
    }

    private static string Duration(TimeSpan span) => BackgroundProgramRules.DurationText(span < TimeSpan.Zero ? TimeSpan.Zero : span);
}
