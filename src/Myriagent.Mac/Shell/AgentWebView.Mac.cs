using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Files;
using Myriagent.Hub;
using Myriagent.Sync;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.UI;

/// <summary>
/// 一個視窗裡的網頁（WKWebView，自訂網址 <see cref="AgentMarkdownRenderer.Origin"/>）：介面網頁、本機媒體、縮圖、複本的媒體，
/// 把網頁指令轉給中樞、攔下站外導覽。Windows 的對應是 UI/AgentWebView.cs（WebView2），資源的準備兩邊共用（AgentWebView.Resources.cs）
/// </summary>
internal partial class AgentWebView : IAgentView
{
    private readonly Form owner;
    private readonly AgentHub hub;
    private readonly ThumbnailService thumbnails;
    private bool attached;
    private bool darkTheme = true;
    private DateTime lastCrash;

    public AgentWebView(Form owner, AgentHub hub, ThumbnailService thumbnails, bool isPopout)
    {
        this.owner = owner;
        this.hub = hub;
        this.thumbnails = thumbnails;
        IsPopout = isPopout;
        owner.WebResource = Serve;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");

    public bool IsPopout { get; }

    /// <summary>載入完成時觸發</summary>
    public event Action? Loaded;

    public static void PrewarmEnvironment()
    {
        // WKWebView 的程序由系統管理，沒有要預熱的環境
    }

    /// <summary>沒有人看得到畫面（鎖定、螢幕關閉）：WKWebView 自己會停畫，這裡只留著和 Windows 相同的介面</summary>
    internal static void SetScreenUnseen(bool unseen) => ScreenUnseen = unseen;

    internal static bool ScreenUnseen { get; private set; }

    /// <summary>接上中樞並載入網頁（視窗已經建立）</summary>
    public void Initialize(string query, bool dark)
    {
        darkTheme = dark;
        hub.AttachView(this);
        attached = true;
        MacNative.ms_web_load(owner.Id, $"{AgentMarkdownRenderer.Origin}/index.html{query}");
    }

    public void SetBackground(bool dark) => darkTheme = dark;

    public void Detach()
    {
        if (!attached)
            return;
        attached = false;
        hub.DetachView(Id);
    }

    public void PostToWeb(JObject message)
    {
        if (!owner.IsDisposed)
            MacNative.ms_web_post(owner.Id, message.ToString(Formatting.None));
    }

    public void ReloadPage() => MacNative.ms_web_reload(owner.Id);

    // ───────────────────────────── 資源 ─────────────────────────────

    private void Serve(MacResourceRequest request)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || !uri.Host.Equals(AgentMarkdownRenderer.Host, StringComparison.OrdinalIgnoreCase))
        {
            request.NotFound();
            return;
        }

        var replica = ReplicaMediaRouteRules.Match(uri);
        if (replica.Kind != ReplicaRouteKind.None)
        {
            var range = replica is { Kind: ReplicaRouteKind.Valid, Purpose: MediaPurposes.Media } ? request.Range : null;
            if (RouteReplica(replica, range, hub.ReplicaMediaFor) is { } fetch)
                _ = ServeInBackgroundAsync(request, "取複本的媒體", fetch, ReplicaFetchTimeout);
            else
                request.NotFound();
            return;
        }

        switch (uri.AbsolutePath.ToLowerInvariant())
        {
            case "/media":
            {
                var path = GetQueryValue(uri, "path");
                var type = path == null ? null : AgentAttachmentRules.GetMediaContentType(path);
                if (path == null || type == null || !AgentAttachmentRules.IsLocalDrivePath(path) || !hub.IsMediaAllowed(path))
                    request.NotFound();
                else
                    _ = ServeInBackgroundAsync(request, "讀取媒體檔", () => Task.FromResult(PrepareMedia(path, type, request.Range)), MediaOpenTimeout);
                return;
            }
            case "/thumb":
            {
                var path = GetQueryValue(uri, "path");
                var size = int.TryParse(GetQueryValue(uri, "size"), out var s) ? s : 160;
                if (path == null || !AgentAttachmentRules.IsLocalDrivePath(path) || !hub.IsThumbAllowed(path))
                    request.NotFound();
                else
                    _ = ServeInBackgroundAsync(request, "縮圖", async () => await thumbnails.GetAsync(path, size) is { } bytes
                        ? new PreparedResponse(new MemoryStream(bytes), 200, "OK", "Content-Type: image/png\r\nCache-Control: max-age=300\r\nX-Content-Type-Options: nosniff")
                        : null, timeout: null);
                return;
            }
            case "/open":
                request.NotFound();
                return;
        }

