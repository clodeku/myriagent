using Myriagent.Agents;
using Myriagent.Core;
using Newtonsoft.Json.Linq;

namespace Myriagent.Hub;

/// <summary>
/// 只有一個模型的額度用完（ModelLimitRules；2026-12-22 使用者要求）：留在同一個帳戶改用別的模型接著做。
/// 設定 modelLimitStay 開著就自動改；沒開（或沒有別的帳戶能接手）時輸入框上方有「改用 Opus 5.6 繼續」（web-protocol 的 Header.modelLimit、
/// 指令 modelLimitSwitch）。這個狀態只在記憶體：app 重開就沒有按鈕，對話裡的提示寫了怎麼自己換
/// </summary>
internal sealed partial class AgentHub
{
    private sealed partial class ConversationState
    {
        /// <summary>這個對話因為單一模型的額度用完停下、還可以在同一個帳戶改用別的模型；開始別的一輪、換帳戶、自己換了模型就清掉</summary>
        public ModelLimitOffer? ModelLimit;
    }

    /// <param name="Limited">用完的模型（CLI 說的名稱，例：Fable）</param>
    /// <param name="Fallback">可以改用的模型</param>
    /// <param name="ResetsAt">用完的那個什麼時候重置</param>
    private sealed record ModelLimitOffer(string Limited, AgentModelOption Fallback, DateTimeOffset? ResetsAt);

    /// <summary>各帳戶哪些模型的額度用完、到什麼時候（只在記憶體；整個帳戶用完的是 exhaustedAccounts）</summary>
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> exhaustedModels = new(StringComparer.Ordinal);

    /// <summary>用這個模型時哪些帳戶用完了：整個帳戶用完的，加上那個模型的額度用完的（用別的模型時照樣可以接手）</summary>
    private IReadOnlyDictionary<string, DateTimeOffset> ExhaustedFor(string? model)
    {
        if (exhaustedModels.Count == 0)
            return exhaustedAccounts;
        var merged = new Dictionary<string, DateTimeOffset>(exhaustedAccounts, StringComparer.Ordinal);
        foreach (var (accountId, limits) in exhaustedModels)
        {
            foreach (var (limited, until) in limits)
            {
                if (ModelLimitRules.Covers(limited, model) && !(merged.TryGetValue(accountId, out var known) && known >= until))
                    merged[accountId] = until;
            }
        }
        return merged;
    }

    private void RememberExhaustedModel(string accountId, string limited, DateTimeOffset until)
    {
        if (!exhaustedModels.TryGetValue(accountId, out var limits))
            exhaustedModels[accountId] = limits = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        limits[limited] = until;
    }

    /// <summary>額度用完的是單一模型：同一個帳戶可以改用哪個模型；不是單一模型的、沒有能用的回 null</summary>
    private ModelLimitOffer? ModelLimitOfferOf(ConversationState c, AgentQuotaExhaustedEvent quota)
        => quota.Model is { } limited
           && ModelLimitRules.Fallback(ModelOptions(c), limited, accounts.GetUsage(c.Meta.AccountId)?.Windows, AccountSwitchClock()) is { } fallback
            ? new ModelLimitOffer(limited, fallback, quota.ResetsAt)
            : null;

    private void ForgetModelLimit(ConversationState c)
    {
        if (c.ModelLimit == null)
            return;
        c.ModelLimit = null;
        MarkHeaderDirty(c);
    }

    /// <summary>「改用 Opus 5.6 繼續」（modelLimitSwitch）：已經開始別的一輪、換過帳戶的不做</summary>
    private void SwitchLimitedModel(ConversationState? c)
    {
        if (c?.ModelLimit is not { } offer || c.Running)
            return;
        // 程序正在換版、CLI 正在更新：隱藏送出排不進佇列（DeferSendDuringRestart 只提示），按鈕留著、等好了再按
        if (IsRestartInFlight(c) || IsCliUpdateBlocking(c.Meta.Provider))
        {
            Toast($"{UpdatingSubject(c.Meta.Provider)}，請稍候再按「改用 {offer.Fallback.Label} 繼續」");
            return;
        }
        _ = ContinueOnOtherModelAsync(c, offer);
    }

    /// <summary>
    /// 在同一個帳戶換成別的模型、隱藏送出接續訊息：活著的程序直接改用（背景工作不受影響），改不了的由送出時重開。
    /// 模型不記成帳戶上次選的（新對話照舊用原本的）
    /// </summary>
    private async Task ContinueOnOtherModelAsync(ConversationState c, ModelLimitOffer offer)
    {
        // 閒置時紀錄可能已經從記憶體放掉（AgentHub.ItemsUnload.cs）：先讀回來，接續訊息才列得出最近做過的事
        var steps = AccountSwitchRules.RecentSteps(EnsureItems(c, notifyUnreadable: false));
        Log.Info($"對話 {c.Meta.Id} 的 {offer.Limited} 額度用完：在同一個帳戶改用 {offer.Fallback.Value} 繼續");
        ForgetModelLimit(c);
        ForgetModelSwitch(c);
        c.Meta.Model = offer.Fallback.Value;
        c.Meta.Effort = ConversationDefaultsRules.EffortAfterModelChange(ProviderDefaults(c.Meta.Provider), c.Meta.Effort, c.Meta.Model, ModelOptions(c));
        SaveConversation(c, saveItems: false);
        MarkHeaderDirty(c);
        if (c.Session is { } session)
        {
            try
            {
                await session.SetModelAsync(c.Meta.Model, c.Meta.Effort);
            }
            catch (Exception ex)
            {
                Log.Warn($"額度用完改用 {offer.Fallback.Value} 失敗，送出時重開程序：{ex.Message}");
            }
        }
        // 等的時候使用者自己送出了、換了帳戶或模型、刪掉了對話：不再接著送
        if (disposed || !IsLive(c) || c.Running || c.Meta.Model != offer.Fallback.Value)
            return;
        // 等的時候開始換版了（關掉閒置的程序）：接續訊息送不出去，留下「改用…繼續」的按鈕，不能就這樣停著
        if (IsRestartInFlight(c))
        {
            c.ModelLimit = offer;
            MarkHeaderDirty(c);
            return;
        }
        var notice = ModelLimitRules.BuildSwitchedNotice(accounts.Find(c.Meta.AccountId)?.Label, offer.Limited, offer.ResetsAt, offer.Fallback.Label, AccountSwitchClock());
        await SendCoreAsync(c, ModelLimitRules.BuildContinuation(offer.Limited, steps), new List<AgentAttachment>(),
            hiddenNotice: notice, hiddenNoticeKind: AgentNoticeKind.AccountSwitch, rememberLocal: false, returnHome: false);
    }

    /// <summary>標頭的 modelLimit：{model, to, resetsAt}；沒有是 null</summary>
    private static JObject? RenderModelLimit(ConversationState c)
        => c.ModelLimit is { } offer && !c.IsReplica && !c.Running
            ? new JObject { ["model"] = offer.Limited, ["to"] = offer.Fallback.Label, ["resetsAt"] = offer.ResetsAt?.ToUnixTimeMilliseconds() }
            : null;
}
