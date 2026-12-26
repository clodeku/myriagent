using System.Collections.Concurrent;
using Myriagent.Remote;
using Myriagent.RemoteDesk;
using Myriagent.Sync;

namespace MyriagentHub.Desk;

/// <summary>伺服器那台的一個遠端桌面工作階段（<see cref="Sync.DeskRelays"/> 把看的一方的封包交給它）</summary>
internal interface IDeskLocalTarget
{
    /// <summary>開始擷取與送影格（在轉送登記好之後：第一個封包要找得到看的一方）</summary>
    void Start();

    /// <summary>看的一方的封包（輸入、確認、設定、結束；任何執行緒）</summary>
    void Deliver(DeskPacket packet);
}

/// <summary>開始的結果：成功時 <see cref="Target"/> 不是 null，失敗時 <see cref="Problem"/> 是給使用者看的原因</summary>
internal sealed record HubDeskOpen(IDeskLocalTarget? Target, string? Problem);

/// <summary>伺服器那台的遠端桌面（測試以假的換掉）</summary>
internal interface IHubDesk
{
    /// <summary>
    /// 伺服器那台能不能遠端桌面（MyriagentDesk 以伺服器模式裝好、服務在跑）：快取的結果，過期了就在背景重查（電腦狀態面板每 2 秒問一次）
    /// </summary>
    bool Available { get; }

    /// <summary>
    /// 準備一個工作階段（連服務、請它在主控台的工作階段開幫手）；成功時還沒開始，呼叫的人登記好轉送再 <see cref="IDeskLocalTarget.Start"/>。
    /// <paramref name="toViewer"/> 把封包送給看的一方，回 false＝看的一方已經不在；<paramref name="ended"/> 在工作階段結束時呼叫一次
    /// </summary>
    Task<HubDeskOpen> OpenAsync(string sessionId, string viewerLabel, string? viewerKey, Func<DeskPacket, bool> toViewer, Action ended, CancellationToken cancellationToken);
}

/// <summary>
/// 伺服器那台的遠端桌面（2026-12-03 擁有者要求、選了「伺服器內建＋系統服務」；計畫 docs/plans/2026-12-03-hub-remote-desk.md）：
/// MyriagentHub 自己當被看的一方，跑和桌面同一份 <see cref="DeskSession"/>（流量控制、差異、加密的輸入），畫面與輸入經 MyriagentDesk 服務的伺服器模式
/// （<see cref="HubDeskScreen"/>）。伺服器停止時結束所有工作階段
/// </summary>
internal sealed class HubDesk(TimeProvider time, ILogger<HubDesk> log) : IHubDesk, IHostedService
{
    /// <summary>可不可以遠端桌面的快取多久</summary>
    internal static readonly TimeSpan AvailabilityTtl = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(2);

    /// <summary>服務沒有開伺服器模式（或版本太舊）時給使用者的說明</summary>
    internal const string NotHubModeMessage = "伺服器那台的遠端桌面服務沒有以伺服器模式安裝（請在伺服器那台以系統管理員執行安裝腳本）";

    internal const string NotSupportedMessage = "伺服器在 Mac 上，不支援它的遠端桌面（可以用 macOS 內建的螢幕共享）";

    /// <summary>服務連不上時給使用者的說明</summary>
    internal const string NoServiceMessage = "伺服器那台沒有遠端桌面服務，或服務沒有在執行";

    private readonly ConcurrentDictionary<string, DeskSession> sessions = new(StringComparer.Ordinal);
    private volatile bool available;
    private long checkedAt = long.MinValue;
    private int checking;

    public bool Available
    {
        get
        {
            // 要靠 MyriagentDesk 這個 Windows 服務：Mac 的 Hub 沒有（電腦狀態面板的伺服器卡片就沒有「遠端桌面…」）
            if (!OperatingSystem.IsWindows())
                return false;
            var now = Environment.TickCount64;
            if ((Interlocked.Read(ref checkedAt) == long.MinValue || now - Interlocked.Read(ref checkedAt) >= AvailabilityTtl.TotalMilliseconds)
                && Interlocked.CompareExchange(ref checking, 1, 0) == 0)
                _ = Task.Run(CheckAvailability);
            return available;
        }
    }

