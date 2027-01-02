namespace Myriagent.Media;

/// <summary>
/// 對話欄的「螢幕尺寸版」（<c>MediaPurposes.View</c>、功能 <c>view1</c>；2027-01-02，docs/sync-protocol.md 14.3）：別的裝置看這台的圖片時，對話欄裡先縮圖、
/// 再換成長邊 <see cref="MaxSide"/> 的版本，點開（燈箱）、下載、複製才要原檔。量過實際的圖：平均約是原檔的六分之一，顯示出來的大小一樣清楚。
/// 一律是 PNG 或 JPEG、不超過 <see cref="MaxBytes"/>；做不出來（動態圖、WebP、太大、解不開）回 413，要的一方改要原檔。純函式
/// </summary>
internal static class MediaViewRules
{
    /// <summary>長邊的像素：對話欄的圖片最高 380～420 px，3 倍的手機與 4K 螢幕都夠</summary>
    public const int MaxSide = 1280;

    /// <summary>一張最多多少位元組（伺服器收的上限、快取與桌面的記憶體快取也照它）</summary>
    public const long MaxBytes = 1L << 20;

    /// <summary>原檔這麼小就直接給原檔，不必重新編碼</summary>
    public const long SmallOriginalBytes = 200L * 1024;

    /// <summary>縮出來的沒有小到原檔的這個百分比以下就給原檔（不超過 <see cref="MaxBytes"/> 時）</summary>
    public const int WorthwhilePercent = 80;

    /// <summary>超過這麼多像素的不在這裡解碼（一次要幾百 MB 的記憶體）</summary>
    public const long MaxPixels = 50_000_000;

    private static ReadOnlySpan<byte> Png => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> Jpeg => [0xFF, 0xD8, 0xFF];

    /// <summary>縮圖與螢幕尺寸版的內容型別，只看魔數：PNG、JPEG，其他（含空的）回 null</summary>
    public static string? ContentType(ReadOnlySpan<byte> data) => data.StartsWith(Png) ? "image/png" : data.StartsWith(Jpeg) ? "image/jpeg" : null;

    /// <summary>
    /// 開頭看得出來能不能縮：PNG（不含動態的 APNG：<c>acTL</c> 在影像資料之前）與 JPEG；其他格式一律給原檔
    /// </summary>
    public static bool CanScale(ReadOnlySpan<byte> head) => ContentType(head) switch
    {
        "image/jpeg" => true,
        "image/png" => head.IndexOf("acTL"u8) is var animated && (animated < 0 || (head.IndexOf("IDAT"u8) is var data && data >= 0 && data < animated)),
        _ => false,
    };

    /// <summary>縮出來的值不值得用：不超過上限，而且夠小</summary>
    public static bool IsWorthwhile(long scaled, long original) => scaled > 0 && scaled <= MaxBytes && scaled * 100 < original * WorthwhilePercent;
}
