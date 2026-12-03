using MyriagentHub.Hosting;
using Microsoft.Extensions.Options;

namespace MyriagentHub.Media;

/// <summary>
/// ops/status（與 <c>/readyz</c>）的 <c>blobs</c> 區塊（WP4.7 計畫 D42）：全部取自記憶體（status 本身不查資料庫），<c>freeBytes</c> 是 blob 所在磁碟區的可用空間。
/// 告警 <c>blob_refuse</c>（blob 所在磁碟區的可用空間低於下限）由 <see cref="Level"/> 交給 <c>HealthRules</c>。
/// 2026-12-03 拿掉配額：<c>quotaBytes</c> 與告警 <c>blob_quota</c>、<c>level</c> 的 <c>warn</c> 不再出現
/// </summary>
internal sealed class MediaOpsStatus(BlobStore blobs, ThumbCache thumbs, UploadRegistry uploads, MediaRelay relay, HubPaths paths, IDiskSpaceProbe disk)
{
    /// <summary>目前的等級（blob 所在磁碟區的可用空間夠不夠）</summary>
    public BlobQuotaLevel Level() => blobs.Level();

    public object Status() => Block(blobs.Count, blobs.UsedBytes, disk.FreeBytes(paths.BlobsDir), Level(), thumbs.Bytes, uploads.PendingBytes, relay.Active, relay.Timeouts);

    /// <summary>區塊的形狀（純函式，測試鎖住欄位名稱）</summary>
    internal static object Block(long count, long bytes, long freeBytes, BlobQuotaLevel level, long thumbCacheBytes, long uploadsPending, int relaysActive,
        long relayTimeouts) => new
    {
        count,
        bytes,
        freeBytes,
        level = LevelName(level),
        thumbCacheBytes,
        uploadsPending,
        relaysActive,
        relayTimeouts,
    };

    /// <summary><c>level</c> 的值：<c>ok</c>／<c>refuse</c></summary>
    public static string LevelName(BlobQuotaLevel level) => level switch
    {
        BlobQuotaLevel.Ok => "ok",
        BlobQuotaLevel.Refuse => "refuse",
        _ => throw new ArgumentOutOfRangeException(nameof(level), level, "不認得的等級"),
    };
}
