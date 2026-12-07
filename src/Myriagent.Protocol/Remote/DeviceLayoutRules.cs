using Newtonsoft.Json.Linq;

namespace Myriagent.Remote;

/// <summary>
/// 電腦狀態面板的電腦選單：把那台的對話框排版（每個視窗的窗格、分頁、作用中的分頁、側欄、檢視）同步到這台（2026-12-07 使用者要求：
/// 每一台電腦都用得到習慣的對話框視窗排列與開啟狀態；遠端指令 <c>deviceLayout</c>，那台要「可以操作」，功能 <c>lay1</c>，sync-protocol 14.22）。
/// 版面的形狀是網頁的 Layout（workspace.js 的 layoutPayload）：這裡只留同步要用的鍵（白名單），分頁 id 經呼叫端給的對應換掉（那台是
/// 本機 id→線上 id，這台是線上 id→本機 id，對不上的丟掉）。桌面與伺服器共用。純函式
/// </summary>
internal static class DeviceLayoutRules
{
    /// <summary>結果的種類（只回發起的視窗或連線）</summary>
    public const string StateType = "deviceLayoutState";

    /// <summary>視窗的上限（主視窗＋另外開的視窗）</summary>
    public const int MaxWindows = 8;

    /// <summary>每個視窗的窗格上限（同網頁的 MAX_PANES）</summary>
    public const int MaxPanes = 12;

    /// <summary>每個窗格的分頁上限</summary>
    public const int MaxTabsPerPane = 300;

    /// <summary>全部視窗的分頁合計上限（超過的丟掉，從後面的視窗、窗格開始）</summary>
    public const int MaxTabs = 1000;

    /// <summary>錯誤說明的上限</summary>
    public const int MaxErrorLength = 300;

    /// <summary>窗格 id 的長度上限（網頁的是 p1、p2…）</summary>
    public const int MaxPaneIdLength = 32;

    /// <summary>檢視（layout.view）：網頁認得的三種</summary>
    public static IReadOnlyList<string> Views { get; } = ["chat", "dashboard", "schedules"];

    /// <summary>電腦狀態面板（layout.monitor）：使用者選過才有</summary>
    public static IReadOnlyList<string> MonitorPrefs { get; } = ["open", "closed"];

    /// <summary>
    /// 同步會換掉的鍵：其他鍵（側欄歷史的電腦篩選 historyScope／historyDevice——「本機」在兩台是不同的電腦——與之後新增的）
    /// 留著這台原本的（<see cref="Merge"/>）
    /// </summary>
    public static IReadOnlyList<string> SyncedKeys { get; } = ["panes", "focusedPane", "sidebarCollapsed", "view", "monitor"];

    /// <summary>
    /// 只留同步要用的鍵（<see cref="SyncedKeys"/>）並換掉分頁 id：<paramref name="mapId"/> 回 null 的分頁丟掉（重複的也丟），
    /// 作用中的分頁不在了就是 null，空的窗格照留（網頁還原時自己丟掉、至少留一個）。<paramref name="budget"/> 是還可以放的分頁數（共用，會遞減）。
    /// 不是物件回 null
    /// </summary>
    public static JObject? Clean(JToken? layout, Func<string, string?> mapId, ref int budget)
    {
        ArgumentNullException.ThrowIfNull(mapId);
        if (layout is not JObject source)
            return null;
        var panes = new JArray();
        var paneIds = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in source["panes"] as JArray ?? new JArray())
        {
            if (panes.Count >= MaxPanes)
                break;
            if (token is not JObject p || Str(p["id"]) is not { } paneId || !IsPaneId(paneId) || !paneIds.Add(paneId))
                continue;
            var tabs = new JArray();
            foreach (var t in p["tabs"] as JArray ?? new JArray())
            {
                if (tabs.Count >= MaxTabsPerPane || budget <= 0)
                    break;
                if (Str(t) is not { } raw || mapId(raw) is not { } id || !seen.Add(id))
                    continue;
                tabs.Add(id);
                budget--;
            }
            var active = Str(p["active"]) is { } a ? mapId(a) : null;
            var pane = new JObject
            {
                ["id"] = paneId,
                ["tabs"] = tabs,
                // C# 的 null 字串放進 JObject 會變成「型別 String、值 null」：明寫 JSON 的 null
                ["active"] = active != null && tabs.Any(x => x.Value<string>() == active) ? new JValue(active) : JValue.CreateNull(),
            };
            if (Str(p["tabsSide"]) == "left")
                pane["tabsSide"] = "left";
            if (p["tabsWidth"] is JValue { Type: JTokenType.Integer or JTokenType.Float } w && w.Value<double>() is var width
                && double.IsFinite(width) && width is > 0 and <= 4000)
                pane["tabsWidth"] = Math.Round(width);
            panes.Add(pane);
        }

