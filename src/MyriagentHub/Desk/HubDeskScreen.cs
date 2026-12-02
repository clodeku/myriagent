using System.Collections.Concurrent;
using Myriagent.Remote;
using Myriagent.RemoteDesk;

namespace MyriagentHub.Desk;

/// <summary>
/// 伺服器那台的畫面來源（<see cref="IDeskScreen"/>）：MyriagentHub 在工作階段 0 碰不到桌面，畫面與輸入都經 MyriagentDesk 服務在主控台工作階段開的幫手
/// （伺服器模式，<see cref="DeskServiceRules.FeatureHub"/>）。三條連線：擷取（只在擷取執行緒）、輸入（專用執行緒照順序送）、列螢幕（加鎖、快取幾秒）。
/// 游標由幫手畫進畫面（<see cref="Cursor"/> 一律 null：看的一方不另外疊）。幫手不在了（沒人連而結束、重新開機）就請服務重開一個
/// </summary>
internal sealed class HubDeskScreen : IDeskScreen
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan ScreensTtl = TimeSpan.FromSeconds(3);

    /// <summary>還沒問到螢幕時先用的（擷取一定會失敗、看的一方看到說明）</summary>
    private static readonly DeskScreenInfo[] Fallback = [new("螢幕 1", new DeskRect(0, 0, 1920, 1080), true)];

    private readonly Func<string> openHelper;
    private readonly string? label;
    private readonly ILogger log;
    private readonly object screensGate = new();
    private readonly BlockingCollection<Action<DeskServiceClient>> inputs = new(256);
    private readonly Thread inputThread;
    private string helperPipe;
    private DeskServiceClient? capture;
    private DeskServiceClient? control;
    private DeskServiceClient? input;
    private DeskServiceScreens? screens;
    private long screensAt;
    private bool captureWarned;

    /// <param name="helperPipe">服務剛開好的幫手的管道</param>
    /// <param name="openHelper">幫手不在了時請服務再開一個（回新的管道名稱）</param>
    /// <param name="label">看的一方（提示列寫出是誰在看）</param>
    public HubDeskScreen(string helperPipe, Func<string> openHelper, string? label, ILogger log)
    {
        this.helperPipe = helperPipe;
        this.openHelper = openHelper;
        this.label = DeskServiceRules.CleanLabel(label);
        this.log = log;
        inputThread = new Thread(InputLoop) { IsBackground = true, Name = "伺服器遠端桌面的輸入" };
        inputThread.Start();
    }

    public IReadOnlyList<DeskScreenInfo> Screens()
    {
        lock (screensGate)
        {
            RefreshScreens();
            return screens?.Screens is { Count: > 0 } list ? list : Fallback;
        }
    }

    public DeskRect VirtualBounds()
    {
        lock (screensGate)
        {
            RefreshScreens();
            return screens?.Virtual ?? Fallback[0].Bounds;
        }
    }

    public (int W, int H) OutputSize(DeskRect bounds, int? maxWidth)
    {
        var (w, h) = DeskRules.SendSize(bounds.W, bounds.H, maxWidth);
        return (Math.Min(w, DeskServiceRules.MaxCaptureWidth), Math.Min(h, DeskServiceRules.MaxCaptureHeight));
    }

    public DeskCapture Capture(DeskRect bounds, int width, int height, byte[] bgra, bool force)
    {
        var request = new DeskServiceCaptureRequest(bounds.X, bounds.Y, bounds.W, bounds.H, width, height, force, Cursor: true, Label: label);
        try
        {
            capture ??= Connect();
            var header = capture.Capture(request, bgra);
            captureWarned = false;
            return header.Result switch
            {
                DeskServiceRules.CaptureOk => DeskCapture.Ok,
                DeskServiceRules.CaptureUnchanged => DeskCapture.Unchanged,
                _ => DeskCapture.Failed,
            };
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            if (!captureWarned)
                log.LogWarning("伺服器那台的畫面擷取不到：{Message}", ex.Message);
            captureWarned = true;
            capture?.Dispose();
            capture = null;
            return DeskCapture.Failed;
        }
    }

    public DeskCursorState? Cursor() => null;

    public DeskCursorImage? CursorImage() => null;

    public void Inject(IReadOnlyList<DeskInputEvent> events, DeskRect screen, DeskRect virtualScreen)
    {
        if (events.Count == 0)
            return;
        var input = new DeskServiceHubInput(events, screen);
        // 佇列滿了（幫手卡住）：丟掉這一包，不讓看的一方的封包排隊排到天荒地老
        Enqueue(client => client.Input(input));
    }

    public void ReleaseAll() => Enqueue(client => client.Release());

    private void Enqueue(Action<DeskServiceClient> work)
    {
        try
        {
            inputs.TryAdd(work);
        }
        catch (InvalidOperationException)
        {
            // 已經結束（Dispose 之後才到的封包）
        }
    }

    public void CaptureEnded()
    {
    }

    private void InputLoop()
    {
        try
        {
            foreach (var work in inputs.GetConsumingEnumerable())
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        input ??= Connect();
                        work(input);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        input?.Dispose();
                        input = null;
                        if (attempt == 1)
                            log.LogWarning("伺服器那台的遠端桌面輸入送不進去：{Message}", ex.Message);
                    }
                }
            }
        }
        finally
        {
            input?.Dispose();
            input = null;
        }
    }

    /// <summary>在 <see cref="screensGate"/> 裡：快取過期就問幫手；問不到留著上一份</summary>
    private void RefreshScreens()
    {
        var now = Environment.TickCount64;
        if (screens is not null && now - screensAt < ScreensTtl.TotalMilliseconds)
            return;
        screensAt = now;
        try
        {
            control ??= Connect();
            screens = control.Screens();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            control?.Dispose();
            control = null;
        }
    }

    /// <summary>連幫手；連不上（幫手沒人連而結束了）就請服務再開一個、連新的</summary>
    private DeskServiceClient Connect()
    {
        var pipe = Volatile.Read(ref helperPipe);
        try
        {
            return DeskServiceClient.Connect(pipe, ConnectTimeout);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            var fresh = openHelper();
            Volatile.Write(ref helperPipe, fresh);
            return DeskServiceClient.Connect(fresh, ConnectTimeout);
        }
    }

    public void Dispose()
    {
        inputs.CompleteAdding();
        inputThread.Join(TimeSpan.FromSeconds(3));
        capture?.Dispose();
        capture = null;
        lock (screensGate)
        {
            control?.Dispose();
            control = null;
        }
    }
}
