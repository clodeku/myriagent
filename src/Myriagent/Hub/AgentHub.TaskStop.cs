using Myriagent.Agents;
using Myriagent.Core;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 強制停止背景工作（web-protocol 的 taskStop；2026-10-25 使用者要求「背景工作執行中時要有按鈕可以強制停止」）：等背景工作回報那一行的「停止」
/// 帶 Header.background.tasks[].stopId 停一個，不帶是全部。只認目前回報的背景工作（網頁不能指定別的 id）；背景工作屬於活著的程序，沒有程序不開新的。
/// 停了就在對話加一則提示（代理不會因此自動接著處理：Claude 的 stop_task 不讓 CLI 開一輪、Codex 停掉的指令不接續），沒停掉的原因只提示送指令的視窗。
/// 換帳戶時留著跑背景工作的舊程序（AgentHub.Carried.cs）的背景工作也列在同一行：停一個時找到它所在的程序，全部停止時連留守的一起
/// </summary>
internal sealed partial class AgentHub
{
    private sealed partial class ConversationState
    {
        /// <summary>停止背景工作還在進行（連按只做一次）</summary>
        public bool BackgroundStopping;
    }

    private async Task StopBackgroundTaskAsync(IAgentView view, ConversationState? c, string? stopId)
    {
        if (c == null || c.IsReplica || c.IsDraft || c.BackgroundStopping)
            return;
        // 這個對話現在的程序的背景工作（沒有程序就當沒有）與留守的舊程序的
        var work = c.Session != null ? BackgroundOf(c) : null;
        var carriedLive = LiveCarried(c).Where(k => k.Work.Count > 0).ToList();
        if (work == null && carriedLive.Count == 0)
        {
            Toast("背景工作已經結束了", view: view);
            return;
        }
        // 要停的：(哪個程序, 留守的是哪一個, 哪個背景工作〔null＝那個程序的全部〕, 那個程序有幾個, 有哪些)
        var targets = new List<(IAgentSession Session, CarriedSession? Carried, AgentBackgroundTool? Tool, int Count, IReadOnlyList<AgentBackgroundTool> Tools)>();
        AgentBackgroundTool? tool = null;
        if (!string.IsNullOrEmpty(stopId))
        {
            if (work?.Tools.FirstOrDefault(t => t.StopId == stopId) is { } own)
            {
                tool = own;
                targets.Add((c.Session!, null, own, 1, [own]));
            }
            else if (FindCarriedTool(c, stopId) is { } found)
            {
                tool = found.Tool;
                targets.Add((found.Carried.Session, found.Carried, found.Tool, 1, [found.Tool]));
            }
            else
            {
                Toast("這個背景工作已經結束了", view: view);
                return;
            }
        }
        else
        {
            if (work != null)
                targets.Add((c.Session!, null, null, work.Count, work.Tools));
            foreach (var carried in carriedLive)
                targets.Add((carried.Session, carried, null, carried.Work.Count, carried.Work.Tools));
        }

        c.BackgroundStopping = true;
        int stopped = 0;
        int total = 0;
        string? error = null;
        var stoppedTools = new List<AgentBackgroundTool>();
        try
        {
            foreach (var target in targets)
            {
                total += target.Count;
                // 留守的先記下是使用者停的：結束的回報要寫「使用者按了停止」、不必為它叫回代理（沒停成再拿掉）
                if (target.Carried is { } k)
                {
                    if (target.Tool?.StopId is { Length: > 0 } id)
                        k.StoppedByUser.Add(id);
                    else if (target.Tool == null)
                        k.AllStopped = true;
                }
                AgentBackgroundStopResult result;
                try
                {
                    result = await target.Session.StopBackgroundWorkAsync(target.Tool?.StopId);
                }
                catch (Exception ex)
                {
                    Log.Warn($"停止背景工作失敗：{ex.Message}");
                    result = new AgentBackgroundStopResult(0, ex.Message);
                }
                if (result.Stopped > 0)
                {
                    stopped += result.Stopped;
                    stoppedTools.AddRange(target.Tools);
                }
                else if (target.Carried is { } kept)
                {
                    if (target.Tool?.StopId is { Length: > 0 } id)
                        kept.StoppedByUser.Remove(id);
                    else if (target.Tool == null)
                        kept.AllStopped = false;
                }
                error ??= result.Error;
            }
        }
        finally
        {
            c.BackgroundStopping = false;
        }
        if (disposed || !conversations.TryGetValue(c.Meta.Id, out var live) || !ReferenceEquals(live, c))
            return;
        // 背景活動日誌：使用者按了停止（全部或其中一個）與結果
        Journal("bg.stop", c, new JObject
        {
            ["all"] = tool == null,
            ["tool"] = tool != null ? BackgroundJournalRules.Tool(tool) : null,
            ["count"] = total,
            ["stopped"] = stopped,
            ["carried"] = targets.Any(t => t.Carried != null) ? true : null,
            ["error"] = BackgroundJournalRules.Clip(error),
        });
        if (stopped > 0)
        {
            var notice = tool != null ? BackgroundWorkRules.StoppedNotice(1, [tool]) : BackgroundWorkRules.StoppedNotice(total, stoppedTools);
            AddItem(c, new AgentChatItem { Kind = AgentItemKind.Notice, Text = notice, NoticeKind = AgentNoticeKind.BackgroundTask });
            SaveConversation(c, saveItems: true);
        }
        if (error != null)
            Toast((stopped > 0 ? "有背景工作沒有停止：" : "沒有停止背景工作：") + error, isError: true, view: view);
    }
}
