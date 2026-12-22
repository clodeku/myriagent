using Myriagent.Agents;
using Myriagent.Usage;

namespace Myriagent.Hub;

/// <summary>
/// 只有一個模型的額度用完（Claude 方案裡 Fable 的每週上限，「You've hit your Fable limit」）：帳戶的其他模型還能用。
/// 2026-12-22 使用者要求：說清楚是哪個模型用完，並且可以留在同一個帳戶改用 Opus 接著做（以前一律寫成「Claude 訂閱額度已用完」、換帳戶，
/// 而且把整個帳戶記成用完——重置前的好幾天，用 Opus 的對話也不會換到它）
/// </summary>
internal static class ModelLimitRules
{
    /// <summary>接手的順序：能力最接近的先；用完的那一種跳過</summary>
    private static readonly string[] Families = ["opus", "sonnet", "haiku"];

    /// <summary>
    /// 同一個帳戶裡改用哪個模型：帳戶回報過的模型裡、不是用完的那一種、還有額度（整個帳戶的 5 小時與每週額度也要還有）的第一個；
    /// 同一種有好幾個版本時用不寫版本的那個（opus＝目前的 Opus）。沒有回 null
    /// </summary>
    public static AgentModelOption? Fallback(IReadOnlyList<AgentModelOption>? models, string limitedModel, IReadOnlyList<UsageWindow>? windows, DateTimeOffset now)
    {
        if (models == null || string.IsNullOrWhiteSpace(limitedModel))
            return null;
        foreach (var family in Families)
        {
            if (limitedModel.Contains(family, StringComparison.OrdinalIgnoreCase))
                continue;
            var option = models.FirstOrDefault(m => string.Equals(m.Value, family, StringComparison.OrdinalIgnoreCase))
                         ?? models.FirstOrDefault(m => m.Value.Contains(family, StringComparison.OrdinalIgnoreCase));
            if (option != null && AccountSwitchRules.HasQuota(windows, option.Value, now))
                return option;
        }
        return null;
    }

    /// <summary>用完的那個模型的額度管不管這個對話的模型：名稱含它（fable、claude-fable-5-2）；帳戶預設的模型不知道是哪一個，算</summary>
    public static bool Covers(string limitedModel, string? model)
        => AccountSwitchRules.AppliesToModel(new UsageWindow($"{UsageRules.WeeklyKey}:{limitedModel}", limitedModel, 100, null), model);

    /// <summary>留在同一個帳戶改用別的模型接著做時的提示（設定 modelLimitStay，或按了輸入框上方的按鈕）</summary>
    public static string BuildSwitchedNotice(string? accountLabel, string limitedModel, DateTimeOffset? resetsAt, string toModel, DateTimeOffset now)
        => $"{Account(accountLabel)}的 {limitedModel} 額度已用完{Resets(resetsAt, now)}，留在同一個帳戶改用 {toModel} 從中斷處接著做。要換回 {limitedModel} 時在模型選單選。";

    /// <summary>
    /// 沒有自動接著做時的提示：同一個帳戶可以改用哪個模型。桌面版按輸入框上方的按鈕，網頁版與其他電腦（沒有那個按鈕）自己換模型
    /// </summary>
    /// <param name="othersToo">同一種代理的其他帳戶也看過了、都不能接手</param>
    public static string BuildOfferNotice(string limitedModel, string toModel, bool othersToo)
        => (othersToo ? $"其他 Claude 帳戶也沒有可用的 {limitedModel} 額度（或沒有登入），沒有自動換帳戶。" : string.Empty)
           + $"這個帳戶的其他模型還能用：按輸入框上方的「改用 {toModel} 繼續」，或在模型選單換成 {toModel} 再送出「繼續」，就能在同一個帳戶接著做。";

    /// <summary>給代理的接續訊息（同一個帳戶、同一個對話，先前的工具結果都看得到）</summary>
    public static string BuildContinuation(string limitedModel, IReadOnlyList<string> recentSteps)
    {
        var lines = new List<string>
        {
            $"（系統通知：這個帳戶的 {limitedModel} 額度剛才用完，這一輪在中途停下；Clode Myriagent 已在同一個帳戶改用別的模型接著做，這不是使用者中斷。",
        };
        var steps = (recentSteps ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (steps.Count > 0)
            lines.Add("使用者最後一則訊息之後已經做過的步驟（由舊到新）：" + string.Join("、", steps.Select(s => $"〈{s}〉")) + "。");
        lines.Add("已完成的步驟不要重做；先確認目前的實際狀態（例如相關檔案、git 狀態），再從中斷處繼續原本的工作。");
        lines.Add("使用者沒有另外傳送新訊息；請繼續原本的工作並回報。）");
        return string.Join("\n", lines);
    }

    private static string Account(string? label) => string.IsNullOrWhiteSpace(label) ? "這個帳戶" : $"「{label.Trim()}」";

    private static string Resets(DateTimeOffset? at, DateTimeOffset now) => at is { } r && r > now ? $"（{QuotaWaitRules.When(r, now)} 重置）" : string.Empty;
}
