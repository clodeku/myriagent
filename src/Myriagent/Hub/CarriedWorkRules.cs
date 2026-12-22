using System.Text;
using Myriagent.Agents;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>留守的背景工作怎麼結束的</summary>
internal enum CarriedOutcome
{
    /// <summary>做完了</summary>
    Completed,

    /// <summary>失敗</summary>
    Failed,

    /// <summary>被停止（使用者按了停止，或 CLI 回報 stopped／killed）</summary>
    Stopped,

    /// <summary>跟著程序一起沒了、結果不明（留守的程序意外結束、CLI 更新、帳戶被移除…）</summary>
    Lost,
}

/// <summary>
/// 一個留守的背景工作的結果，等著交給現在的代理（AgentHub.Carried.cs）
/// </summary>
/// <param name="Label">「執行指令：npm test」（BackgroundWorkRules.Labels 的寫法）</param>
/// <param name="Summary">CLI 給的摘要；背景子代理的是它最後的回報（<paramref name="SummaryIsReport"/>）</param>
/// <param name="Output">輸出的尾端（已解碼、已截短）；沒有是 null</param>
/// <param name="OutputFile">完整的輸出檔（代理可以自己讀）；沒有是 null</param>
/// <param name="Why">Lost 的原因（給代理與使用者看的一句話）</param>
/// <param name="Quiet">不因此叫代理接著處理（使用者自己按了停止）：只在下一則送出時順便告訴代理</param>
internal sealed record CarriedResult(string Label, CarriedOutcome Outcome, string? Summary = null, string? Output = null, string? OutputFile = null,
    bool SummaryIsReport = false, string? Why = null, bool Quiet = false);

/// <summary>
/// 留守的程序（2026-12-06 使用者要求：換帳戶、換模型時原本的工作連背景工作都要繼續，不要被「還有背景工作在跑」擋住）的純規則：
/// 換帳戶時舊程序還有背景工作就不關，留著把背景工作跑完（AgentHub.Carried.cs），結束時把結果交給現在的代理。
/// 這裡是給使用者的提示、給代理的說明與結果的文字、輸出檔的解碼、清單的比對
/// </summary>
internal static class CarriedWorkRules
{
    /// <summary>一個對話最多同時留守幾個舊程序（一直換帳戶又一直開背景工作時不會無限累積；滿了照舊問要不要停掉背景工作）</summary>
    internal const int MaxCarried = 3;

    /// <summary>
    /// 留守的程序自己開了一輪（背景工作完成時 CLI 會開一輪告訴模型）就停下它；背景工作的清單沒變卻連續停了這麼多次（例如 Codex 進行中的持續目標
    /// 每停一輪就再開一輪）就收掉這個程序，剩下的背景工作當成被停掉
    /// </summary>
    internal const int MaxInterrupts = 8;

    /// <summary>輸出檔只讀尾端這麼多位元組</summary>
    internal const int OutputTailBytes = 6000;

    /// <summary>一個結果的摘要、輸出各自最多留幾個字</summary>
    internal const int MaxSummaryChars = 6000;
    internal const int MaxOutputChars = 4000;

    /// <summary>一次交給代理的結果合計最多幾個字（超過的只留標題與輸出檔）</summary>
    internal const int MaxResultsChars = 24000;

    // ───────────────────────────── 結束的狀態 ─────────────────────────────

    /// <summary>Claude task_notification 的 status（completed／failed／stopped／killed）</summary>
    public static CarriedOutcome OutcomeOf(string? status) => status switch
    {
        "failed" => CarriedOutcome.Failed,
        "stopped" or "killed" => CarriedOutcome.Stopped,
        _ => CarriedOutcome.Completed,
    };

    /// <summary>Codex 背景指令結束的狀態（Done／Failed／Declined／Cancelled）</summary>
    public static CarriedOutcome OutcomeOf(AgentItemStatus status) => status switch
    {
        AgentItemStatus.Failed or AgentItemStatus.Declined => CarriedOutcome.Failed,
        AgentItemStatus.Cancelled => CarriedOutcome.Stopped,
        _ => CarriedOutcome.Completed,
    };

