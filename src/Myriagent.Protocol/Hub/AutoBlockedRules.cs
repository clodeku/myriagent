using System.Text.RegularExpressions;
using Myriagent.Agents;

namespace Myriagent.Hub;

/// <summary>
/// Claude 的自動模式沒有執行的動作：提示的文字與「同意並重試」「重試」要送的那一則訊息（2026-12-22 使用者要求；
/// 實測 docs/protocol-notes.md「Claude：子代理的結論、自動模式擋下後重試…」）。
/// <para>
/// 自動模式擋下的動作，使用者在對話裡**說出那個動作**並同意之後就會放行（實測要把指令寫出來，只說「繼續」不會放行）。所以提示把動作原樣列在程式碼區塊，
/// 按鈕送出的是一則看得到的一般訊息，內容就是那一塊——使用者同意的和畫面上看到的一字不差。要送的字由提示的文字推出來（<see cref="RetryText"/>，
/// 兩邊在同一個檔裡），不另外存欄位：同步到其他電腦與瀏覽器版的提示照樣有按鈕，送的是一般的 <c>send</c>
/// </para>
/// </summary>
internal static partial class AutoBlockedRules
{
    /// <summary>一個動作最多列多長（太長的指令截短；檢查時看的是代理重新送的完整指令）</summary>
    public const int MaxActionLength = 2000;

    /// <summary>一則提示最多列幾個動作</summary>
    public const int MaxListed = 5;

    /// <summary>同意時送的第一行（實測放行的說法；改字要重新實測）</summary>
    public const string ConsentLead = "我同意執行剛才被自動模式擋下的這個動作，請照原樣再執行一次：";

    /// <summary>沒有判斷結果的重試：不是同意，只是請它再送一次</summary>
    public const string RetryLead = "剛才這些動作沒有經過檢查、沒有執行，請照原樣再試一次：";

    /// <summary>這一種提示有沒有按鈕</summary>
    public static bool CanRetry(AgentNoticeKind? kind) => kind is AgentNoticeKind.AutoBlocked or AgentNoticeKind.AutoUnchecked;

    /// <summary>一個動作寫成一行（或幾行）：「Bash：指令」；沒有內容時只有工具名稱</summary>
    public static string Action(string? tool, string? target)
    {
        var name = string.IsNullOrWhiteSpace(tool) ? "工具" : tool.Trim();
        var text = (target ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length == 0)
            return name;
        if (text.Length > MaxActionLength)
            text = text[..(char.IsHighSurrogate(text[MaxActionLength - 1]) ? MaxActionLength - 1 : MaxActionLength)] + "…（太長，只列到這裡）";
        return $"{name}：{text}";
    }

    /// <summary>提示的文字：說明，接著把動作列在程式碼區塊（圍欄比內容裡最長的一串反引號再長一個，內容不會提早結束它）；沒有動作就只有說明</summary>
    public static string Compose(string head, IReadOnlyList<string> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        if (actions.Count == 0)
            return head;
        var body = string.Join("\n", actions.Take(MaxListed)) + (actions.Count > MaxListed ? $"\n…等 {actions.Count} 項" : string.Empty);
        int run = 0, longest = 0;
        foreach (char ch in body)
        {
            run = ch == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{head}\n\n{fence}text\n{body}\n{fence}";
    }

    [GeneratedRegex(@"\n\n(?<fence>`{3,})text\n(?<body>.*)\n\k<fence>\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Block();

    /// <summary>
    /// 按鈕要送的那一則：這一種提示、而且文字裡有列出動作時才有。文字被截短（同步的上限）或遮掉疑似權杖的內容之後就不是原本的動作了，回 null（沒有按鈕）
    /// </summary>
    public static string? RetryText(AgentNoticeKind? kind, string? noticeText)
    {
        if (!CanRetry(kind) || string.IsNullOrEmpty(noticeText) || Block().Match(noticeText) is not { Success: true } block)
            return null;
        var body = block.Groups["body"].Value;
        if (string.IsNullOrWhiteSpace(body) || body.Contains(Sync.CredentialLeakRules.Replacement, StringComparison.Ordinal))
            return null;
        return (kind == AgentNoticeKind.AutoBlocked ? ConsentLead : RetryLead) + "\n" + body;
    }
}
