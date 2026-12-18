using Newtonsoft.Json.Linq;

namespace Myriagent.Sync;

/// <summary>
/// 資料流的規則（電腦狀態面板的資料流特效，2026-12-18；docs/sync-protocol.md 14.8 的「資料流」）：伺服器把連線上量到的位元組數換成每秒的量
/// （<see cref="Build"/>）、裝置收 <see cref="StatsUpdate"/> 時檢查（<see cref="Check"/>）、桌面的中樞與伺服器的瀏覽器閘道組給網頁的那一份（<see cref="WebView"/>）。
/// 給人看的即時資料：不寫任何持久事件、可丟；數字是伺服器在連線上量的實際位元組，不是各電腦網卡的合計（那是 <see cref="DeviceStats.NetRx"/>）
/// </summary>
internal static class DeviceFlowRules
{
    /// <summary>媒體與檔案的轉送（瀏覽器版與其他電腦看圖、影片、下載檔案、檔案傳輸）</summary>
    public const string KindMedia = "media";

    /// <summary>遠端桌面的畫面與輸入</summary>
    public const string KindDesk = "desk";

    /// <summary>遠端執行指令的輸出</summary>
    public const string KindExec = "exec";

    /// <summary>伺服器會送的種類（網頁遇到不認得的當成一般的轉送，之後新增種類不必等網頁）</summary>
    public static IReadOnlySet<string> Kinds { get; } = new HashSet<string>(StringComparer.Ordinal) { KindMedia, KindDesk, KindExec };

    public const int MaxKindLength = 16;

    /// <summary>電腦之間的轉送最多列幾筆（量大的優先）</summary>
    public const int MaxPeers = 64;

    /// <summary>伺服器多久算一次（有人在看時；沒人看不算）</summary>
    public const long SampleIntervalMs = 1_000;

    /// <summary>
    /// 每秒不到這麼多位元組的不列：連線的心跳與零星的小訊息（面板自己的狀態回報另外整筆扣掉，<see cref="FrameOverheadBytes"/>）。
    /// 要不要畫出來由網頁決定（monitorrules.js 的 FLOW_MIN_RATE，比這個高）
    /// </summary>
    public const long MinRate = 500;

    /// <summary>兩次計算隔超過這麼久（沒人看的期間不算）：這一次只歸零、不當成流量（不然一看就是一大筆）</summary>
    public const long MaxSampleGapMs = 5_000;

    /// <summary>一則 SignalR 訊息在線上比 JSON 多出的位元組（WebSocket 框、TLS 紀錄的估計值；扣掉面板自己的狀態回報時用）</summary>
    public const int FrameOverheadBytes = 40;

