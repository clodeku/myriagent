using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Myriagent.Agents;

/// <summary>使用條款要怎麼回答：在終端機開 claude、或到 claude.ai 的網頁</summary>
internal enum ClaudeTermsAction
{
    Terminal,
    Web,
}

/// <param name="Reason">CLI 的 startup_failure_reason（原文）</param>
/// <param name="Message">給使用者看的說明（中文；CLI 的原文接在後面）</param>
/// <param name="Terms">要先回答更新的使用條款時怎麼回答；其他原因是 null</param>
/// <param name="TermsUrl">到網頁同意時的網址（只收 claude.ai／claude.com／anthropic.com 的 https）</param>
internal sealed record ClaudeStartupFailure(string Reason, string Message, ClaudeTermsAction? Terms, string? TermsUrl);

/// <summary>
/// Claude 拒絕啟動時 result 帶的原因（startup_failure_reason；2026-12-05 實測 2.1.337，docs/protocol-notes.md「Claude：Bash 改了哪些檔案、啟動失敗的原因…（2.1.337）」）：
/// 一律是 subtype error_during_execution、is_error、數字都是 0、errors 是 CLI 的英文說明。app 啟動時設了
/// CLAUDE_CODE_STARTUP_FAILURE_RESULTS，已知原因的失敗都會有這一則（沒設時有些只印在 stderr）。
/// 最要緊的是 2.1.337 新增的 consumer_terms_*：帳戶還沒回答 Anthropic 更新的使用條款時，沒有終端機的 claude（app 開的都是）直接拒絕，
/// 那個帳戶的對話全部開不了——要在終端機以那個帳戶的設定資料夾開 claude 回答（review_in_terminal），或到 claude.ai 同意（accept_on_web）
/// </summary>
internal static partial class ClaudeStartupFailureRules
{
    /// <summary>
    /// 續接的程序還沒 init 就失敗時，可不可以當成「找不到原本的對話」改開新的接手（ClaudeAgentSession 的 RecoverFromMissingSessionAsync）：
    /// 沒有原因（舊版 CLI、或不是啟動失敗）照舊可以，有原因的只有 resume_target_not_found 可以——使用條款、工作資料夾不見了這類拒絕
    /// 開新的也一樣被拒，還會把原本的 CLI 對話換掉
    /// </summary>
    public static bool AllowsFreshSession(string? reason) => reason is null || reason == "resume_target_not_found";

    /// <summary>result 帶了 startup_failure_reason 就是啟動失敗；沒有回 null</summary>
    public static ClaudeStartupFailure? Of(JObject? result)
    {
        if (result?["startup_failure_reason"] is not JValue { Type: JTokenType.String } value || value.ToString().Trim() is not { Length: > 0 } reason)
            return null;
        var cliText = (result["errors"] as JArray)?.Where(e => e.Type == JTokenType.String).Select(e => e.ToString().Trim()).Where(e => e.Length > 0).ToList();
        var original = cliText is { Count: > 0 } ? string.Join("\n", cliText) : null;
        ClaudeTermsAction? terms = reason switch
        {
            "consumer_terms_review_in_terminal" => ClaudeTermsAction.Terminal,
            "consumer_terms_accept_on_web" => ClaudeTermsAction.Web,
            _ => null,
        };
        var url = terms == ClaudeTermsAction.Web ? TermsUrl(original) : null;
        return new ClaudeStartupFailure(reason, Describe(reason, original, url), terms, url);
    }

    /// <summary>給使用者看的說明：已知原因一句中文、說明怎麼處理，後面接 CLI 的原文（不認得的原因只有原文）</summary>
    public static string Describe(string reason, string? cliText, string? termsUrl = null)
    {
        var head = reason switch
        {
            "consumer_terms_review_in_terminal" =>
                "這個 Claude 帳戶還沒回答 Anthropic 更新的使用條款，app 開的 Claude 沒有終端機可以詢問，所以拒絕開始。"
                + "請在對話所在的電腦按輸入框上方的「開終端機處理」，在跳出的視窗裡看完並回答，關掉視窗後再送一次。",
            "consumer_terms_accept_on_web" =>
                "這個 Claude 帳戶要先到 claude.ai 同意 Anthropic 更新的使用條款才能使用（網頁登入的要是同一個帳戶），同意之後再送一次。"
                // 網址自成一段：後面接著中文時 Markdown 的自動連結會把中文也算進網址
                + (termsUrl != null ? $"\n\n{termsUrl}" : ""),
            "resume_target_not_found" => "找不到要接續的 Claude 對話紀錄（可能被刪除或搬走了），這次沒有開始。",
            "cwd_unavailable" => "工作資料夾不見了或讀不到（被刪除、搬走或沒有權限），Claude 拒絕開始。請換一個工作資料夾再送。",
            "config_file_invalid" => "Claude 的設定檔不是正確的 JSON，修好之前每次都會拒絕開始（原文說明了是哪個檔、怎麼修）。",
            "shell_tool_missing" => "這台電腦找不到 Git Bash，PowerShell 也不能用，Claude 沒有可以執行指令的工具，拒絕開始。",
            "temp_dir_unusable" => "Claude 的暫存資料夾不安全或建立不了，拒絕開始。",
            "session_held_by_background" => "這個 Claude 對話正在別處以背景工作階段執行，現在不能接續。",
            "cli_version_too_old" => "這個 Claude Code 版本太舊，Anthropic 不再接受，請更新 Claude Code。",
            "proxy_invalid" => "代理伺服器（proxy）的設定不是完整的網址，Claude 拒絕開始。",
            "org_signin_ended" => "這個帳戶的組織登入已經結束（Claude 已移除那個登入），請重新登入。",
            "org_config_refused" => "組織的設定拒絕了這個登入（工作階段過期、被撤銷，或組織不讓這個帳戶用 Claude Code），請重新登入或請管理員處理。",
            "org_config_required_unavailable" => "組織要求的設定載入不了（網路或 Anthropic 暫時有問題），可以稍後再試。",
            "worktree_unverified" => "這個對話的 worktree 現在檢查不了，可以稍後再試。",
            "worktree_resume_refused" => "這個對話的 worktree 沒有通過安全檢查，Claude 拒絕接續。",
            _ => null,
        };
        var tail = string.IsNullOrWhiteSpace(cliText) ? null : cliText.Trim();
        if (head == null)
            return tail != null ? $"Claude 拒絕開始（{reason}）：{tail}" : $"Claude 拒絕開始（{reason}）";
        return tail != null ? $"{head}\n\n{tail}" : head;
    }

    /// <summary>說明裡的同意網址：第一個 https 網址、主機是 claude.ai／claude.com／anthropic.com（含子網域）；沒有回 null</summary>
    public static string? TermsUrl(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        foreach (Match match in UrlPattern().Matches(text))
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', ')', '）', '」', '>', '"', '\'');
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                continue;
            var host = uri.Host.ToLowerInvariant();
            if (TermsHosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal)))
                return uri.AbsoluteUri;
        }
        return null;
    }

    private static readonly string[] TermsHosts = { "claude.ai", "claude.com", "anthropic.com" };

    [GeneratedRegex(@"https://[^\s<>""'）」]+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();
}
