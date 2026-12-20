using Myriagent.Accounts;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Sync;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

// 臨時對話（2026-11-11 使用者要求：右上角的對話鈕開一個浮動面板，問日常、不屬於任何專案的問題，可以選帳戶、模型與推理強度、不用選工作資料夾；
// 回覆可以按「朗讀」念出來）。是一般的對話（同樣的會話、權限、核准），只是：
// - meta 的 Ephemeral＝true：不列在對話清單與搜尋（ListedConversations）、桌面開的不上伺服器（localOnly）、工作資料夾是對話自己的工作區；
// - 這台只留最近 QuickChatRules.KeepRecent 則（2026-12-20 使用者要求：保留最近 10 則，開面板時可以回顧與接續；以前是關掉面板就刪掉）：
//   網頁關掉面板送 quickChatEnd——還沒送出的草稿丟掉，已建立的留著；超過的在建立新的一則、關掉面板與 app 啟動時刪掉
//   （不進回收區，連 CLI 自己留的逐字稿〔Claude 的 projects\…、Codex 的 rollout〕一起刪）；
// - quickChatHistory 列出留著的（面板的歷史清單）、quickChat 帶 conversationId 把其中一則開回面板接著問、quickChatDelete 刪掉一則或全部。
// 朗讀（speakItem）只在桌面：以語音通知同一個 SAPI 念這則回覆的純文字（QuickChatRules.SpeechText）；瀏覽器版由網頁自己念
internal sealed partial class AgentHub
{
    /// <summary>
    /// quickChat：開一個新的臨時對話（草稿，第一次送出才建立），嵌進網頁的浮動面板（paneId 是面板的記號）；
    /// 帶 <paramref name="conversationId"/> 時把留著的那一則開回面板（回顧、接著問）——已經不在了就回 conversationClosed（同瀏覽器版 open 一個不在的對話：
    /// 網頁的面板說明後自己開新的）
    /// </summary>
    private void QuickChat(IAgentView view, string? accountId, string? paneId, string? conversationId = null)
    {
        if (conversationId != null)
        {
            if (conversations.TryGetValue(conversationId, out var kept) && IsKeptQuickChat(kept))
                Open(view, kept, paneId);
            else
                Post(view, new JObject { ["type"] = "conversationClosed", ["conversationId"] = conversationId });
            return;
        }
        var account = PickQuickChatAccount(accountId);
        if (account == null)
        {
            Toast("沒有可用的帳戶，請先登入一個帳戶", isError: true, view);
            return;
        }
        // 臨時對話不改一般新對話預設的帳戶（CreateDraft 會記成上次用的帳戶）
        var lastAccount = settings.LastAccountId;
        var c = CreateDraft(view, account);
        settings.LastAccountId = lastAccount;
        c.Meta.Ephemeral = true;
        c.Meta.Title = QuickChatRules.Title;
        c.Meta.WorkingDirectory = null;
        c.Meta.SyncPolicy = ConversationSyncPolicies.LocalOnly;
        PostConversation(view, c, paneId);
        MarkAccountsDirty();
    }

    /// <summary>指定的（這台的 id 或帳戶目錄的邏輯 id）可用就用它，否則同一般新對話的預設：上次用的、第一個 Claude、第一個</summary>
    private AgentAccount? PickQuickChatAccount(string? requested)
    {
        var ready = accounts.Accounts.Where(ScheduleAccountUsable).ToList();
        return ready.FirstOrDefault(a => a.Id == requested || (requested != null && a.LogicalAccountId == requested))
               ?? ready.FirstOrDefault(a => a.Id == settings.LastAccountId)
               ?? ready.FirstOrDefault(a => a.Provider == AgentProvider.Claude)
               ?? ready.FirstOrDefault();
    }

    /// <summary>
    /// 臨時對話這次不念語音通知嗎：面板上開著它時回覆由網頁自動朗讀（或使用者自己按朗讀），「完成」「失敗」只會和它疊在一起（2026-11-17）；
    /// 瀏覽器版開在這台的（不是 localOnly）由瀏覽器自己朗讀，這台照舊不念。這台開的、面板關著時做完的（留在歷史裡，2026-12-20）
    /// 沒有人朗讀：照一般的對話念
    /// </summary>
    private static bool QuickChatSilent(ConversationState c)
        => c.Meta.Ephemeral == true && (c.ViewIds.Count > 0 || c.Meta.SyncPolicy != ConversationSyncPolicies.LocalOnly);

    /// <summary>點系統通知要開的是不是留著的臨時對話（宿主在 focusConversation 帶 quick：網頁把它開回面板，不開成分頁）</summary>
    public bool IsQuickChat(string conversationId) => conversations.TryGetValue(conversationId, out var c) && IsKeptQuickChat(c);

