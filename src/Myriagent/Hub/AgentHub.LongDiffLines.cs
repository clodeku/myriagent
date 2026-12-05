using Myriagent.Agents;
using Myriagent.Core;

namespace Myriagent.Hub;

/// <summary>
/// 修改檔案卡裡太長的一行（2026-12-05 擁有者決定）：差異從這一版起由 <see cref="DiffRules.CapLine"/> 截短，
/// 以前存的紀錄在載入時一併截短（<see cref="TrimLongDiffLines"/>）。代理寫的檔案本身不動，只改卡片上顯示的差異
/// </summary>
internal sealed partial class AgentHub
{
    /// <summary>這次執行看過的對話（每個對話只看一次）</summary>
    private readonly HashSet<string> longDiffLinesChecked = new(StringComparer.Ordinal);

    /// <summary>
    /// 載入紀錄時，差異裡超過 <see cref="DiffRules.MaxLineChars"/> 的行照 <see cref="DiffRules.CapLine"/> 截短（換成一份新的清單、不就地改），
    /// 照項目變了的掛鉤發布出去、在背景存紀錄。執行中、等回應的不動（核准卡的差異還在等使用者看；之後新的差異本來就截短了）。
    /// 每次執行每個對話只看一次
    /// </summary>
    private void TrimLongDiffLines(ConversationState c)
    {
        if (disposed || c.IsDraft || c.IsReplica || !longDiffLinesChecked.Add(c.Meta.Id))
            return;
        List<AgentChatItem>? changed = null;
        long before = 0, after = 0;
        foreach (var item in c.Items)
        {
            if (item is null || item.Status is AgentItemStatus.Running or AgentItemStatus.Waiting || !DiffRules.HasLongLine(item.Diff))
                continue;
            var capped = DiffRules.CapLines(new List<AgentDiffLine>(item.Diff!));
            before += DiffChars(item.Diff!);
            after += DiffChars(capped);
            item.Diff = capped;
            (changed ??= []).Add(item);
        }

        if (changed is null)
            return;
        Log.Info($"截短以前存的差異：對話 {c.Meta.Id} 有 {changed.Count} 張卡有超過 {DiffRules.MaxLineChars:N0} 字的行，差異 {before:N0} 字 → {after:N0} 字");
        c.ItemsUnsaved = true;
        foreach (var item in changed)
            HookItemChanged(c, item);
        if (!c.Running)
            SaveItemsInBackground(c);
    }

    private static long DiffChars(List<AgentDiffLine> diff)
    {
        long total = 0;
        foreach (var line in diff)
            total += line?.S?.Length ?? 0;
        return total;
    }
}