    /// <summary>
    /// 累計的位元組 → 這一刻的資料流。<paramref name="linkBytes"/> 是每台電腦這段時間和伺服器之間的位元組（電腦 → 伺服器、伺服器 → 電腦；
    /// 扣過頭變成負的當 0），<paramref name="peerBytes"/> 是經伺服器轉送的（來源、目的、種類、位元組）。只留 <paramref name="online"/> 的電腦、
    /// 每秒 <see cref="MinRate"/> 以上的；都沒有回 null。輸出依 deviceId 排序（同一份輸入的結果一樣）
    /// </summary>
    public static FlowStats? Build(
        IEnumerable<KeyValuePair<string, (long Up, long Down)>> linkBytes,
        IEnumerable<(string From, string To, string Kind, long Bytes)> peerBytes,
        double elapsedMs,
        Func<string, bool> online)
    {
        ArgumentNullException.ThrowIfNull(linkBytes);
        ArgumentNullException.ThrowIfNull(peerBytes);
        ArgumentNullException.ThrowIfNull(online);
        if (!(elapsedMs > 0))
            return null;

        var links = new List<LinkFlow>();
        foreach (var (deviceId, bytes) in linkBytes)
        {
            if (!SyncIds.IsDeviceId(deviceId) || !online(deviceId))
                continue;
            var up = DeviceStatsRules.Rate(0, Math.Max(0, bytes.Up), elapsedMs);
            var down = DeviceStatsRules.Rate(0, Math.Max(0, bytes.Down), elapsedMs);
            if (up < MinRate && down < MinRate)
                continue;
            links.Add(new LinkFlow(deviceId, up < MinRate ? 0 : up, down < MinRate ? 0 : down));
        }
        links.Sort(static (a, b) => string.CompareOrdinal(a.DeviceId, b.DeviceId));
        if (links.Count > DeviceStatsRules.MaxDevices)
            links.RemoveRange(DeviceStatsRules.MaxDevices, links.Count - DeviceStatsRules.MaxDevices);

        var peers = peerBytes
            .Where(p => SyncIds.IsDeviceId(p.From) && SyncIds.IsDeviceId(p.To) && !string.Equals(p.From, p.To, StringComparison.Ordinal)
                        && online(p.From) && online(p.To) && IsKind(p.Kind))
            .GroupBy(p => (p.From, p.To, p.Kind))
            .Select(g => new PeerFlow(g.Key.From, g.Key.To, DeviceStatsRules.Rate(0, Math.Max(0, g.Sum(p => Math.Max(0, p.Bytes))), elapsedMs), g.Key.Kind))
            .Where(p => p.Rate >= MinRate)
            .OrderByDescending(p => p.Rate)
            .ThenBy(p => p.From, StringComparer.Ordinal).ThenBy(p => p.To, StringComparer.Ordinal).ThenBy(p => p.Kind, StringComparer.Ordinal)
            .Take(MaxPeers)
            .ToList();

        return links.Count == 0 && peers.Count == 0 ? null : new FlowStats(links, peers);
    }

    /// <summary>種類的格式（短的小寫英數字；認不認得不在這裡管）</summary>
    public static bool IsKind(string? kind) =>
        kind is { Length: > 0 and <= MaxKindLength } && kind.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9'));

    /// <summary>
    /// 裝置收到的 <see cref="StatsUpdate.Flows"/>：null＝合格（沒有這一欄也合格），否則是說明——不合格時裝置只丟掉資料流、其餘照收
    /// </summary>
    public static string? Check(FlowStats? flows)
    {
        if (flows is null)
            return null;
        if (flows.Links is not { } links || links.Count > DeviceStatsRules.MaxDevices)
            return "flows.links 不正確";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            if (link is null || !SyncIds.IsDeviceId(link.DeviceId) || !seen.Add(link.DeviceId))
                return "flows.links 的 deviceId 不正確或重複";
            if (link.Up is < 0 or > DeviceStatsRules.MaxRate || link.Down is < 0 or > DeviceStatsRules.MaxRate)
                return "flows.links 的速率不正確";
        }
        if (flows.Peers is not { } peers || peers.Count > MaxPeers)
            return "flows.peers 不正確";
        foreach (var peer in peers)
        {
            if (peer is null || !SyncIds.IsDeviceId(peer.From) || !SyncIds.IsDeviceId(peer.To) || string.Equals(peer.From, peer.To, StringComparison.Ordinal))
                return "flows.peers 的電腦不正確";
            if (peer.Rate is < 0 or > DeviceStatsRules.MaxRate || !IsKind(peer.Kind))
                return "flows.peers 的速率或種類不正確";
        }
        return null;
    }

    /// <summary>
    /// 網頁的 FlowsView（web-protocol 的 <c>deviceStats.flows</c>；桌面的中樞與伺服器的瀏覽器閘道共用）：沒有是 JSON null
    /// </summary>
    public static JToken WebView(FlowStats? flows)
    {
        if (flows is null || (flows.Links.Count == 0 && flows.Peers.Count == 0))
            return JValue.CreateNull();
        return new JObject
        {
            ["links"] = new JArray(flows.Links.Select(l => new JObject { ["id"] = l.DeviceId, ["up"] = l.Up, ["down"] = l.Down })),
            ["peers"] = new JArray(flows.Peers.Select(p => new JObject { ["from"] = p.From, ["to"] = p.To, ["rate"] = p.Rate, ["kind"] = p.Kind })),
        };
    }
}
