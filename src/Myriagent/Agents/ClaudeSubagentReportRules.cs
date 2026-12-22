using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Myriagent.Agents;

/// <summary>
/// Claude 子代理（Agent 工具）最後的回報要顯示在工具卡上的哪一段文字（2026-12-22 實測 2.1.355，docs/protocol-notes.md「Claude：子代理的結論、自動模式擋下後重試…」；
/// 起因：卡片上看不到結論——工具結果的文字是寫給模型看的內部說明）：
/// 背景的子代理一開始就回「Async agent launched successfully…」，結論在它結束時的 task_notification（summary）；
/// 前景的結果外面包著「[Subagent hand-back] … The report follows:」與 agentId、usage，有時只寫「…it is not repeated here」，
/// 乾淨的結論在 tool_use_result（handbackReport.text 或 content[].text）
/// </summary>
internal static partial class ClaudeSubagentReportRules
{
    /// <summary>背景子代理還沒有結論時卡片的輸出（換掉寫給模型看的英文說明）。程序沒了就不會再有結論，所以只說「還沒回來」</summary>
    public const string LaunchedText = "子代理在背景執行，結論還沒回來（結束後會顯示在這裡）。";

    /// <summary>以 SendMessage 請做完的子代理接著做、還沒有回報時卡片的輸出</summary>
    public const string ResumedText = "已請子代理接著做，回報還沒回來（結束後會顯示在這裡）。";

    /// <summary>這張卡的輸出還是上面兩句的其中一句（還沒有結論）</summary>
    public static bool IsPending(string? output) => output != null && (output.EndsWith(LaunchedText, StringComparison.Ordinal) || output.EndsWith(ResumedText, StringComparison.Ordinal));

    /// <summary>這個工具結果的結構化內容（tool_use_result）；同一則訊息有好幾個工具結果時分不出是哪一個的，回 null</summary>
    public static JObject? StructuredResult(JObject? root, int toolResultsInMessage)
        => toolResultsInMessage == 1 ? root?["tool_use_result"] as JObject : null;

    /// <summary>Agent 工具的結果只是「在背景開始了」（結論之後才到）</summary>
    public static bool IsLaunched(JObject? structured, string? text)
        => Text(structured?["status"]) is { } status
            ? status == "async_launched"
            : text != null && text.StartsWith("Async agent launched successfully", StringComparison.Ordinal);

    /// <summary>SendMessage 的結果是「請做完的子代理接著做」（回報之後才到）：回那個子代理的 id；只是留言給還在跑的子代理回 null</summary>
    public static string? ResumedAgent(JObject? structured) => Text(structured?["resumedAgentId"]) is { Length: > 0 } id ? id : null;

    /// <summary>
    /// 前景子代理做完時的結論：handbackReport 的全文 → 結構化的內容 → 結束通知帶的回報（<paramref name="notified"/>）→ 工具結果的文字去掉外框。
    /// 「…it is not repeated here」是告訴模型回報已經另外給了，不是結論
    /// </summary>
    public static string Conclusion(JObject? structured, string? notified, string text)
    {
        if (Clean((structured?["handbackReport"] as JObject)?["text"] is { } handback ? Text(handback) : null) is { } report)
            return report;
        var content = (structured?["content"] as JArray)?.OfType<JObject>()
            .Where(b => Text(b["type"]) == "text").Select(b => Text(b["text"])).OfType<string>().ToList();
        if (content is { Count: > 0 } && Clean(string.Join("\n", content)) is { } written && !IsPointer(written))
            return written;
        if (Clean(notified) is { } summary)
            return summary;
        return Clean(Unframe(text)) ?? text;
    }

    /// <summary>
    /// 背景子代理（或接著做的那一次）結束的通知：卡片的狀態與結論。completed 的 summary 就是回報；停止、失敗的是 CLI 的一句英文說明，前面加上中文
    /// </summary>
    public static (AgentItemStatus Status, string Conclusion) Finished(string? status, string? summary)
    {
        var report = Clean(summary);
        return status switch
        {
            "completed" => (AgentItemStatus.Done, report ?? "（子代理做完了，沒有附回報）"),
            "failed" => (AgentItemStatus.Failed, "子代理失敗了，沒有做完。" + Tail(report)),
            _ => (AgentItemStatus.Cancelled, "子代理被停下，沒有做完。" + Tail(report)),
        };

        static string Tail(string? report) => report == null ? string.Empty : "\n" + report;
    }

    private static bool IsPointer(string text) => text.Contains("it is not repeated here", StringComparison.Ordinal);

    private static string? Text(JToken? token) => token?.Type == JTokenType.String ? token.ToString() : null;

    /// <summary>去掉 CLI 附註（不是子代理寫的）與頭尾空白；沒有內容回 null</summary>
    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var cleaned = HarnessNote().Replace(text, string.Empty).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>工具結果的文字去掉外框：「[Subagent hand-back] … The report follows:」之前、結尾的 agentId 與 usage，內文每行縮排的兩格</summary>
    private static string Unframe(string text)
    {
        var body = AgentTail().Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), string.Empty);
        var frame = HandbackFrame().Match(body);
        if (!frame.Success)
            return body;
        var lines = body[(frame.Index + frame.Length)..].Split('\n');
        return string.Join("\n", lines.Select(l => l.StartsWith("  ", StringComparison.Ordinal) ? l[2..] : l));
    }

    [GeneratedRegex(@"^[ \t]*\[Harness note, not part of the agent's report:[^\n]*\][ \t]*(?:\n|$)", RegexOptions.Multiline)]
    private static partial Regex HarnessNote();

    [GeneratedRegex(@"^\[Subagent hand-back\][^\n]*The report follows:\n", RegexOptions.Multiline)]
    private static partial Regex HandbackFrame();

    [GeneratedRegex(@"\nagentId: \S+ \(use SendMessage[^\n]*(?:\n<usage>.*?</usage>)?\s*$", RegexOptions.Singleline)]
    private static partial Regex AgentTail();
}
