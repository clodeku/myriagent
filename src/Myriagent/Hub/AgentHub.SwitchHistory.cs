using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Core;

namespace Myriagent.Hub;

/// <summary>
/// 換到另一個 Claude 帳戶時帶著完整的對話紀錄（2026-12-22 擁有者決定，取代以前「換帳戶一律附前文節錄」）：換帳戶的當下把舊帳戶的逐字稿
/// 在背景複製到這個對話的 <c>fork-source\</c>（和延伸成新對話同一個做法，AgentHub.Fork.cs），新帳戶第一次啟動以
/// <c>--resume &lt;副本&gt; --fork-session --session-id &lt;新的 sid&gt;</c> 接著做，看得到先前的工具結果；分支好了就刪掉副本。
/// 停下的那一輪 result 到的時候逐字稿已經寫完整（實測，protocol-notes「Claude：子代理的結論、自動模式擋下後重試…」），不必等舊程序關閉。
/// 換到別家代理、還沒建立過的、找不到或複製不了逐字稿的，照舊附前文節錄
/// </summary>
internal sealed partial class AgentHub
{
    private sealed partial class ConversationState
    {
        /// <summary>換帳戶時正在背景複製的逐字稿（結果：副本在了）；送出之前等它。null＝沒有在複製（副本已經在，或根本沒有）</summary>
        public Task<bool>? ForkSourceCopy;
    }

    /// <summary>這次換帳戶要交給新帳戶的逐字稿（舊的會話還在時問）；null＝附前文節錄</summary>
    private string? SwitchTranscriptOf(ConversationState c, AgentAccount to)
    {
        if (to.Provider != AgentProvider.Claude || c.Meta.Provider != AgentProvider.Claude || c.IsDraft || c.IsReplica || !c.Meta.SessionStarted)
            return null;
        // 上次換帳戶（或延伸）之後還沒送出過：副本就是這個對話的內容（可能還在複製），沿用
        if (c.Meta.ForkSourceTranscript is { } pending)
            return pending;
        return ForkTranscriptOf(c) is { Length: > 0 } transcript && File.Exists(transcript) ? transcript : null;
    }

    /// <summary>
    /// 換過帳戶之後（meta 已是新帳戶）：把逐字稿複製成這個對話的副本，下一次啟動 CLI 從它分支。副本在背景複製，送出之前等它（<see cref="EnsureForkSourceAsync"/>）
    /// </summary>
    private void CarryTranscript(ConversationState c, string transcript)
    {
        c.Meta.SessionId = Guid.NewGuid().ToString();
        c.Meta.SessionStarted = true;
        c.Meta.HistoryFromOtherAccount = true;
        if (transcript == c.Meta.ForkSourceTranscript)
            return;
        var folder = Path.Combine(store.GetConversationDirectory(c.Meta.Id), ConversationForkRules.SourceFolderName);
        var target = Path.Combine(folder, Path.GetFileName(transcript));
        c.Meta.ForkSourceTranscript = target;
        try
        {
            // 資料夾先在這裡建好：背景複製不重建資料夾（對話在複製途中被刪掉時，不能把它的資料夾又建回來）
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"對話 {c.Meta.Id} 換帳戶：建不了放逐字稿副本的資料夾（{ex.Message}），改附前文節錄");
        }
        c.ForkSourceCopy = Task.Run(() => SnapshotTranscript(transcript, target) != null);
    }

    /// <summary>
    /// 送出之前：等換帳戶時的逐字稿副本複製好。副本不在（複製不了、上次 app 在複製途中結束、被刪掉了）就改成開新的 CLI 對話，
    /// 回 false＝這則要附前文節錄
    /// </summary>
    private async Task<bool> EnsureForkSourceAsync(ConversationState c)
    {
        if (!c.Meta.SessionStarted)
            return true;
        while (c.Meta is { SessionStarted: true, ForkSourceTranscript: { } path })
        {
            var copy = c.ForkSourceCopy;
            bool ready = copy != null ? await copy : File.Exists(path);
            // 等的期間又換了一次：等新的那一份
            if (!ReferenceEquals(c.ForkSourceCopy, copy) || c.Meta.ForkSourceTranscript != path)
                continue;
            c.ForkSourceCopy = null;
            if (ready)
                return true;
            Log.Warn($"對話 {c.Meta.Id} 沒有逐字稿的副本可以分支，改開新的 CLI 對話、附前文節錄");
            StartFreshCliSession(c);
        }
        return c.Meta.SessionStarted;
    }

    /// <summary>
    /// 下一則訊息開新的 CLI 對話（換到別家、逐字稿帶不過去、/clear）：舊的 session、分支的來源與回溯的分支點都不再用。
    /// 分支點要一起清：留著的話，之後重開程序會叫 CLI 從一則不在新對話裡的訊息接續
    /// </summary>
    private void StartFreshCliSession(ConversationState c)
    {
        ForgetForkSource(c);
        c.Meta.SessionId = InitialSessionId(c.Meta.Provider);
        c.Meta.SessionStarted = false;
        c.Meta.SessionAccountId = null;
        c.Meta.ResumeAt = null;
        c.Meta.HistoryFromOtherAccount = null;
        c.ContextUsage = null;
    }

    /// <summary>測試用：當成 app 重新啟動過（複製的工作只在記憶體）</summary>
    internal void ForgetForkSourceCopyForTest(string conversationId) => conversations[conversationId].ForkSourceCopy = null;

    /// <summary>測試用：換掉複製的工作（送出的途中停在等副本的那一步）</summary>
    internal void SetForkSourceCopyForTest(string conversationId, Task<bool> copy) => conversations[conversationId].ForkSourceCopy = copy;

    /// <summary>剛換過帳戶的對話：新的代理怎麼知道前情（給提示與接續訊息的文字）</summary>
    private static SwitchHistory HistoryOf(ConversationState c)
        => c.Meta is { Provider: AgentProvider.Claude, SessionStarted: true, ForkSourceTranscript: not null }
            ? new SwitchHistory(Full: true, c.ContextUsage?.UsedTokens)
            : default;
}
