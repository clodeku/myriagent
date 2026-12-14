using System.Globalization;
using Myriagent.Security;
using Myriagent.Sync;
using MyriagentHub.Data;
using Newtonsoft.Json;

namespace MyriagentHub.Sync;

/// <summary>
/// 撤銷的 sync.db 那一半（hub.db 已標撤銷的裝置）：還沒發布過 device.revoked 的，照 <see cref="Catalog.RevokeDevice"/> 解除它的帳戶連結、
/// 發布 device.revoked 與受影響帳戶的 account.upsert；已經發布過的什麼都不做（冪等）。撤銷本身（PairingService.RevokeAsync）、
/// 重送撤銷（回 409 之前）與啟動時的補做都走這裡：撤銷在 hub.db 提交之後沒做完（sync.db 寫入失敗、寫入者已停止、程序結束）時由後兩者補上，
/// 而且不會發第二筆。在 <see cref="SyncWriter"/> 的交易裡執行（單一寫入者：查與做之間不會有別的寫入）。
/// 獨立成一個檔、不改 <see cref="Catalog"/>（計畫 5.2：Catalog.cs 刻意不動，減少與 WP3.3 的共用面）
/// </summary>
/// <remarks>
/// 每次啟動都要走這裡，所以不能把整條 catalog 流讀一遍（那條流會一直長，資料多、快取是冷的時候要一分鐘以上，更新的健康檢查會等不到）：
/// 確認發布過的裝置在 <c>server_meta</c> 記一筆
/// （<see cref="MarkerPrefix"/>，和事件在同一個資料庫、同一個交易，備份還原時一起回去），之後只查那一筆；還沒有記號的從撤銷的時間往後找，
/// 通常當下就發布了、讀幾列就找到。
/// </remarks>
internal static class RevocationCompletion
{
    private const int MaxPayloadBytes = 64 * 1024;

    /// <summary><c>server_meta</c> 的鍵：這台裝置的 device.revoked 已經發布過（後面接裝置 id）</summary>
    internal const string MarkerPrefix = "device_revoked:";

    /// <summary>從撤銷的時間往前多找這麼久（伺服器的時鐘往回調過時；真的找漏了只是多發一筆 device.revoked，收到的一方照樣當成已撤銷）</summary>
    private const long SearchMarginMs = 60 * 60 * 1000;

    /// <summary>補做 <paramref name="devices"/> 裡已撤銷、sync.db 還沒有 device.revoked 的；回傳這次做了的裝置</summary>
    public static IReadOnlyList<string> Complete(SyncWriteContext context, Catalog catalog, IEnumerable<DeviceInfo> devices)
    {
        var completed = new List<string>();
        foreach (var device in devices.Where(d => d.Revoked))
        {
            var marker = MarkerPrefix + device.Id;
            if (context.Scalar("SELECT 1 FROM server_meta WHERE key = $k", ("$k", marker)) is not null)
                continue;
            if (!Published(context, device.Id, device.RevokedAt!.Value))
            {
                // 原因缺了（舊資料）當成疑似遭入侵：之後送出的內容不可信是比較保守的一邊
                catalog.RevokeDevice(context, device.Id, device.RevokedAt!.Value, device.RevokedReason ?? DeviceRegistryRules.RevokedCompromised);
                completed.Add(device.Id);
            }
            SyncSchema.SetMeta(context.Connection, context.Transaction, marker, "1");
        }
        return completed;
    }

    /// <summary>這台裝置的 device.revoked 發布過了沒有（伺服器寫的、在 catalog 流；走 ix_events_stream，從撤銷的時間往後找、找到就停）</summary>
    private static bool Published(SyncWriteContext context, string deviceId, long revokedAt)
    {
        using var cmd = context.Command("SELECT enc, payload FROM events WHERE stream = $stream AND seq >= $from AND kind = $kind AND author = $author ORDER BY seq",
            ("$stream", SyncStreams.Catalog), ("$from", FirstSeqAt(context, revokedAt - SearchMarginMs)), ("$kind", SyncEventKinds.DeviceRevoked), ("$author", SyncEventStore.ServerAuthor));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (PayloadRules.TryDecode(reader.GetString(0), reader.GetString(1), MaxPayloadBytes, out var json) && DeviceIdOf(json) == deviceId)
                return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="createdAt"/> 之後的第一筆事件大約在哪個 seq（二分：seq 是主鍵、<c>created_at</c> 是伺服器寫入的時間，跟著 seq 遞增；
    /// 中間有刪掉的也可以）。只讀幾十列
    /// </summary>
    internal static long FirstSeqAt(SyncWriteContext context, long createdAt)
    {
        var low = 0L;
        var high = Convert.ToInt64(context.Scalar("SELECT IFNULL(MAX(seq), 0) FROM events"), CultureInfo.InvariantCulture) + 1;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            using var cmd = context.Command("SELECT seq, created_at FROM events WHERE seq >= $seq ORDER BY seq LIMIT 1", ("$seq", middle));
            using var reader = cmd.ExecuteReader();
            if (reader.Read() && reader.GetInt64(1) < createdAt)
                low = reader.GetInt64(0) + 1;
            else
                high = middle;
        }
        return low;
    }

    private static string? DeviceIdOf(string json)
    {
        try
        {
            return SyncJson.Deserialize<DeviceRevokedPayload>(json)?.DeviceId;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
