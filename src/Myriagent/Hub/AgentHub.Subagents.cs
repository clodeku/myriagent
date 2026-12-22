using Myriagent.Agents;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// Claude 子代理（Agent 工具）的即時用量與背景子代理的結論（<see cref="OnSubagentReport"/>，2026-12-22）。用量（web-protocol 的 Header.subagents；2026-10-26）：task_progress 每做一步送一次 token 合計、工具次數與最近的工具，
/// 結束時 task_notification 帶最後的數字。中樞以 tool_use_id 對到那張工具卡、以項目 id 放在標頭，網頁畫在卡片上。
/// 只在記憶體：子代理常在背景跑到這一輪結束之後（那時 ToolItems 已清掉），所以 tool_use_id 對到的項目另外記著
/// </summary>
internal sealed partial class AgentHub
{
    /// <summary>標頭最多帶幾個子代理（最近的）</summary>
    internal const int MaxSubagentUsages = 30;

    /// <summary>最多記幾張子代理卡（對照表只在記憶體；超過就丟掉最早記下的）</summary>
    internal const int MaxSubagentCards = 300;

    private sealed partial class ConversationState
    {
        /// <summary>子代理的 tool_use_id → 工具卡的項目 id（一輪結束後還在背景跑的子代理也找得到卡片）</summary>
        public Dictionary<string, string>? SubagentCards;

        /// <summary>項目 id → 子代理最近的用量（依更新的先後，最舊的先丟；Dictionary 刪了再加會補進空出來的位置，順序不可靠）</summary>
        public OrderedDictionary<string, SubagentUsage>? SubagentUsages;
    }

    private static void RememberSubagentCard(ConversationState c, string toolUseId, AgentChatItem item)
    {
        c.SubagentCards ??= new Dictionary<string, string>(StringComparer.Ordinal);
        if (c.SubagentCards.Count >= MaxSubagentCards && !c.SubagentCards.ContainsKey(toolUseId))
            c.SubagentCards.Remove(c.SubagentCards.Keys.First());
        c.SubagentCards[toolUseId] = item.Id;
    }

    /// <summary>
    /// 背景子代理的結論到了（這一輪常常已經結束，也可能是換版接回之後、換帳戶後留守的程序回報的）：換掉卡片上的「結論還沒回來」。
    /// 續接時「上一個程序結束時還沒做完」只改還在等的卡片；還有留守的程序時不改——那個子代理其實還在留守的程序裡跑，新開的程序不知道
    /// </summary>
    private void OnSubagentReport(ConversationState c, AgentSubagentReportEvent report)
    {
        if (c.SubagentCards == null || !c.SubagentCards.TryGetValue(report.ToolUseId, out var itemId))
            return;
        EnsureItems(c);
        if (c.Index.Find(c.Items, itemId) is not { Kind: AgentItemKind.Tool } item)
            return;
        if (report.Unfinished && (c.Carried.Count > 0 || !ClaudeSubagentReportRules.IsPending(item.Output)))
            return;
        item.Output = report.Again && !ClaudeSubagentReportRules.IsPending(item.Output)
            ? AgentHubRules.AppendToolOutput(item.Output, "\n\n── 子代理又回報 ──\n" + report.Output)
            : AgentHubRules.TrimToolOutput(report.Output);
        item.Status = report.Status;
        MarkItemDirty(c, item);
        if (!c.Running && !c.IsDraft)
            SaveConversation(c, saveItems: true);
    }

    private void OnSubagentUsage(ConversationState c, SubagentUsage usage)
    {
        if (c.ToolItems.TryGetValue(usage.ToolUseId, out var item) || c.BackgroundToolItems.TryGetValue(usage.ToolUseId, out item))
            RememberSubagentCard(c, usage.ToolUseId, item);
        if (c.SubagentCards == null || !c.SubagentCards.TryGetValue(usage.ToolUseId, out var itemId))
            return;
        c.SubagentUsages ??= new OrderedDictionary<string, SubagentUsage>(StringComparer.Ordinal);
        c.SubagentUsages.Remove(itemId);
        c.SubagentUsages[itemId] = usage;
        while (c.SubagentUsages.Count > MaxSubagentUsages)
        {
            var oldest = c.SubagentUsages.GetAt(0).Key;
            c.SubagentUsages.RemoveAt(0);
            foreach (var key in c.SubagentCards.Where(p => p.Value == oldest).Select(p => p.Key).ToList())
                c.SubagentCards.Remove(key);
        }
        MarkHeaderDirty(c);
    }

    /// <summary>標頭的 subagents：{項目 id: {tokens, tools, ms, last, done}}；沒有是 null</summary>
    private static JObject? RenderSubagentUsages(ConversationState c)
    {
        if (c.IsReplica || c.SubagentUsages is not { Count: > 0 } usages)
            return null;
        var result = new JObject();
        foreach (var (itemId, u) in usages)
        {
            result[itemId] = new JObject
            {
                ["tokens"] = u.TotalTokens,
                ["tools"] = u.ToolUses,
                ["ms"] = u.DurationMs,
                ["last"] = u.LastTool,
                ["done"] = u.Done,
            };
        }
        return result;
    }
}
