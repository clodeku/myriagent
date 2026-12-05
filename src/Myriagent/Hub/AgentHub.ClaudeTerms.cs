using Myriagent.Agents;
using Myriagent.Core;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// Claude 帳戶要先回答 Anthropic 更新的使用條款（CLI 2.1.337 的 startup_failure_reason consumer_terms_*；web-protocol 的 Header.claudeTerms、
/// claudeTermsTerminal；2026-12-05 使用者要求）：app 開的 claude 沒有終端機可以詢問，直接拒絕啟動，那個帳戶的對話全部開不了。
/// 錯誤訊息照常加進對話（ClaudeStartupFailureRules 的中文說明），另外在輸入框上方常駐一行：要在終端機回答的給「開終端機處理」
/// （以這個帳戶的設定資料夾開互動的 claude，使用者在裡面看完、回答），要到網頁同意的給網址。
/// 只在記憶體：CLI 下次成功啟動（AgentSessionStartedEvent）、換了帳戶就拿掉
/// </summary>
internal sealed partial class AgentHub
{
    private sealed partial class ConversationState
    {
        /// <summary>要先回答使用條款；null＝沒有</summary>
        public ClaudeTermsState? ClaudeTerms;
    }

    /// <param name="AccountId">被拒絕的是哪個帳戶：對話換了帳戶就不算</param>
    private sealed record ClaudeTermsState(string AccountId, ClaudeTermsAction Action, string? Url);

    private void OnTermsRequired(ConversationState c, AgentTermsRequiredEvent ev)
    {
        c.ClaudeTerms = new ClaudeTermsState(c.Meta.AccountId, ev.Action, ev.Url);
        Log.Warn($"對話 {c.Meta.Id} 的 Claude 帳戶要先回答更新的使用條款（{(ev.Action == ClaudeTermsAction.Terminal ? "終端機" : "網頁")}），CLI 拒絕啟動");
        MarkHeaderDirty(c);
    }

    private void ForgetClaudeTerms(ConversationState c)
    {
        if (c.ClaudeTerms == null)
            return;
        c.ClaudeTerms = null;
        MarkHeaderDirty(c);
    }

    /// <summary>這個對話要先回答使用條款（測試）：(帳戶, 怎麼回答, 網址)；沒有是 null</summary>
    internal (string AccountId, ClaudeTermsAction Action, string? Url)? ClaudeTermsOf(string conversationId)
        => conversations.TryGetValue(conversationId, out var c) && c.ClaudeTerms is { } t ? (t.AccountId, t.Action, t.Url) : null;

    /// <summary>開終端機回答使用條款（claudeTermsTerminal）：以這個帳戶的設定資料夾開互動的 claude，工作資料夾是對話的</summary>
    private void OpenClaudeTermsTerminal(IAgentView view, ConversationState? c)
    {
        if (c == null || c.IsReplica || c.ClaudeTerms is not { Action: ClaudeTermsAction.Terminal } terms || terms.AccountId != c.Meta.AccountId)
            return;
        // 工作資料夾不見了（cwd_unavailable 之類）由 OpenClaudeTerminal 改用使用者資料夾
        var error = accounts.OpenClaudeTerminal(terms.AccountId, GetWorkingDirectory(c));
        Toast(error ?? "已開啟終端機視窗：在裡面看完並回答更新的使用條款，關掉視窗後再送一次", isError: error != null, view: view);
    }

    /// <summary>標頭的 claudeTerms：{account, action:"terminal"|"web", url}；沒有、換了帳戶、副本是 null</summary>
    private JObject? RenderClaudeTerms(ConversationState c)
    {
        if (c.IsReplica || c.ClaudeTerms is not { } terms || terms.AccountId != c.Meta.AccountId)
            return null;
        return new JObject
        {
            ["account"] = accounts.Find(terms.AccountId)?.Label ?? "這個帳戶",
            ["action"] = terms.Action == ClaudeTermsAction.Terminal ? "terminal" : "web",
            ["url"] = terms.Url,
        };
    }
}