    /// <summary>這台留著的臨時對話：送出過的（草稿不算）、不是其他電腦的複本</summary>
    private static bool IsKeptQuickChat(ConversationState c) => QuickChatRules.IsEphemeral(c.Meta) && !c.IsDraft && !c.IsReplica;

    /// <summary>
    /// quickChatEnd：面板放開這個臨時對話（關掉面板、開新的、換成歷史裡的另一則）。只收臨時對話：還沒送出過的草稿直接丟掉；
    /// 已建立的留著（這個視窗不再看它，執行中的照常做完），再把超過保留數的刪掉
    /// </summary>
    private void EndQuickChat(IAgentView view, ConversationState? c)
    {
        if (c == null || !QuickChatRules.IsEphemeral(c.Meta) || c.IsReplica)
            return;
        if (c.IsDraft)
        {
            DiscardDraft(c);
            return;
        }
        Close(view, c);
        PruneQuickChats();
    }

    /// <summary>
    /// 刪掉一則臨時對話（歷史清單的刪除、超過保留數、瀏覽器版的遠端刪除）：停下、刪掉對話資料夾（不進回收區）與 CLI 的逐字稿；
    /// 草稿（還沒送出過）直接丟掉。不是臨時對話、其他電腦的複本不處理
    /// </summary>
    private void DeleteQuickChat(ConversationState? c)
    {
        if (c == null || !QuickChatRules.IsEphemeral(c.Meta) || c.IsReplica)
            return;
        if (c.IsDraft)
        {
            DiscardDraft(c);
            return;
        }
        var cleanup = CliTraceOf(c.Meta);
        Delete(c);
        if (cleanup != null)
            DeleteCliTraceLater(cleanup);
    }

    /// <summary>quickChatDelete：刪掉歷史裡的一則（<paramref name="all"/>＝留著的全部刪掉，面板上開著的也是），再回最新的歷史清單</summary>
    private void DeleteQuickChats(IAgentView view, ConversationState? c, bool all)
    {
        if (all)
        {
            foreach (var kept in conversations.Values.Where(IsKeptQuickChat).ToList())
                DeleteQuickChat(kept);
        }
        else if (c != null && IsKeptQuickChat(c))
            DeleteQuickChat(c);
        PostQuickChatHistory(view);
    }

    /// <summary>現在不能因為超過保留數而刪：有視窗開著它（面板上）、這一輪在執行、背景工作還在跑、等你回應</summary>
    private bool QuickChatPinned(ConversationState c) => c.ViewIds.Count > 0 || c.Running || HasBackgroundWork(c) || AwaitsUser(c);

    private IEnumerable<QuickChatEntry> QuickChatEntries()
        => conversations.Values.Where(IsKeptQuickChat).Select(c => new QuickChatEntry(c.Meta.Id, c.Meta.UpdatedAt, QuickChatPinned(c)));

    /// <summary>這台只留最近 <see cref="QuickChatRules.KeepRecent"/> 則臨時對話：超過的刪掉（開著、還在執行的這次不刪）</summary>
    private void PruneQuickChats()
    {
        foreach (var id in QuickChatRules.Prune(QuickChatEntries()))
        {
            if (conversations.TryGetValue(id, out var old))
                DeleteQuickChat(old);
        }
    }

    /// <summary>新的一則臨時對話建立了（第一次送出、瀏覽器版要這台建立）：這一輪的處理做完再修剪（不在送出途中刪別的對話）</summary>
    private void PruneQuickChatsLater() => host.BeginInvoke(() =>
    {
        if (!disposed)
            PruneQuickChats();
    });

    /// <summary>
    /// quickChatHistory：留著的臨時對話（新到舊，最多 <see cref="QuickChatRules.KeepRecent"/> 則）只回給發起的視窗：
    /// <c>{ type, keep, items: [{ id, title, updatedAt, accountId, provider, running, waiting, background, unread }] }</c>
    /// </summary>
    private void PostQuickChatHistory(IAgentView view)
    {
        var items = new JArray();
        foreach (var entry in QuickChatRules.Recent(QuickChatEntries()))
        {
            if (!conversations.TryGetValue(entry.Id, out var c))
                continue;
            items.Add(new JObject
            {
                ["id"] = c.Meta.Id,
                ["title"] = c.Meta.Title,
                ["updatedAt"] = ToUnixMs(c.Meta.UpdatedAt),
                ["accountId"] = c.Meta.AccountId,
                ["provider"] = c.Meta.Provider.ToString(),
                ["running"] = c.Running,
                ["waiting"] = AwaitsUser(c),
                ["background"] = HasBackgroundWork(c),
                ["unread"] = c.Unread,
            });
        }
        Post(view, new JObject { ["type"] = "quickChatHistory", ["keep"] = QuickChatRules.KeepRecent, ["items"] = items });
    }

