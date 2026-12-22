using MyriagentHub.Realtime;

namespace MyriagentHub.Sync;

/// <summary>清單讀過的一列：<see cref="Row"/> 還沒對照帳戶（帳戶照讀取當下的 <c>account_links</c>，D11）；不列在清單的對話 <see cref="Row"/> 是 null</summary>
/// <param name="LocalAccountId">meta 的 <c>localAccountId</c></param>
internal sealed record ConversationListEntry(ConversationListRow? Row, string? LocalAccountId)
{
    public static ConversationListEntry Hidden { get; } = new(null, null);
}

/// <summary>
/// 對話清單的增量讀取（瀏覽器閘道用；只在閘道迴圈、不加鎖）：讀過的列留著，之後只重讀有變更的對話，結果和整份重讀（<see cref="ConversationReader.List"/>）相同。
/// <para>
/// 2026-12-22 實機：每個對話的 <c>meta_json</c> 約 50 KB（模型與指令的清單），以前任何一個對話有變更就把整張清單重讀一遍——一次約 22 MB、
/// 100 ms 的 CPU，忙的時候每秒好幾次，伺服器開了 45 小時讀了 1.5 TB，這段時間閘道的迴圈也做不了別的（回網頁的 open、推即時更新）
/// </para>
/// </summary>
internal sealed class ConversationListCache(ConversationReader reader, int limit = ConversationViewRules.MaxListItems)
{
    /// <summary>一次變更的對話超過這麼多就整份重讀（一個一個查不比較便宜）</summary>
    public const int MaxChanged = 128;

    private readonly Dictionary<string, ConversationListEntry> entries = new(StringComparer.Ordinal);
    private bool loaded;

    /// <summary>整份重讀了幾次（測試用）</summary>
    internal int FullReads { get; private set; }

    /// <summary>
    /// 讀清單：<paramref name="changed"/> 是上次讀之後有變更的對話，null＝整份重讀。清單滿了（<paramref name="limit"/> 筆）一律整份重讀：
    /// 拿掉一筆之後遞補的那一筆不在讀過的裡面
    /// </summary>
    public ConversationListRead Read(IReadOnlyCollection<string>? changed)
    {
        if (loaded && changed is not null && changed.Count <= MaxChanged && entries.Count < limit)
        {
            var read = reader.ReadList(entries, changed, limit);
            if (entries.Count <= limit)
                return read;
        }
        loaded = false;
        var full = reader.ReadList(entries, null, limit);
        loaded = true;
        FullReads++;
        return full;
    }
}
