using System.IO.Compression;
using System.Text;
using Myriagent.Sync;

namespace MyriagentHub.Realtime;

/// <summary>
/// 電腦狀態面板自己的一則訊息（<c>StatsPublish</c>、<c>StatsUpdate</c>）在線上大約多少位元組：資料流要把它扣掉（<see cref="LinkTraffic.Discount"/>），
/// 扣太多會蓋掉真的傳輸、扣太少面板開著就一直有流量。連線有壓縮時照同一種壓縮（每則各自 deflate）量
/// </summary>
internal static class StatsWireSize
{
    /// <summary>SignalR 訊息外面那一層 JSON（type、target、invocationId、arguments）大約多少位元組</summary>
    public const int EnvelopeBytes = 56;

    /// <summary>估計的算法（測試也用它：連線上真的傳了這麼多時，扣完剛好是 0）；序列化不了照丟，由呼叫端決定</summary>
    public static int Estimate(object message, bool compressed)
    {
        ArgumentNullException.ThrowIfNull(message);
        var json = Encoding.UTF8.GetBytes(SyncJson.Serialize(message));
        // 外層也在壓縮的範圍裡，但它的字在內容裡多半沒出現過，省不了多少
        return (compressed ? Deflated(json) : json.Length) + EnvelopeBytes + DeviceFlowRules.FrameOverheadBytes;
    }

    private static int Deflated(byte[] json)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(json);
        return (int)output.Length;
    }
}
