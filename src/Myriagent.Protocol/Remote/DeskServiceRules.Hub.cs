using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Myriagent.RemoteDesk;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Remote;

/// <summary>
/// 安裝時記下的伺服器用戶端（<c>hub.json</c>，安裝器以 <c>--hub-service</c> 寫、只有系統管理員能改）：MyriagentHub 服務的名稱與它的服務 SID。
/// 服務與幫手只把這個 SID、工作階段 0 的連線當成「伺服器本身」（伺服器那台的遠端桌面，2026-12-03）
/// </summary>
internal sealed record DeskServiceHubClient(string Service, string Sid);

/// <summary>幫手對 <c>screens</c> 的回覆：那個工作階段的螢幕（實際像素）與整個虛擬桌面</summary>
internal sealed record DeskServiceScreens(IReadOnlyList<DeskScreenInfo> Screens, DeskRect Virtual);

/// <summary>伺服器送給幫手的一包輸入：明文的事件與看的一方正在看的那塊螢幕（座標是它的比例）</summary>
internal sealed record DeskServiceHubInput(IReadOnlyList<DeskInputEvent> Events, DeskRect Screen);

// 伺服器那台的遠端桌面（docs/plans/2026-12-03-hub-remote-desk.md；擁有者 2026-12-03 決定「伺服器內建＋系統服務」）：
// MyriagentHub 以低權限的 NT SERVICE\MyriagentHub 在工作階段 0 執行，碰不到坐在那台的人的桌面。鎖定畫面支援的服務以「伺服器模式」安裝
// （install --hub-service MyriagentHub）之後，多收這一個用戶端：服務替它在主控台的工作階段開幫手，幫手替它擷取（任何桌面，連登入與鎖定畫面）、
// 列螢幕、注入明文的輸入。這是刻意的取捨：伺服器程式被攻破＝能操作那台的主控台（擁有者接受）；安裝要系統管理員，hub.json 只有系統管理員改得了
internal static partial class DeskServiceRules
{
    /// <summary>伺服器那台在遠端桌面的目標 id（<c>deskOpen</c> 的 <c>deviceId</c>）：形狀同裝置 id（過得了所有檢查）、全零，真的裝置 id 是 128 位元的亂數，不會撞到</summary>
    public const string HubDeviceId = "d_00000000000000000000000000";

    /// <summary>安裝資料夾裡記伺服器用戶端的檔</summary>
    public const string HubClientFile = "hub.json";

    /// <summary>hello 的功能：這條連線是伺服器用戶端（服務與幫手都會回）</summary>
    public const string FeatureHub = "hub";

    /// <summary>幫手：這個工作階段的螢幕（伺服器用戶端才收）</summary>
    public const string OpScreens = "screens";

    /// <summary>幫手：注入明文的輸入到目前的輸入桌面（伺服器用戶端才收；任何桌面）</summary>
    public const string OpInput = "input";

    /// <summary>幫手：放開還按著的按鍵與滑鼠鍵（伺服器用戶端才收）</summary>
    public const string OpRelease = "release";

    /// <summary>看的一方的標籤（提示列寫出是誰在看）最長幾個字</summary>
    public const int MaxLabelChars = 64;

    /// <summary>一個螢幕的名稱最長幾個字</summary>
    private const int MaxScreenNameChars = 64;

    /// <summary>一次最多幾個螢幕（和 <see cref="DeskRules"/> 的 screen 上限 15 一致）</summary>
    private const int MaxScreens = 16;

    public static bool IsHubTarget([NotNullWhen(true)] string? deviceId) => string.Equals(deviceId, HubDeviceId, StringComparison.Ordinal);