    private void CheckAvailability()
    {
        try
        {
            using var service = DeskServiceClient.Connect(DeskServiceRules.PipeNameOf(DeskServiceRules.ServiceName), ServiceTimeout);
            available = service.Hello().Features.Contains(DeskServiceRules.FeatureHub, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            available = false;
        }
        finally
        {
            Interlocked.Exchange(ref checkedAt, Environment.TickCount64);
            Volatile.Write(ref checking, 0);
        }
    }

    public Task<HubDeskOpen> OpenAsync(string sessionId, string viewerLabel, string? viewerKey, Func<DeskPacket, bool> toViewer, Action ended,
        CancellationToken cancellationToken)
        => OperatingSystem.IsWindows()
            ? Task.Run(() => Open(sessionId, viewerLabel, viewerKey, toViewer, ended), cancellationToken)
            : Task.FromResult(new HubDeskOpen(null, NotSupportedMessage));

    private HubDeskOpen Open(string sessionId, string viewerLabel, string? viewerKey, Func<DeskPacket, bool> toViewer, Action ended)
    {
        string helper;
        try
        {
            helper = OpenHelper();
        }
        catch (HubDeskUnavailableException ex)
        {
            available = false;
            return new HubDeskOpen(null, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            log.LogWarning("伺服器那台的遠端桌面開不了：{Message}", ex.Message);
            return new HubDeskOpen(null, NoServiceMessage);
        }

        available = true;
        var screen = new HubDeskScreen(helper, OpenHelper, viewerLabel, log);
        var cipher = DeskInputCipher.TryCreate(sessionId, viewerKey);
        DeskSession? session = null;
        var gone = 0;
        session = new DeskSession(sessionId, viewerLabel, screen,
            packet =>
            {
                // 看的一方已經不在（轉送忘掉了這個工作階段）：停下，不必再告訴它
                if (!toViewer(packet) && packet.Kind != DeskRules.End && Interlocked.Exchange(ref gone, 1) == 0)
                    ThreadPool.QueueUserWorkItem(_ => session!.Stop("viewerGone", "看的一方離開了", notifyViewer: false));
            },
            (s, reason) =>
            {
                sessions.TryRemove(new KeyValuePair<string, DeskSession>(s.SessionId, s));
                s.ReleaseScreen();
                log.LogInformation("伺服器那台的遠端桌面 {Session} 結束（{Reason}）", s.SessionId, reason);
                try
                {
                    ended();
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "伺服器那台的遠端桌面結束的通知失敗");
                }
            },
            HubDeskJpeg.Instance, time, cipher, new LoggerDeskLog(log));
        sessions[sessionId] = session;
        log.LogInformation("伺服器那台的遠端桌面 {Session} 開始：{Viewer}（輸入加密：{Sealed}）", sessionId, viewerLabel, cipher is not null);
        return new HubDeskOpen(new LocalTarget(session), null);
    }

    /// <summary>請服務在主控台的工作階段開（或沿用）幫手；回幫手的管道。服務不是伺服器模式丟 <see cref="HubDeskUnavailableException"/></summary>
    private static string OpenHelper()
    {
        DeskServiceClient service;
        try
        {
            service = DeskServiceClient.Connect(DeskServiceRules.PipeNameOf(DeskServiceRules.ServiceName), ServiceTimeout);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            throw new HubDeskUnavailableException(NoServiceMessage);
        }

        using (service)
        {
            if (!service.Hello().Features.Contains(DeskServiceRules.FeatureHub, StringComparer.Ordinal))
                throw new HubDeskUnavailableException(NotHubModeMessage);
            return service.Open();
        }
    }

    /// <summary>
    /// 診斷（<c>MyriagentHub.exe admin desk-check</c>，2026-12-03）：不必有看的一方，伺服器自己走一遍真的路徑——連服務、請它在主控台的工作階段開幫手、
    /// 列螢幕、擷取主螢幕一張（游標畫進去）存成 <paramref name="diagDir"/> 的 JPEG、注入一個沒有作用的按鍵放開（F24 沒有按下就放開），
    /// 回報每一步的結果與耗時。畫面檔只有管理員與服務讀得到（資料根的 ACL），看完自己刪
    /// </summary>
    internal HubDeskCheck Check(string diagDir, DateTimeOffset now)
    {
        var steps = new List<object>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string helper;
        try
        {
            helper = OpenHelper();
            steps.Add(new { step = "open", ok = true, ms = clock.ElapsedMilliseconds, helper });
        }
        catch (HubDeskUnavailableException ex)
        {
            return new HubDeskCheck(false, ex.Message, steps);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new HubDeskCheck(false, NoServiceMessage + "：" + ex.Message, steps);
        }

        using var screen = new HubDeskScreen(helper, OpenHelper, "管理員的檢查", log);
        clock.Restart();
        var list = screen.Screens();
        var virtualBounds = screen.VirtualBounds();
        steps.Add(new { step = "screens", ok = true, ms = clock.ElapsedMilliseconds, screens = list.Select(x => new { x.Name, x.Bounds, x.Primary }), virtualBounds });
        var primary = list.FirstOrDefault(x => x.Primary) ?? list[0];

        var (w, h) = screen.OutputSize(primary.Bounds, 1280);
        var bgra = new byte[w * h * 4];
        clock.Restart();
        var result = screen.Capture(primary.Bounds, w, h, bgra, force: true);
        var captureMs = clock.ElapsedMilliseconds;
        string? file = null;
        var lit = 0.0;
        if (result == DeskCapture.Ok)
        {
            lit = LitFraction(bgra);
            Directory.CreateDirectory(diagDir);
            file = Path.Combine(diagDir, "desk-check-" + now.UtcDateTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".jpg");
            File.WriteAllBytes(file, HubDeskJpeg.Instance.Encode(bgra, w, new DeskRect(0, 0, w, h), 70));
        }
        steps.Add(new { step = "capture", ok = result == DeskCapture.Ok, ms = captureMs, result = result.ToString(), width = w, height = h, litPercent = Math.Round(lit * 100, 1), file });

        int? injected = null;
        string? injectError = null;
        clock.Restart();
        try
        {
            using var client = DeskServiceClient.Connect(helper, ServiceTimeout);
            injected = client.Input(new DeskServiceHubInput([new DeskInputEvent("ku", Key: 0x87)], primary.Bounds));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            injectError = ex.Message;
        }
        steps.Add(new { step = "input", ok = injected == 1, ms = clock.ElapsedMilliseconds, injected, error = injectError });

        var ok = result == DeskCapture.Ok && injected == 1;
        var message = ok
            ? $"伺服器那台的遠端桌面可以用：擷取 {w}×{h}（{captureMs} ms），輸入送得進去"
            : result != DeskCapture.Ok ? $"擷取不到主螢幕（{result}）" : "輸入送不進去：" + (injectError ?? $"注入了 {injected} 個事件");
        return new HubDeskCheck(ok, message, steps);
    }

    /// <summary>不是全黑的像素比例（每 16 個像素看一個）：全黑的畫面多半是擷取錯了桌面或螢幕關著</summary>
    internal static double LitFraction(byte[] bgra)
    {
        var lit = 0;
        var total = 0;
        for (var i = 0; i + 3 < bgra.Length; i += 64)
        {
            total++;
            if (bgra[i] > 16 || bgra[i + 1] > 16 || bgra[i + 2] > 16)
                lit++;
        }
        return total == 0 ? 0 : (double)lit / total;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>伺服器停止：所有工作階段告訴看的一方結束了</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var session in sessions.Values.ToList())
            session.Stop("hubExit", "伺服器正在重新啟動，遠端桌面已經結束", notifyViewer: true);
        return Task.CompletedTask;
    }

    private sealed class LocalTarget(DeskSession session) : IDeskLocalTarget
    {
        public void Start() => session.Start();

        public void Deliver(DeskPacket packet) => session.OnPacket(packet);
    }

    private sealed class LoggerDeskLog(ILogger log) : IDeskLog
    {
        public void Warn(string message) => log.LogWarning("{Message}", message);

        public void Error(string message, Exception ex) => log.LogError(ex, "{Message}", message);
    }
}

/// <summary><see cref="HubDesk.Check"/> 的結果：<see cref="Steps"/> 是每一步的結果與耗時</summary>
internal sealed record HubDeskCheck(bool Ok, string Message, IReadOnlyList<object> Steps);

/// <summary>服務連不上或不是伺服器模式（訊息是給使用者看的）</summary>
internal sealed class HubDeskUnavailableException(string message) : InvalidOperationException(message);
