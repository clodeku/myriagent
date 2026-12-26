using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Myriagent.Agents;
using Myriagent.Core;

namespace Myriagent.UI;

/// <summary>
/// 原生外殼與 C# 之間的分派：事件、網頁資源的要求、主執行緒的工作。所有事件都在主執行緒（＝UI 執行緒）
/// </summary>
internal static unsafe class MacShell
{
    private static readonly Dictionary<long, Form> Windows = new();
    private static readonly ConcurrentDictionary<long, CancellationTokenSource> Requests = new();
    private static long nextWindow;
    private static bool initialized;

    /// <summary>和視窗無關的事件（kind、文字、值）；回傳值只有「要求結束」用</summary>
    public static event Action<int, string?, long>? AppEvent;

    /// <summary>使用者要求結束（Cmd+Q、Dock 的「結束」）；參數 true＝登出、重新開機、關機。回 true 表示現在就可以結束</summary>
    public static Func<bool, bool>? QuitRequested { get; set; }

    public static void Initialize()
    {
        if (initialized)
            return;
        initialized = true;
        MacNative.ms_init(ShellRules.AppTitle, AgentMarkdownRenderer.MacScheme, &OnEvent, &OnScheme, &OnCancel);
    }

    public static long Register(Form form)
    {
        var id = ++nextWindow;
        Windows[id] = form;
        return id;
    }

    public static Form? Find(long id) => Windows.GetValueOrDefault(id);

    public static IReadOnlyList<Form> All => Windows.Values.ToList();

    [UnmanagedCallersOnly]
    private static int OnEvent(int kind, long windowId, byte* json, long value)
    {
        try
        {
            var text = json == null ? null : Marshal.PtrToStringUTF8((IntPtr)json);
            if (windowId != 0)
            {
                if (Windows.TryGetValue(windowId, out var form))
                    form.OnNativeEvent(kind, text, value);
                if (kind == MacNative.WindowClosed)
                    Windows.Remove(windowId);
                return 0;
            }
            if (kind == MacNative.QuitRequested)
                return QuitRequested?.Invoke(value != 0) == true ? 1 : 0;
            AppEvent?.Invoke(kind, text, value);
        }
        catch (Exception ex)
        {
            // 例外不能穿過原生的呼叫堆疊
            Log.Error("未處理的 UI 例外", ex);
        }
        return 0;
    }

    [UnmanagedCallersOnly]
    private static void OnScheme(long requestId, long windowId, byte* url, byte* range)
    {
        try
        {
            var uri = Marshal.PtrToStringUTF8((IntPtr)url) ?? string.Empty;
            var header = range == null ? null : Marshal.PtrToStringUTF8((IntPtr)range);
            var cancel = new CancellationTokenSource();
            Requests[requestId] = cancel;
            if (Windows.TryGetValue(windowId, out var form) && form.WebResource is { } serve)
                serve(new MacResourceRequest(requestId, uri, header, cancel.Token));
            else
                new MacResourceRequest(requestId, uri, header, cancel.Token).NotFound();
        }
        catch (Exception ex)
        {
            Log.Error("處理網頁資源失敗", ex);
            new MacResourceRequest(requestId, string.Empty, null, CancellationToken.None).NotFound();
        }
    }

    [UnmanagedCallersOnly]
    private static void OnCancel(long requestId)
    {
        if (Requests.TryRemove(requestId, out var cancel))
            cancel.Cancel();
    }

    internal static void Finished(long requestId) => Requests.TryRemove(requestId, out _);

    /// <summary>排到主執行緒執行（保持先後順序；任何執行緒可以呼叫）</summary>
    public static void Post(SendOrPostCallback callback, object? state) => MacNative.ms_post(&RunPosted, MacNative.Pin((callback, state)));

    [UnmanagedCallersOnly]
    private static void RunPosted(void* context)
    {
        var (callback, state) = MacNative.Take<(SendOrPostCallback, object?)>(context);
        try
        {
            callback(state);
        }
        catch (Exception ex)
        {
            Log.Error("未處理的 UI 例外", ex);
        }
    }

