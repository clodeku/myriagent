using System.Net.WebSockets;
using Myriagent.Sync;
using MyriagentHub.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace MyriagentHub.Realtime;

/// <summary>兩個 hub 的 WebSocket 壓縮（permessage-deflate；瀏覽器：丙，設計 docs/plans/2026-10-23-live-delta-and-replica-live.md 第 5 節；裝置：2027-01-02）</summary>
internal enum WebSocketCompressionMode
{
    /// <summary>不壓縮（上線前的行為；設定寫錯也是這個）</summary>
    Off,

    /// <summary>每則訊息各自壓縮（伺服器不保留前後訊息的字典）：旁通道只剩同一則訊息內（擁有者 2026-10-23 選的，Q4 (b)）</summary>
    NoContextTakeover,

    /// <summary>前後訊息共用字典（壓縮率較高，旁通道的面較大）</summary>
    ContextTakeover,
}

/// <summary>
/// 壓縮的純規則：設定值（瀏覽器 hub 的 <c>Hub:Browser:WebSocketCompression</c>、裝置 hub 的 <c>Hub:Sync:WebSocketCompression</c>）的解讀、
/// 哪一個請求用哪一個、接受升級時怎麼設。裝置 hub 2027-01-02 起也壓（以前一律不壓）：電腦狀態每秒一份、事件與清單都是重複很多的 JSON，
/// 壓了約剩四分之一；一律不保留前後訊息的字典，能從長度推敲的只有同一則訊息裡的東西；
/// 裝置權杖在升級時的標頭，短效的存取權杖（Prove、RefreshAccessToken 的回應）自己一則，裡面沒有別人寫得進去的內容。
/// 用戶端沒提出就不壓，所以舊版的桌面照舊
/// </summary>
internal static class WebSocketCompressionRules
{
    public const string Off = "off";
    public const string NoContextTakeover = "noContextTakeover";
    public const string ContextTakeover = "contextTakeover";

    /// <summary>壓縮視窗：不降（9 bits 時同一串流的壓縮幾乎失效，設計 0.3 表）</summary>
    public const int ServerMaxWindowBits = 15;

    /// <summary>設定值（不分大小寫、前後空白忽略）→ 模式；不認得的一律 <see cref="WebSocketCompressionMode.Off"/>（寫錯時退回上線前的行為）</summary>
    public static WebSocketCompressionMode Parse(string? value) => value?.Trim() switch
    {
        { } v when v.Equals(NoContextTakeover, StringComparison.OrdinalIgnoreCase) => WebSocketCompressionMode.NoContextTakeover,
        { } v when v.Equals(ContextTakeover, StringComparison.OrdinalIgnoreCase) => WebSocketCompressionMode.ContextTakeover,
        _ => WebSocketCompressionMode.Off,
    };

    /// <summary>這個請求接受升級時用哪一個模式（兩個 hub 各照自己的設定，含其下的子路徑；其他路徑是 Off）</summary>
    public static WebSocketCompressionMode ModeFor(PathString path, WebSocketCompressionMode browser, WebSocketCompressionMode device) =>
        path.StartsWithSegments(SyncProtocol.BrowserHubPath, StringComparison.OrdinalIgnoreCase) ? browser
        : path.StartsWithSegments(SyncProtocol.DeviceHubPath, StringComparison.OrdinalIgnoreCase) ? device
        : WebSocketCompressionMode.Off;

    /// <summary>這條連線升級時有沒有談成壓縮（看升級回應的標頭）</summary>
    public static bool IsNegotiated(HttpContext? context) =>
        context is not null && context.Response.Headers.SecWebSocketExtensions.ToString().Contains("permessage-deflate", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 接受升級時的設定：<b>新的</b> <see cref="WebSocketAcceptContext"/>，照抄 SignalR 給的每個欄位（子協定、keep-alive）再加壓縮
    /// （用戶端沒提出 permessage-deflate 時框架照舊不壓縮）。絕不改傳進來的那一個：SignalR 在同一個程序裡共用它，改了會漏到之後的每一次升級
    /// （裝置 hub、設成 off 的主機都被開了壓縮——P0 實測抓到的）。<c>Off</c> 也回新的複本
    /// </summary>
    public static WebSocketAcceptContext Configure(WebSocketAcceptContext context, WebSocketCompressionMode mode)
    {
        ArgumentNullException.ThrowIfNull(context);
        var copy = new WebSocketAcceptContext
        {
            SubProtocol = context.SubProtocol,
            KeepAliveInterval = context.KeepAliveInterval,
            KeepAliveTimeout = context.KeepAliveTimeout,
            DangerousEnableCompression = context.DangerousEnableCompression,
            DisableServerContextTakeover = context.DisableServerContextTakeover,
            ServerMaxWindowBits = context.ServerMaxWindowBits,
        };
        if (mode == WebSocketCompressionMode.Off)
            return copy;
        copy.DangerousEnableCompression = true;
        copy.DisableServerContextTakeover = mode == WebSocketCompressionMode.NoContextTakeover;
        copy.ServerMaxWindowBits = ServerMaxWindowBits;
        return copy;
    }
}

/// <summary>包住外層 <c>UseWebSockets</c> 的功能：SignalR 接受升級時照它給的子協定與 keep-alive，另加壓縮設定</summary>
internal sealed class CompressingWebSocketFeature(IHttpWebSocketFeature inner, WebSocketCompressionMode mode) : IHttpWebSocketFeature
{
    public bool IsWebSocketRequest => inner.IsWebSocketRequest;

    public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => inner.AcceptAsync(WebSocketCompressionRules.Configure(context, mode));
}

/// <summary>
/// 管線在外層 <c>UseWebSockets</c> 之後、路由之前：兩個 hub 的升級請求換成 <see cref="CompressingWebSocketFeature"/>。
/// SignalR 端點的子管線自己也掛一次 WebSocket 中介軟體，它看到功能已經存在就不另建，所以用的是這裡換上的（gateway.mjs 與
/// <c>BrowserWebSocketCompressionTests</c> 以回應的 <c>Sec-WebSocket-Extensions</c> 確認）
/// </summary>
internal sealed class WebSocketCompressionMiddleware(RequestDelegate next, IOptions<HubOptions> options)
{
    private readonly WebSocketCompressionMode browser = WebSocketCompressionRules.Parse(options.Value.Browser.WebSocketCompression);

    private readonly WebSocketCompressionMode device = WebSocketCompressionRules.Parse(options.Value.Sync.WebSocketCompression);

    public Task InvokeAsync(HttpContext context)
    {
        var mode = WebSocketCompressionRules.ModeFor(context.Request.Path, browser, device);
        if (mode != WebSocketCompressionMode.Off && context.Features.Get<IHttpWebSocketFeature>() is { IsWebSocketRequest: true } inner)
            context.Features.Set<IHttpWebSocketFeature>(new CompressingWebSocketFeature(inner, mode));
        return next(context);
    }
}
