namespace Myriagent.Sync;

/// <summary>
/// 裝置 → 伺服器（Invoke，read1）：使用者在這台看過這個對話了。<paramref name="AgeMs"/>＝從看過到現在多久（毫秒；斷線時留著、重新連上才送的就不是 0）
/// </summary>
internal sealed record ConversationReadPublish(string ConversationId, long AgeMs);

/// <summary>一個對話在別處被看過：<paramref name="AgeMs"/> 是「多久以前」——送的是經過的時間，不是時刻，兩台的時鐘不必一樣</summary>
internal sealed record ConversationReadView(string ConversationId, long AgeMs);

/// <summary>伺服器 → 裝置（Send，read1）：其他電腦或瀏覽器版看過的對話（連線證明完成後第一則是最近看過的全部，之後逐則）</summary>
internal sealed record ConversationReadUpdate(IReadOnlyList<ConversationReadView> Reads);

/// <summary>
/// 已讀的同步（docs/sync-protocol.md 14.23，read1；2026-12-15 使用者回報：在其他電腦看過的對話，這台還一直閃著未讀）。
/// 給人看的、可丟：伺服器只在記憶體記每個對話最後一次被看過的時間，不寫事件。收到的一方停下那個對話的閃爍、清掉未讀，
/// 但只清「看過之前」的提醒（<see cref="Covers"/>）：看過之後才完成、才提問的照樣提醒
/// </summary>
internal static class ConversationReadRules
{
    /// <summary>伺服器最多記幾個對話、一則 ConversationReadUpdate 最多幾個</summary>
    public const int MaxReads = 500;

    /// <summary>超過這麼久的不記、不送</summary>
    public const long MaxAgeMs = 24 * 60 * 60 * 1000;

    /// <summary>
    /// 提醒比「看過」晚這麼多以內也算看過了：事件從那台到伺服器、到這裡要一點時間，使用者看著它完成、馬上點了一下時，
    /// 「看過」可能比提醒早到
    /// </summary>
    public const long SlackMs = 3_000;

    /// <summary>桌面看過之後等這麼久才送（同一個對話的完成、提問事件先上伺服器，免得「看過」先到、未讀後標）</summary>
    public static readonly TimeSpan SendDelay = TimeSpan.FromMilliseconds(1_500);

    /// <summary>伺服器在連線證明完成之後等多久才送第一份（同 draft1：ProveResponse 還沒到裝置）</summary>
    public static readonly TimeSpan FirstSendDelay = TimeSpan.FromSeconds(2);

    /// <summary><paramref name="attentionAgeMs"/> 以前的提醒，被 <paramref name="readAgeMs"/> 以前的「看過」蓋過嗎</summary>
    public static bool Covers(long readAgeMs, long attentionAgeMs) => readAgeMs <= attentionAgeMs + SlackMs;

    /// <summary>對話 id 是線上格式、時間不是負的；合格回 null（太舊的不算錯，收到的一方略過）</summary>
    public static string? Check(string? conversationId, long ageMs)
    {
        if (!ConversationIds.IsWireId(conversationId))
            return "conversationId";
        return ageMs < 0 ? "ageMs" : null;
    }

    public static string? CheckPublish(ConversationReadPublish? publish)
        => publish is null ? "null" : Check(publish.ConversationId, publish.AgeMs);

    public static string? CheckUpdate(ConversationReadUpdate? update)
    {
        if (update?.Reads is null)
            return "reads";
        if (update.Reads.Count > MaxReads)
            return "reads.count";
        foreach (var r in update.Reads)
        {
            if (r is null)
                return "read";
            if (Check(r.ConversationId, r.AgeMs) is { } problem)
                return problem;
        }
        return null;
    }
}
