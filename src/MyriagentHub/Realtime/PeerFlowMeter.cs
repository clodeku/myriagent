using Newtonsoft.Json.Linq;

namespace MyriagentHub.Realtime;

/// <summary>
/// 經伺服器轉送、從一台電腦到另一台的傳輸量（電腦狀態面板的資料流，2026-12-18；sync-protocol 14.8 的「資料流」）：各轉送元件
/// （媒體與檔案 <c>MediaResponder</c>、遠端桌面 <c>DeskRelays</c>、遠端指令 <c>ExecRelays</c>）每轉一段就 <see cref="Add"/>，
/// 轉送迴圈每秒 <see cref="Take"/> 一次換成每秒的量。只記兩端都是電腦的（看的一方是瀏覽器的不記——那一段只看得到電腦和伺服器之間的量）。
/// 只在記憶體、可丟；一把鎖
/// </summary>
internal sealed class PeerFlowMeter
{
    /// <summary>最多同時記幾組（來源、目的、種類）：超過的不記（防呆；正常只有幾組）</summary>
    public const int MaxKeys = 256;

    private readonly object gate = new();
    private readonly Dictionary<(string From, string To, string Kind), long> bytes = new();

    /// <summary>從 <paramref name="from"/> 轉了 <paramref name="count"/> 個位元組給 <paramref name="to"/>（任何一邊不是電腦〔null、空的〕或同一台就不記）</summary>
    public void Add(string? from, string? to, string kind, long count)
    {
        if (count <= 0 || string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || string.Equals(from, to, StringComparison.Ordinal))
            return;
        var key = (from, to, kind);
        lock (gate)
        {
            if (bytes.TryGetValue(key, out var sum))
                bytes[key] = sum + count;
            else if (bytes.Count < MaxKeys)
                bytes[key] = count;
        }
    }

    /// <summary>上一次取用之後各組轉了多少位元組（取完歸零）</summary>
    public List<(string From, string To, string Kind, long Bytes)> Take()
    {
        lock (gate)
        {
            if (bytes.Count == 0)
                return [];
            var result = bytes.Select(p => (p.Key.From, p.Key.To, p.Key.Kind, p.Value)).ToList();
            bytes.Clear();
            return result;
        }
    }

    /// <summary>
    /// 一則 JSON 內容大約多少位元組（遠端桌面的封包：畫面是 base64 的長字串）：字串的長度加上每個值的一點結構。只走訪、不序列化
    /// </summary>
    public static long EstimateBytes(JToken? token)
    {
        switch (token)
        {
            case null:
                return 0;
            case JValue value:
                return value.Type == JTokenType.String ? ((string?)value.Value)?.Length + 2 ?? 4 : 8;
            case JProperty property:
                return property.Name.Length + 3 + EstimateBytes(property.Value);
            case JContainer container:
                long sum = 2;
                foreach (var child in container.Children())
                    sum += EstimateBytes(child) + 1;
                return sum;
            default:
                return 8;
        }
    }
}
