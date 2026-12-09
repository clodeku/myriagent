namespace Myriagent.Core;

/// <summary>
/// 對話紀錄的尾段檔（<see cref="ItemsJsonTail"/>）什麼時候用、什麼時候併回主檔的門檻。
/// <paramref name="MinBaseBytes"/>＝主檔（items.json）到這個大小才用尾段（小的整檔重寫本來就便宜）；
/// <paramref name="MaxTailBytes"/>＝尾段內容的上限（讀的時候整個尾段在記憶體裡）
/// </summary>
internal sealed record ItemsTailOptions(long MinBaseBytes = ItemsTailRules.DefaultMinBaseBytes, long MaxTailBytes = ItemsTailRules.DefaultMaxTailBytes);

/// <summary>
/// 尾段檔的純規則。由來：很大的對話執行中每次維護都整檔重寫一次（讀一份、寫一份），
/// 變的卻只有最後幾個項目。改成主檔不動、只把「主檔前幾項之後」的內容寫成尾段檔；尾段寫多了再整檔寫一次併回去
/// </summary>
internal static class ItemsTailRules
{
    public const long DefaultMinBaseBytes = 4L * 1024 * 1024;

    public const long DefaultMaxTailBytes = 32L * 1024 * 1024;

    /// <summary>讀的時候尾段檔超過這個大小就不認（不該發生：寫的時候以 <see cref="ItemsTailOptions.MaxTailBytes"/> 為上限）</summary>
    public const long MaxReadableTailBytes = 128L * 1024 * 1024;

    /// <summary>
    /// 這一次寫尾段（true）還是整檔寫（false）。<paramref name="estimate"/>＝這次尾段至少多大（主檔裡被取代的那一段、上一份尾段，取大的）。
    /// 整檔寫的條件：主檔還小；尾段會超過上限；上次整檔寫入之後寫過的尾段加上這一次已經超過主檔的大小——
    /// 這樣每寫一份主檔的量才整檔寫一次，總寫入量不超過「只寫變動」的兩倍左右，不必知道對話長多快
    /// （每次存檔長 g、主檔 B 時，約每 √(2B/g) 次存檔併一次，剛好是總寫入量最小的地方）
    /// </summary>
    public static bool UseTail(ItemsTailOptions? options, long baseLength, long tailWrittenBytes, long estimate)
    {
        if (options is null || baseLength < options.MinBaseBytes || estimate < 0)
            return false;
        if (estimate > options.MaxTailBytes)
            return false;
        return tailWrittenBytes + estimate <= baseLength;
    }

    /// <summary>
    /// 快取的鍵（搜尋索引、媒體索引）：沒有尾段檔時就是主檔的大小與修改時間（和以前一樣，存在磁碟上的搜尋索引不必重建）；
    /// 有尾段檔時把它的大小與修改時間算進去
    /// </summary>
    public static (long Length, long Ticks) Stamp(long mainLength, long mainTicks, long? tailLength, long tailTicks)
        => tailLength is not { } tail ? (mainLength, mainTicks) : (mainLength + tail, unchecked((mainTicks * 31) + tailTicks));
}