        var name = uri.AbsolutePath.TrimStart('/');
        if (name.Length == 0)
            name = "index.html";
        var contentType = WebAssets.ContentType(name);
        var stream = contentType == null || name.Contains('/') ? null : WebAssets.Open(name);
        if (stream == null)
        {
            request.NotFound();
            return;
        }
        var headers = $"Content-Type: {contentType}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff";
        if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase))
        {
            headers += $"\r\nContent-Security-Policy: {ContentSecurityPolicy}";
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(WebAssetRules.ApplyInitialTheme(reader.ReadToEnd(), darkTheme)));
        }
        request.Reply(200, headers, stream);
    }

    /// <summary>內容在背景執行緒準備與分段送出；準備太久就先回 404，晚到的內容直接釋放</summary>
    private static async Task ServeInBackgroundAsync(MacResourceRequest request, string what, Func<Task<PreparedResponse?>> prepare, TimeSpan? timeout)
    {
        var work = Task.Run(prepare);
        PreparedResponse? prepared = null;
        try
        {
            prepared = timeout is { } limit ? await work.WaitAsync(limit).ConfigureAwait(false) : await work.ConfigureAwait(false);
        }
        catch (TimeoutException) when (timeout != null)
        {
            Log.Warn($"{what}逾時（超過 {timeout.Value.TotalSeconds:0} 秒）");
            _ = work.ContinueWith(t => t.Result?.Content?.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            Log.Warn($"{what}失敗：{ex.Message}");
        }
        if (prepared == null)
            request.NotFound();
        else
            await Task.Run(() => request.Reply(prepared.StatusCode, prepared.Headers, prepared.Content ?? Stream.Null)).ConfigureAwait(false);
    }

    // ───────────────────────────── 訊息與導覽 ─────────────────────────────

    /// <summary>視窗轉來的網頁事件（主執行緒）</summary>
    internal void OnWebEvent(int kind, string? text)
    {
        switch (kind)
        {
            case MacNative.WebMessage:
                OnMessage(text);
                break;
            case MacNative.WebLoaded:
                Loaded?.Invoke();
                break;
            case MacNative.WebTitle:
                owner.Text = ShellRules.WindowTitle(text);
                break;
            case MacNative.WebNavigate:
                owner.BeginInvoke(() => hub.HandleCommand(this, new JObject { ["cmd"] = "openLink", ["href"] = text }));
                break;
            case MacNative.WebCrashed:
                // 顯示程序結束：重新載入，網頁依存檔的版面還原分頁（對話狀態都在中樞）。連續當掉時隔一下再試，免得不停重來
                Log.Warn("網頁的顯示程序結束，重新載入介面");
                var wait = DateTime.UtcNow - lastCrash < TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(300);
                lastCrash = DateTime.UtcNow;
                _ = Task.Delay(wait).ContinueWith(_ => owner.BeginInvoke(ReloadPage), TaskScheduler.Default);
                break;
        }
    }

    private void OnMessage(string? text)
    {
        JObject command;
        var paths = new List<string>();
        try
        {
            using var reader = new JsonTextReader(new StringReader(text ?? string.Empty)) { DateParseHandling = DateParseHandling.None };
            var envelope = JObject.Load(reader);
            if (envelope["m"] is not JObject message)
                return;
            command = message;
            if (envelope["files"] is JArray files)
                paths.AddRange(files.Values<string>().Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!));
        }
        catch (JsonException)
        {
            return;
        }
        // 延到事件處理結束後才執行：指令可能開選檔對話框
        owner.BeginInvoke(() => hub.HandleCommand(this, command, paths));
    }
}

/// <summary>完整視窗（主視窗或另外開的視窗）的網頁</summary>
internal sealed class MainWebView(Form owner, AgentHub hub, ThumbnailService thumbnails, string windowKey, bool isPrimaryWindow)
    : AgentWebView(owner, hub, thumbnails, isPopout: false), IWindowView
{
    public string WindowKey { get; } = windowKey;

    public bool IsPrimaryWindow { get; } = isPrimaryWindow;
}

/// <summary>彈出視窗的網頁（只顯示一個對話；臨時對話的獨立視窗也是）</summary>
internal sealed class PopoutWebView : AgentWebView, IPopoutView
{
    private readonly Form window;

    public PopoutWebView(Form owner, AgentHub hub, ThumbnailService thumbnails, string? conversationId, bool isQuick)
        : base(owner, hub, thumbnails, isPopout: true)
    {
        window = owner;
        ConversationId = conversationId;
        IsQuick = isQuick;
    }

    public string? ConversationId { get; }

    public bool IsQuick { get; }

    public bool TopMost => window.TopMost;
}