    /// <summary>在網頁裡執行一段腳本（探針與診斷用）：回 {"value":…} 或 {"error":…}</summary>
    public static Task<string> EvalAsync(long windowId, string script)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        MacNative.ms_web_eval(windowId, script, &OnText, MacNative.Pin(done));
        return done.Task;
    }

    public static Task<string> SnapshotAsync(long windowId, string path)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        MacNative.ms_web_snapshot(windowId, path, &OnText, MacNative.Pin(done));
        return done.Task;
    }


    [UnmanagedCallersOnly]
    private static void OnText(void* context, byte* text)
        => MacNative.Take<TaskCompletionSource<string>>(context).TrySetResult(text == null ? string.Empty : Marshal.PtrToStringUTF8((IntPtr)text)!);
}

/// <summary>網頁向 app 要的一個資源；回覆可以在任何執行緒，取消之後的回覆原生層會略過</summary>
internal readonly record struct MacResourceRequest(long Id, string Url, string? Range, CancellationToken Cancelled)
{
    /// <summary>一次送多少（大檔分段送，記憶體裡不放整個影片）</summary>
    private const int ChunkBytes = 512 * 1024;

    /// <summary>讀在前面、主執行緒還沒交給網頁的最多幾段：主執行緒忙的時候不要把整個影片都讀進記憶體</summary>
    private const int MaxChunksInFlight = 4;

    public void NotFound() => Reply(404, "Content-Type: text/plain", null);

    /// <param name="headers">以 \r\n 分隔的標頭（和 WebView2 用同一份）</param>
    public unsafe void Reply(int status, string headers, Stream? content)
    {
        var head = new Newtonsoft.Json.Linq.JObject();
        foreach (var line in headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
                head[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        MacNative.ms_scheme_reply(Id, status, head.ToString(Newtonsoft.Json.Formatting.None), null, 0, content == null ? 1 : 0);
        if (content == null)
        {
            MacShell.Finished(Id);
            return;
        }
        using (content)
        {
            var buffer = new byte[ChunkBytes];
            // 主執行緒自己讀的（內嵌的網頁檔，都很小）不能等自己
            using var room = MacNative.ms_is_main_thread() != 0 ? null : new SemaphoreSlim(MaxChunksInFlight);
            try
            {
                int read;
                while (!Cancelled.IsCancellationRequested && (read = content.Read(buffer, 0, buffer.Length)) > 0)
                {
                    room?.Wait();
                    fixed (byte* data = buffer)
                        MacNative.ms_scheme_reply(Id, 0, null, data, read, 0);
                    if (room != null)
                        MacShell.Post(static state => ((SemaphoreSlim)state!).Release(), room);
                }
            }
            catch (IOException ex)
            {
                Log.Warn($"讀取網頁資源失敗：{ex.Message}");
            }
            // 名額全部收回來＝排著的 Release 都做完了，才能放掉它
            for (var i = 0; room != null && i < MaxChunksInFlight; i++)
                room.Wait();
        }
        if (!Cancelled.IsCancellationRequested)
            MacNative.ms_scheme_reply(Id, 0, null, null, 0, 1);
        MacShell.Finished(Id);
    }
}

/// <summary>UI 執行緒的同步內容：Post 排到主迴圈（await 之後回到主執行緒）</summary>
internal sealed class MacSynchronizationContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) => MacShell.Post(d, state);

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (MacNative.ms_is_main_thread() != 0)
        {
            d(state);
            return;
        }
        using var done = new ManualResetEventSlim();
        Exception? error = null;
        MacShell.Post(_ =>
        {
            try
            {
                d(state);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                done.Set();
            }
        }, null);
        done.Wait();
        if (error != null)
            throw error;
    }

    public override SynchronizationContext CreateCopy() => this;
}
