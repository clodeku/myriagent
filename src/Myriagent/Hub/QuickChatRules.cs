using System.Text.RegularExpressions;
using Myriagent.Agents;

namespace Myriagent.Hub;

/// <summary>一則留著的臨時對話（<see cref="QuickChatRules.Prune"/>、<see cref="QuickChatRules.Recent"/> 用）</summary>
/// <param name="UpdatedAt">最後一次有動靜的時間（meta 的 UpdatedAt）</param>
/// <param name="Pinned">現在不能刪：面板上開著、這一輪在執行、背景工作還在跑</param>
internal readonly record struct QuickChatEntry(string Id, DateTime UpdatedAt, bool Pinned = false);

/// <summary>
/// 臨時對話（右上角的對話鈕開的浮動面板，2026-11-11 使用者要求；Hub/AgentHub.QuickChat.cs）的純規則：
/// 標題、念出來的文字、要刪的 CLI 紀錄在哪裡、留最近幾則（2026-12-20）
/// </summary>
internal static class QuickChatRules
{
    public const string Title = "臨時對話";

    /// <summary>這台留最近幾則臨時對話（2026-12-20 使用者要求：保留最近 10 則，開面板時可以回顧與接續）</summary>
    public const int KeepRecent = 10;

    /// <summary>
    /// 瀏覽器版要這台建立的臨時對話的標題：草稿固定的「臨時對話」（或沒給）就取第一則的文字——歷史清單靠標題認是哪一則；
    /// 只附檔、沒有文字的照舊叫「臨時對話」
    /// </summary>
    public static string CreateTitle(string? requested, string? firstText)
    {
        var given = string.IsNullOrWhiteSpace(requested) || requested.Trim() == Title ? null : requested;
        if (given == null && string.IsNullOrWhiteSpace(firstText))
            return Title;
        return RemoteHandlerRules.CreateTitle(given, firstText ?? string.Empty);
    }

    /// <summary>最近的臨時對話，依更新時間新到舊（同時間的依 id，結果固定），最多 <paramref name="keep"/> 則：面板的歷史清單</summary>
    public static IReadOnlyList<QuickChatEntry> Recent(IEnumerable<QuickChatEntry> entries, int keep = KeepRecent)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return keep <= 0 ? [] : Ordered(entries).Take(keep).ToList();
    }

    /// <summary>
    /// 超過保留數、要刪掉的臨時對話的 id（由舊到新）：依更新時間新到舊留前 <paramref name="keep"/> 則，其餘刪掉；
    /// <see cref="QuickChatEntry.Pinned"/> 的這次不刪（面板上開著、還在執行；它佔不佔名額照時間算，放開之後下一次修剪才輪到它）
    /// </summary>
    public static IReadOnlyList<string> Prune(IEnumerable<QuickChatEntry> entries, int keep = KeepRecent)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return Ordered(entries).Skip(Math.Max(0, keep)).Where(e => !e.Pinned).Select(e => e.Id).Reverse().ToList();
    }

    private static IOrderedEnumerable<QuickChatEntry> Ordered(IEnumerable<QuickChatEntry> entries)
        => entries.OrderByDescending(e => e.UpdatedAt).ThenBy(e => e.Id, StringComparer.Ordinal);

    /// <summary>朗讀一則回覆最多念幾個字（超過截斷）</summary>
    public const int MaxSpeechChars = 20_000;

    /// <summary>程式碼區塊不念，換成這句</summary>
    public const string CodeBlockSpoken = "（這裡有一段程式碼，略過）";

    private static readonly Regex FencedCode = new(@"(^|\n)[ \t]*(```|~~~)[^\n]*\n[\s\S]*?(\n[ \t]*\2[^\n]*(?=\n|$)|$)", RegexOptions.CultureInvariant);

    public static bool IsEphemeral(AgentConversation? meta) => meta?.Ephemeral == true;

    /// <summary>朗讀的文字：程式碼區塊換成一句說明、拿掉 Markdown 符號與網址（<see cref="VoiceNotifyRules.Clean"/>）；沒有內容回空字串</summary>
    public static string SpeechText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;
        var text = FencedCode.Replace(markdown.Replace("\r\n", "\n"), m => m.Groups[1].Value + CodeBlockSpoken + "\n");
        return VoiceNotifyRules.Clean(text, MaxSpeechChars);
    }

    /// <summary>
    /// Claude 放這個臨時對話逐字稿的專案資料夾（<c>&lt;設定資料夾&gt;\projects\&lt;工作資料夾換算的名稱&gt;</c>）：臨時對話用自己的工作區，
    /// 這個資料夾只屬於它，整個刪掉。工作資料夾換算的名稱太長被 CLI 截斷時找不到，回 null（不刪別的）
    /// </summary>
    public static string? ClaudeProjectFolder(string? configDirectory, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(configDirectory))
            return null;
        var name = ClaudeStreamRules.ProjectFolderName(workingDirectory);
        return name.Length > 200 ? null : Path.Combine(configDirectory, "projects", name);
    }
}