    /// <summary>MyriagentHub 的服務名稱：英數字開頭，英數字、底線、點、連字號，最多 80 字（安裝器以系統管理員執行，不收奇怪的值）</summary>
    public static bool IsHubServiceName([NotNullWhen(true)] string? name)
        => name is { Length: > 0 and <= 80 } && char.IsAsciiLetter(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>
    /// 服務 SID（<c>NT SERVICE\名稱</c>）：S-1-5-80 加上「名稱轉大寫、UTF-16LE」的 SHA-1 切成五個小端序的 32 位元整數。
    /// 和 <c>sc.exe showsid</c> 一樣，服務不必已經建立
    /// </summary>
    public static string ServiceSidOf(string serviceName)
    {
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
        var parts = Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4).ToString(CultureInfo.InvariantCulture));
        return "S-1-5-80-" + string.Join('-', parts);
    }

    /// <summary>安裝器的 <c>--hub-service</c>：名稱合格才給（SID 一律自己算，不收呼叫的人給的）</summary>
    public static DeskServiceHubClient? HubClientOf(string? serviceName)
        => IsHubServiceName(serviceName) ? new DeskServiceHubClient(serviceName, ServiceSidOf(serviceName)) : null;

    public static string SerializeHubClient(DeskServiceHubClient hub) => new JObject
    {
        ["schema"] = 1,
        ["service"] = hub.Service,
        ["sid"] = hub.Sid,
    }.ToString(Formatting.Indented);

    /// <summary>讀 <c>hub.json</c>：名稱合格、SID 就是那個名稱算出來的才算；其他回 null</summary>
    public static DeskServiceHubClient? ParseHubClient(string? json)
    {
        if (TryObject(json) is not { } o || Text(o, "service") is not { } service || Text(o, "sid") is not { } sid)
            return null;
        return HubClientOf(service) is { } expected && string.Equals(expected.Sid, sid, StringComparison.OrdinalIgnoreCase) ? expected : null;
    }

    /// <summary>
    /// 這條連線是不是伺服器用戶端：安裝時記了伺服器、連線的使用者就是那個服務 SID、而且在工作階段 0（服務都在那裡）。
    /// 用戶端資訊是服務以管道查出來的（<see cref="DeskServiceClientInfo"/>），不是用戶端自己說的
    /// </summary>
    public static bool IsHubClient(DeskServiceClientInfo client, DeskServiceHubClient? hub)
        => hub is not null && client.SessionId == 0 && string.Equals(client.UserSid, hub.Sid, StringComparison.OrdinalIgnoreCase);

    /// <summary>服務收不收這條連線：伺服器用戶端一律收，其他照 <see cref="Admit"/></summary>
    public static string? AdmitService(DeskServiceClientInfo client, bool serviceIsSystem, DeskServiceHubClient? hub)
        => IsHubClient(client, hub) ? null : Admit(client, serviceIsSystem);

    /// <summary>幫手收不收這條連線：伺服器用戶端一律收（它在工作階段 0、不是那個工作階段的人），其他照 <see cref="AdmitHelper"/></summary>
    public static string? AdmitHelperOrHub(DeskServiceClientInfo client, int helperSession, bool helperIsSystem, DeskServiceHubClient? hub)
        => IsHubClient(client, hub) ? null : AdmitHelper(client, helperSession, helperIsSystem);

    /// <summary>
    /// 伺服器要看的工作階段：主控台的（<c>WTSGetActiveConsoleSessionId</c>；坐在那台前面的人的畫面，沒有人登入時是登入畫面）。
    /// 切換中（0xFFFFFFFF）或是 0（服務的工作階段沒有桌面）回 null
    /// </summary>
    public static int? HubTargetSession(int consoleSession) => consoleSession > 0 ? consoleSession : null;

    /// <summary>
    /// 把游標畫進縮小過的畫面時放在哪裡、畫多大：游標的位置與熱點是實際像素，照擷取範圍縮成輸出的大小；完全在範圍外回 null
    /// </summary>
    public static DeskRect? CursorPlacement(DeskServiceCaptureRequest request, int cursorX, int cursorY, int hotspotX, int hotspotY, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (width <= 0 || height <= 0 || request.W <= 0 || request.H <= 0)
            return null;
        var sx = (double)request.OutW / request.W;
        var sy = (double)request.OutH / request.H;
        var x = (int)Math.Round((cursorX - hotspotX - request.X) * sx);
        var y = (int)Math.Round((cursorY - hotspotY - request.Y) * sy);
        var w = Math.Max(1, (int)Math.Round(width * sx));
        var h = Math.Max(1, (int)Math.Round(height * sy));
        return x + w <= 0 || y + h <= 0 || x >= request.OutW || y >= request.OutH ? null : new DeskRect(x, y, w, h);
    }

    // ---- 幫手的伺服器協定 ----

    public static string ScreensRequest() => Line(new JObject { ["op"] = OpScreens });

    public static string ScreensReply(DeskServiceScreens screens) => Line(new JObject
    {
        ["ok"] = true,
        ["screens"] = new JArray(screens.Screens.Take(MaxScreens).Select(s => new JObject
        {
            ["name"] = Clip(s.Name, MaxScreenNameChars),
            ["x"] = s.Bounds.X,
            ["y"] = s.Bounds.Y,
            ["w"] = s.Bounds.W,
            ["h"] = s.Bounds.H,
            ["primary"] = s.Primary,
        })),
        ["virtual"] = RectJson(screens.Virtual),
    });

    /// <summary>幫手對 <c>screens</c> 的回覆；錯誤、格式不對、範圍不合理回 null</summary>
    public static DeskServiceScreens? ParseScreens(string? line)
    {
        if (ErrorOf(line) is not null || TryObject(line) is not { } o || o["screens"] is not JArray { Count: <= MaxScreens } array
            || o["virtual"] is not JObject v || RectOf(v) is not { } virtualBounds)
            return null;
        var list = new List<DeskScreenInfo>(array.Count);
        foreach (var token in array)
        {
            if (token is not JObject s || RectOf(s) is not { } bounds)
                return null;
            list.Add(new DeskScreenInfo(Clip(Text(s, "name") ?? string.Empty, MaxScreenNameChars), bounds, s["primary"] is JValue { Type: JTokenType.Boolean, Value: true }));
        }

        return new DeskServiceScreens(list, virtualBounds);
    }

    public static string InputRequest(DeskServiceHubInput input) => Line(new JObject
    {
        ["op"] = OpInput,
        ["events"] = EventsJson(input.Events),
        ["screen"] = RectJson(input.Screen),
    });

    /// <summary>解析伺服器的輸入：事件照 <see cref="DeskRules.ParseInput"/> 的規則（明文；加密的不收）、螢幕範圍合理；不合格回 null</summary>
    public static DeskServiceHubInput? ParseInputRequest(JObject request)
    {
        if (request["screen"] is not JObject s || RectOf(s) is not { } screen || request["events"] is not JArray events || events.Count == 0)
            return null;
        return DeskRules.ParseInput(new JObject { ["events"] = events.DeepClone() }) is { Count: > 0 } parsed ? new DeskServiceHubInput(parsed, screen) : null;
    }

    public static string InputReply(int injected) => Line(new JObject { ["ok"] = true, ["injected"] = injected });

    /// <summary>注入了幾個事件；錯誤、格式不對回 null</summary>
    public static int? ParseInputReply(string? line)
        => ErrorOf(line) is null && TryObject(line) is { } o && Int(o, "injected") is { } n && n >= 0 ? n : null;

    public static string ReleaseRequest() => Line(new JObject { ["op"] = OpRelease });

    public static string ReleaseReply() => Line(new JObject { ["ok"] = true });

    /// <summary>事件換回線上的形狀（<see cref="DeskRules.ParseInput"/> 讀得回同樣的事件）</summary>
    public static JArray EventsJson(IReadOnlyList<DeskInputEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var array = new JArray();
        foreach (var e in events)
        {
            var o = new JObject { ["t"] = e.Type };
            switch (e.Type)
            {
                case "mm":
                    o["x"] = e.X;
                    o["y"] = e.Y;
                    break;
                case "md":
                case "mu":
                    o["x"] = e.X;
                    o["y"] = e.Y;
                    o["b"] = e.Button;
                    break;
                case "wh":
                    o["dy"] = e.Dy;
                    if (e.Dx != 0)
                        o["dx"] = e.Dx;
                    break;
                case "kd":
                case "ku":
                    o["k"] = e.Key;
                    break;
                case "tx":
                    o["s"] = e.Text;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(events), e.Type, "未知的輸入事件");
            }

            array.Add(o);
        }

        return array;
    }

    /// <summary>給看的一方的標籤（控制字元拿掉、截短）；空的回 null</summary>
    public static string? CleanLabel(string? label)
    {
        var clean = new string((label ?? string.Empty).Where(c => !char.IsControl(c)).Take(MaxLabelChars).ToArray()).Trim();
        return clean.Length == 0 ? null : clean;
    }

    private static JObject RectJson(DeskRect r) => new() { ["x"] = r.X, ["y"] = r.Y, ["w"] = r.W, ["h"] = r.H };

    private static DeskRect? RectOf(JObject o)
    {
        if (Int(o, "x") is not { } x || Int(o, "y") is not { } y || Int(o, "w") is not { } w || Int(o, "h") is not { } h)
            return null;
        if (Math.Abs(x) > MaxScreenExtent || Math.Abs(y) > MaxScreenExtent || w is < 1 or > MaxScreenExtent || h is < 1 or > MaxScreenExtent)
            return null;
        return new DeskRect(x, y, w, h);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}