    public static string OutcomeText(CarriedOutcome outcome) => outcome switch
    {
        CarriedOutcome.Completed => "已完成",
        CarriedOutcome.Failed => "失敗",
        CarriedOutcome.Stopped => "已停止",
        CarriedOutcome.Lost => "被中斷",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "不認得的結果"),
    };

    /// <summary>一個背景工作的標題：「執行指令：npm test」（沒有摘要就只有工具名稱；同 BackgroundWorkRules.Labels，但不去重、不設上限）</summary>
    public static string Label(AgentBackgroundTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var name = string.IsNullOrWhiteSpace(tool.ToolName) ? "工具" : tool.ToolName.Trim();
        var title = TextRules.FirstLine(tool.Title);
        return title.Length == 0 ? name : $"{name}：{title}";
    }

    // ───────────────────────────── 清單的比對 ─────────────────────────────

    /// <summary>
    /// 上一次回報有、這一次沒有的背景工作（一樣的工具依序各對各的）：沒有明確的結束事件的代理（Grok、Antigravity）靠它知道哪些結束了
    /// </summary>
    public static List<AgentBackgroundTool> Ended(IReadOnlyList<AgentBackgroundTool> previous, IReadOnlyList<AgentBackgroundTool> current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        var left = current.ToList();
        var ended = new List<AgentBackgroundTool>();
        foreach (var tool in previous)
        {
            if (!left.Remove(tool))
                ended.Add(tool);
        }
        return ended;
    }

    // ───────────────────────────── 輸出檔 ─────────────────────────────

    /// <summary>
    /// 輸出檔的尾端位元組 → 文字：先照 UTF-8 嚴格解碼（開頭可能切在多位元組字元中間，最多丟 3 個位元組再試），不行就照 fallback
    /// （主控台的字碼頁；繁中 Windows 的 Claude 背景指令輸出是 Big5）。去掉前面不完整的一行（truncated：只讀了尾端）與尾端的空白；空的回 null
    /// </summary>
    public static string? DecodeTail(byte[]? bytes, bool truncated, Encoding? fallback)
    {
        if (bytes == null || bytes.Length == 0)
            return null;
        string? text = null;
        var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        for (int skip = 0; skip <= 3 && skip < bytes.Length && text == null; skip++)
        {
            // 只有從中間讀起才可能切在字元中間
            if (skip > 0 && !truncated)
                break;
            try
            {
                text = strict.GetString(bytes, skip, bytes.Length - skip);
            }
            catch (ArgumentException)
            {
                // 不是 UTF-8（或切在字元中間）
            }
        }
        text ??= (fallback ?? Encoding.Latin1).GetString(bytes);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\0", string.Empty, StringComparison.Ordinal);
        if (truncated)
        {
            int newline = text.IndexOf('\n', StringComparison.Ordinal);
            if (newline >= 0 && newline < text.Length - 1)
                text = text[(newline + 1)..];
        }
        text = text.Trim('\n', ' ', '\t');
        return text.Length == 0 ? null : text;
    }

    /// <summary>太長的只留尾端（輸出）</summary>
    public static string? ClipTail(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
            return string.IsNullOrEmpty(text) ? null : text;
        return "…" + text[^max..];
    }

    /// <summary>太長的只留開頭（摘要、子代理的回報）</summary>
    public static string? ClipHead(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        return text.Length <= max ? text : text[..max] + "…（太長，後面省略）";
    }

    // ───────────────────────────── 給使用者的提示 ─────────────────────────────

    private static string CountText(int count) => count > 1 ? $"{count} 個背景工作" : "背景工作";

    /// <summary>
    /// 沒在執行時換帳戶、背景工作留守時對話裡的提示：「已從「A」改用「B」繼續；2 個背景工作留在原本的程序繼續執行（仍用「A」的額度），
    /// 結束時把結果交給「B」的代理。下一則訊息會附上先前對話的節錄，讓代理了解前情。」（最後一句照 <see cref="SwitchHistory"/>）
    /// </summary>
    public static string SwitchedNotice(string? fromLabel, string toLabel, int count, SwitchHistory history = default)
        => $"已從「{fromLabel ?? "原帳戶"}」改用「{toLabel}」繼續；" + KeptSentence(fromLabel, toLabel, count)
           + history.NextMessage();

    /// <summary>接在其他換帳戶提示後面的那一句（執行中換帳戶、額度用完自動換）：「2 個背景工作留在原本的程序繼續執行（仍用「A」的額度），結束時把結果交給「B」的代理。」</summary>
    public static string KeptSentence(string? fromLabel, string? toLabel, int count)
        => $"{CountText(Math.Max(1, count))}留在原本的程序繼續執行（仍用「{fromLabel ?? "原帳戶"}」的額度），結束時把結果交給"
           + (string.IsNullOrEmpty(toLabel) ? "代理。" : $"「{toLabel}」的代理。");

    /// <summary>結果交給代理、代理接著處理時對話裡的提示（緊接著的一輪是隱藏送出的）</summary>
    public static string ResultsNotice(IReadOnlyList<CarriedResult> results)
        => "背景工作已結束：" + Listed(results) + "，代理接著處理。";

    /// <summary>結果附在使用者送出的訊息後面交給代理時的提示</summary>
    public static string AttachedNotice(IReadOnlyList<CarriedResult> results)
        => "背景工作已結束：" + Listed(results) + "，結果已附在這則訊息交給代理。";

    /// <summary>有結果但這次沒有讓代理自動接著處理（排隊的訊息暫停中、短時間內已自動接續太多次）：結果留著，下一則送出時附上</summary>
    public static string NotContinuedNotice(IReadOnlyList<CarriedResult> results, bool queuePaused)
        => "背景工作已結束：" + Listed(results) + "。"
           + (queuePaused
               ? "排隊的訊息暫停中，這次沒有讓代理自動接著處理；結果會附在下一則送出的訊息交給代理。"
               : BackgroundWorkRules.AutoContinueLimitText + "，這次沒有自動接續；結果會附在你的下一則訊息交給代理。");

    /// <summary>留守的程序被收掉、背景工作跟著停了的提示（why：一句原因，例如「原本的程序意外結束」）</summary>
    public static string LostNotice(IReadOnlyList<string> labels, int count, string why)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var list = labels.Count == 0 ? "" : "：" + string.Join("、", labels) + (count > labels.Count ? " 等" : "");
        return $"{why}，{CountText(Math.Max(1, count))}跟著停了{list}。";
    }

    /// <summary>留守的程序要求核准或提問時的提示（留守的程序只跑背景工作，不能回應）</summary>
    public static string DeclinedRequestNotice(string? what)
        => "原本的程序裡的背景工作要求" + (string.IsNullOrWhiteSpace(what) ? "核准" : $"核准「{TextRules.FirstLine(what)}」")
           + "：這個程序只留著把背景工作跑完，沒辦法等你回應，已自動拒絕。";

    /// <summary>給被拒的那個背景工作的說明（Codex 的拒絕可附說明、Claude 的 deny message）</summary>
    public const string DeclinedFeedback = "這個對話已經交給另一個帳戶接手，原本的程序只留著把背景工作跑完，沒有人可以核准新的操作。請用不需要核准的做法完成，做不到就回報做到哪裡。";

    private static string Listed(IReadOnlyList<CarriedResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var shown = results.Take(BackgroundWorkRules.MaxTasks).Select(r => $"{r.Label}（{OutcomeText(r.Outcome)}）");
        return string.Join("、", shown) + (results.Count > BackgroundWorkRules.MaxTasks ? $" 等 {results.Count} 個" : "");
    }

    // ───────────────────────────── 給代理的文字 ─────────────────────────────

    /// <summary>
    /// 告訴接手的代理「換帳戶之前開始的背景工作還在原本的程序裡跑」（附在換帳戶後第一則送出的訊息後面；結果到了另外通知）：
    /// 它看不到也停不了那些工作，不要重跑、不必等。<paramref name="fullHistory"/>＝它帶著完整的對話紀錄接手：Claude 的 CLI 續接時會自己加一則
    /// 「背景指令在上一個工作階段結束前沒有跑完」的通知（實測），要先說清楚那不是真的停了
    /// </summary>
    public static string KeptBrief(IReadOnlyList<AgentBackgroundTool> tools, int count, bool fullHistory = false)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var labels = BackgroundWorkRules.Labels(tools);
        var list = labels.Count == 0 ? "" : "：" + string.Join("、", labels.Select(l => $"`{l}`")) + (count > labels.Count ? " 等" : "");
        return $"\n\n（系統說明，不是使用者說的：換帳戶之前由原本的代理在背景開始的 {Math.Max(1, count)} 個工作沒有停，還在原本的程序裡執行{list}。"
               + "它們不在你的程序裡，你查不到它們的狀態、也停不了；結束時 app 會以系統通知把結果交給你。不要重新執行它們，也不必等，先做不依賴它們結果的事。"
               + (fullHistory ? ResumeNoticeNote : string.Empty) + "）";
    }

    /// <summary>帶著完整紀錄接手的代理會看到 CLI 說背景工作沒跑完的通知：說明那是誤會（app 說的才對）</summary>
    public const string ResumeNoticeNote =
        "你可能已經看到 CLI 的通知說這些背景工作在上一個工作階段結束前沒有跑完（didn't finish before the previous session ended）、狀態是 stopped："
        + "那只是因為它們不在你的程序裡，實際上都還在跑，不必查、不必提。";

    /// <summary>
    /// 隱藏送出給代理的結果（閒置時背景工作結束）：哪些結束了、各自的摘要與輸出、還有哪些在跑，請它接著完成原本的工作
    /// </summary>
    public static string ResultsText(IReadOnlyList<CarriedResult> results, IReadOnlyList<string> stillRunning)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(stillRunning);
        var lines = new List<string>
        {
            "（系統通知，不是使用者送的訊息：換帳戶之前由原本的代理在背景開始的工作結束了。它們在原本的程序裡執行，結果由 app 轉交給你。）",
        };
        lines.AddRange(ResultLines(results));
        if (stillRunning.Count > 0)
            lines.Add("還在原本的程序裡執行：" + string.Join("、", stillRunning.Select(l => $"`{l}`")) + "（結束時會再通知你，不必等、不要重新執行）。");
        lines.Add("請依這些結果接著完成原本的工作；如果不需要再做什麼，簡短說明結果即可。");
        return string.Join("\n", lines);
    }

    /// <summary>附在使用者送出的訊息後面的結果（使用者的話在前面，這一段是補充）</summary>
    public static string ResultsAppendix(IReadOnlyList<CarriedResult> results, IReadOnlyList<string> stillRunning)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(stillRunning);
        var lines = new List<string>
        {
            "（系統通知，不是使用者說的：換帳戶之前由原本的代理在背景開始的工作結束了。它們在原本的程序裡執行，結果由 app 轉交給你，請一併參考。）",
        };
        lines.AddRange(ResultLines(results));
        if (stillRunning.Count > 0)
            lines.Add("還在原本的程序裡執行：" + string.Join("、", stillRunning.Select(l => $"`{l}`")) + "（結束時會再通知你，不必等、不要重新執行）。");
        return "\n\n" + string.Join("\n", lines);
    }

    private static IEnumerable<string> ResultLines(IReadOnlyList<CarriedResult> results)
    {
        int used = 0;
        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            var block = new List<string> { $"{i + 1}. {r.Label}——{OutcomeText(r.Outcome)}" + (string.IsNullOrWhiteSpace(r.Why) ? "" : $"（{r.Why}）") };
            // 合計太長：後面的只留標題與輸出檔（代理要看可以自己讀檔）
            bool brief = used >= MaxResultsChars;
            if (!brief && ClipHead(r.Summary, MaxSummaryChars) is { } summary)
            {
                if (r.SummaryIsReport || summary.Contains('\n', StringComparison.Ordinal))
                {
                    block.Add(r.SummaryIsReport ? "   它的回報：" : "   摘要：");
                    block.Add(Fence(summary));
                }
                else
                {
                    block.Add("   摘要：" + summary);
                }
                used += summary.Length;
            }
            if (!brief && ClipTail(r.Output, MaxOutputChars) is { } output)
            {
                block.Add("   輸出（尾端）：");
                block.Add(Fence(output));
                used += output.Length;
            }
            if (!string.IsNullOrWhiteSpace(r.OutputFile))
                block.Add("   完整輸出檔：" + r.OutputFile);
            if (r.Outcome == CarriedOutcome.Lost)
                block.Add("   結果不明：要用到它的結果時先確認它做到哪裡，需要就重新執行。");
            foreach (var line in block)
                yield return line;
        }
    }

    /// <summary>以程式碼框包起來（內容裡有 ``` 時用更長的圍欄）</summary>
    private static string Fence(string text)
    {
        var fence = "```";
        while (text.Contains(fence, StringComparison.Ordinal))
            fence += "`";
        return fence + "\n" + text + "\n" + fence;
    }

    // ───────────────────────────── 標頭 ─────────────────────────────

    /// <summary>
    /// 標頭的 background.tasks 裡，留守的程序的那幾個加上 <c>carried</c>（原帳戶的名稱；網頁標成「原帳戶『A』的程序」）：keys 是留守的工具的
    /// BackgroundTaskDetailRules.Key → 帳戶名稱。目前的程序也有同一個說明的工作時不標（那一列代表的是兩邊的）
    /// </summary>
    public static void MarkCarried(JObject? view, IReadOnlyDictionary<string, string> keys, IReadOnlySet<string> ownKeys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(ownKeys);
        if (view?["tasks"] is not JArray tasks)
            return;
        foreach (var task in tasks.OfType<JObject>())
        {
            var key = task.Value<string>("key");
            if (key != null && !ownKeys.Contains(key) && keys.TryGetValue(key, out var account))
                task["carried"] = account;
        }
    }
}