        var result = new JObject { ["panes"] = panes };
        if (Str(source["focusedPane"]) is { } focused && paneIds.Contains(focused))
            result["focusedPane"] = focused;
        if (source["sidebarCollapsed"] is JValue { Type: JTokenType.Boolean, Value: bool collapsed })
            result["sidebarCollapsed"] = collapsed;
        if (Str(source["view"]) is { } view && Views.Contains(view))
            result["view"] = view;
        if (Str(source["monitor"]) is { } monitor && MonitorPrefs.Contains(monitor))
            result["monitor"] = monitor;
        return result;
    }

    /// <summary>
    /// 一份排版（各視窗的版面，第一個是主視窗）：不是陣列、空的、超過上限的視窗丟掉；視窗不是物件的整則不收（回 null）。
    /// 分頁合計最多 <see cref="MaxTabs"/>
    /// </summary>
    public static List<JObject>? CleanWindows(JToken? windows, Func<string, string?> mapId)
    {
        if (windows is not JArray list || list.Count == 0)
            return null;
        var budget = MaxTabs;
        var result = new List<JObject>();
        foreach (var w in list.Take(MaxWindows))
        {
            if (Clean(w, mapId, ref budget) is not { } clean)
                return null;
            result.Add(clean);
        }
        return result;
    }

    /// <summary>
    /// 套用到這台的一個視窗：從這台原本的版面（<paramref name="current"/>，沒有就是空的）出發，換掉 <see cref="SyncedKeys"/>
    /// （來源沒有的鍵——例如沒選過電腦狀態面板——從結果拿掉，照網頁的預設）
    /// </summary>
    public static JObject Merge(JObject incoming, JObject? current)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        var result = current?.DeepClone() as JObject ?? new JObject();
        foreach (var key in SyncedKeys)
        {
            if (incoming[key] is { } value)
                result[key] = value.DeepClone();
            else
                result.Remove(key);
        }
        return result;
    }

    /// <summary>這份排版的分頁 id（全部視窗，去重複）</summary>
    public static IReadOnlyList<string> TabIds(IEnumerable<JObject> windows)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in windows)
        {
            foreach (var p in (w["panes"] as JArray ?? new JArray()).OfType<JObject>())
            {
                foreach (var t in p["tabs"] as JArray ?? new JArray())
                {
                    if (Str(t) is { } id && seen.Add(id))
                        ids.Add(id);
                }
            }
        }
        return ids;
    }

    /// <summary>結果：各視窗的版面（第一個是主視窗）、錯誤說明（成功是 null，這時沒有 windows）</summary>
    public static JObject State(string? requestId, IReadOnlyList<JObject>? windows, string? error) => new()
    {
        ["type"] = StateType,
        ["requestId"] = requestId is null ? JValue.CreateNull() : new JValue(requestId),
        ["windows"] = windows is null ? JValue.CreateNull() : new JArray(windows),
        ["error"] = error is null ? JValue.CreateNull() : new JValue(error.Length > MaxErrorLength ? error[..MaxErrorLength] : error),
    };

    /// <summary>伺服器轉給瀏覽器或另一台之前的投影：只留已知的鍵、分頁只收線上 id，形狀不對整則丟掉（回 null）</summary>
    public static JObject? Project(JObject message)
    {
        ArgumentNullException.ThrowIfNull(message);
        string? requestId = null;
        if (message["requestId"] is JValue { Type: JTokenType.String, Value: string rid })
        {
            if (rid.Length is 0 or > 64)
                return null;
            requestId = rid;
        }
        else if (message["requestId"] is not (null or { Type: JTokenType.Null }))
        {
            return null;
        }

        string? error = message["error"] switch
        {
            null or { Type: JTokenType.Null } => null,
            JValue { Type: JTokenType.String, Value: string e } when e.Length <= MaxErrorLength => e,
            _ => "\0",
        };
        if (error == "\0")
            return null;
        List<JObject>? windows = null;
        if (message["windows"] is not (null or { Type: JTokenType.Null }))
        {
            windows = CleanWindows(message["windows"], id => Sync.ConversationIds.IsWireId(id) ? id : null);
            if (windows is null)
                return null;
        }
        if (windows is null && error is null)
            return null;
        return State(requestId, windows, error);
    }

    private static bool IsPaneId(string id)
        => id.Length is > 0 and <= MaxPaneIdLength && id.All(ch => ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_');

    private static string? Str(JToken? token) => token is JValue { Type: JTokenType.String, Value: string s } ? s : null;
}
