namespace Myriagent.Hub;

/// <summary>同步對話框排版（AgentHub.LayoutSync.cs）給使用者看的說明。純函式</summary>
internal static class LayoutSyncRules
{
    /// <summary>套用了另一台的排版：主視窗重新載入後的提示</summary>
    public static string AppliedNotice(string? source, int windows, int tabs, int skipped)
    {
        var who = string.IsNullOrWhiteSpace(source) ? "其他電腦" : "「" + source.Trim() + "」";
        var text = $"已套用{who}的對話框排版：{windows} 個視窗、{tabs} 個分頁";
        if (skipped > 0)
            text += $"；{skipped} 個這台看不到的對話沒有開";
        return text + "。要改回來，在這台的電腦卡片按右鍵選「回復上一個排版」";
    }

    /// <summary>回復了備份的排版：主視窗重新載入後的提示（備份換成了回復之前的排版，再回復一次就換回來）</summary>
    public static string RestoredNotice(string? source, DateTimeOffset savedAt)
    {
        var what = string.IsNullOrWhiteSpace(source)
            ? $"已回復上一個排版（{savedAt.ToLocalTime():M/d HH:mm} 存的）"
            : $"已回復套用「{source.Trim()}」之前的排版";
        return what + "。再選一次「回復上一個排版」可以換回來";
    }
}
