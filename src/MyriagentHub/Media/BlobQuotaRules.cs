namespace MyriagentHub.Media;

/// <summary>blob 存放區的等級（ops/status 的 <c>blobs.level</c>）</summary>
internal enum BlobQuotaLevel
{
    Ok,

    /// <summary>blob 所在磁碟區的可用空間低於下限（或量不到）：新的 blob 一律 507（<c>blob_refuse</c>）</summary>
    Refuse,
}

/// <summary>
/// blob 的磁碟下限（設計 3.4:633、WP4.7 計畫 D17）。純函式；可用空間是負的（量不到）一律當成不足：
/// 寧可拒收新的 blob（ops/status 看得到），也不要在不知道剩多少空間時寫磁碟。
/// 2026-12-03 擁有者決定不設配額：以前另有 blob 總量（200 GB、80% 告警、95% 拒收），已拿掉
/// </summary>
internal static class BlobQuotaRules
{
    /// <summary>目前的等級：可用空間 &lt; 下限（或量不到）是 Refuse</summary>
    public static BlobQuotaLevel Level(long freeBytes, long minFreeBytes)
        => freeBytes < 0 || freeBytes < minFreeBytes ? BlobQuotaLevel.Refuse : BlobQuotaLevel.Ok;

    /// <summary>收得下 <paramref name="incoming"/> 個位元組：存了之後可用空間不低於下限。量不到可用空間時不收</summary>
    public static bool Admits(long incoming, long freeBytes, long minFreeBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(incoming);
        return freeBytes >= 0 && (Int128)freeBytes - incoming >= minFreeBytes;
    }
}