    /// <summary>
    /// 啟動時（載入對話之前）：臨時對話只留最近 <see cref="QuickChatRules.KeepRecent"/> 則，其餘不載入、資料夾與 CLI 的逐字稿刪掉。
    /// 回不載入的對話 id（上一版關掉面板就刪、啟動時全刪；full 政策的由同步的重整看到資料夾沒了補送刪除）
    /// </summary>
    private HashSet<string> PruneQuickChatsAtLoad(IReadOnlyList<AgentConversation> metas)
    {
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var entries = metas.Where(QuickChatRules.IsEphemeral).Select(m => new QuickChatEntry(m.Id, m.UpdatedAt));
        foreach (var id in QuickChatRules.Prune(entries))
            dropped.Add(id);
        foreach (var meta in metas.Where(m => dropped.Contains(m.Id)))
        {
            DeleteFolderInBackground(meta.Id, quiet: true);
            // 建構式裡帳戶清單可能還是空的（AppController 先建中樞才載入帳戶）：找不到帳戶的留到網頁第一次就緒再找（FlushQuickChatTraces）
            if (CliTraceOf(meta) is { } trace)
                DeleteCliTraceLater(trace);
            else
                quickChatTraceBacklog.Add(meta);
        }
        return dropped;
    }

    /// <summary>啟動時刪掉的臨時對話裡，當時還找不到帳戶的（CLI 的逐字稿還沒刪）</summary>
    private readonly List<AgentConversation> quickChatTraceBacklog = [];

    /// <summary>網頁就緒時（帳戶已經載入）：補刪啟動時刪掉的臨時對話留在 CLI 那邊的逐字稿</summary>
    private void FlushQuickChatTraces()
    {
        if (quickChatTraceBacklog.Count == 0)
            return;
        foreach (var meta in quickChatTraceBacklog)
        {
            if (CliTraceOf(meta) is { } trace)
                DeleteCliTraceLater(trace);
        }
        quickChatTraceBacklog.Clear();
    }

    /// <summary>朗讀一則回覆（臨時對話的「朗讀」鈕）：念出這則的純文字；沒有語音就提示</summary>
    private void SpeakItem(IAgentView view, ConversationState? c, string? itemId)
    {
        if (c == null || itemId == null)
            return;
        var item = c.Index.Find(EnsureItems(c), itemId);
        var text = QuickChatRules.SpeechText(item?.Text);
        if (text.Length == 0)
        {
            Toast("這則沒有可以朗讀的文字", isError: false, view);
            return;
        }
        host.StopSpeaking();
        host.Speak(text, VoiceTuningSetting, null);
    }

    /// <summary>CLI 自己留的紀錄在哪裡（刪掉臨時對話、或啟動清理時刪）：Claude 是專案資料夾、Codex 是 rollout 檔的搜尋條件；其他代理沒有可以安全找到的位置</summary>
    private QuickChatTrace? CliTraceOf(AgentConversation meta)
    {
        var account = accounts.Find(meta.AccountId);
        if (account == null)
            return null;
        string configDirectory;
        try
        {
            configDirectory = AccountRules.ResolveConfigDirectory(account);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        var workingDirectory = store.GetDefaultWorkingDirectory(meta.Id);
        switch (meta.Provider)
        {
            case AgentProvider.Claude:
                return QuickChatRules.ClaudeProjectFolder(configDirectory, workingDirectory) is { } folder ? new QuickChatTrace(folder, null, null) : null;
            case AgentProvider.Codex:
                return CodexAppServerRules.IsSearchableThreadId(meta.SessionId) ? new QuickChatTrace(null, Path.Combine(configDirectory, "sessions"), meta.SessionId) : null;
            case AgentProvider.Antigravity:
            case AgentProvider.Grok:
                return null;
            default:
                throw new ArgumentOutOfRangeException(nameof(meta), meta.Provider, "未知的代理種類");
        }
    }

    /// <summary>背景刪 CLI 的紀錄：程序結束才放開檔案，等一下再刪、刪不掉重試幾次；只記錄、不提示</summary>
    private static void DeleteCliTraceLater(QuickChatTrace trace) => _ = Task.Run(async () =>
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 3 : 10));
            try
            {
                if (trace.ClaudeProjectFolder is { } folder)
                {
                    if (Directory.Exists(folder))
                        Directory.Delete(folder, recursive: true);
                }
                else if (trace.CodexSessions is { } sessions && trace.CodexThreadId is { } thread && Directory.Exists(sessions))
                {
                    var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
                    foreach (var file in Directory.EnumerateFiles(sessions, CodexAppServerRules.RolloutSearchPattern(thread), options).ToList())
                        File.Delete(file);
                }
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4)
                    Log.Warn($"刪不掉臨時對話的 CLI 紀錄：{ex.Message}");
            }
        }
    });

    private sealed record QuickChatTrace(string? ClaudeProjectFolder, string? CodexSessions, string? CodexThreadId);
}
