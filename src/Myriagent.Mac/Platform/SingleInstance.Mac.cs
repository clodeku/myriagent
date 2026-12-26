using System.Net.Sockets;
using System.Text;
using Myriagent.Core;
using Myriagent.Update;

namespace Myriagent.UI;

/// <summary>
/// 單一實例（Windows 的對應是 UI/SingleInstance.cs 的具名 mutex 與事件）：鎖檔決定誰是第一個，之後啟動的經 Unix socket 請它把視窗帶到前面、
/// 開新視窗或交棒。都放在使用者自己的資料夾（<see cref="LocalPipeNames.SocketFolder"/>：不放 /tmp，系統會清掉三天沒動的檔）
/// </summary>
internal enum AcquireOutcome
{
    Acquired,
    ActivatedExisting,
    HandedOver,
}

internal sealed class SingleInstance : IDisposable
{
    public static readonly TimeSpan DefaultAcknowledgeTimeout = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan DefaultTakeoverTimeout = TimeSpan.FromSeconds(20);

    private readonly FileStream gate;
    private readonly string socketPath;
    private readonly CancellationTokenSource closing = new();
    private Socket? listener;

    private SingleInstance(FileStream gate, string socketPath)
    {
        this.gate = gate;
        this.socketPath = socketPath;
    }

    private static string Folder => LocalPipeNames.SocketFolder;

    private static string Name(string suffix) => "app" + (suffix.Length == 0 ? string.Empty : "-" + suffix.Trim('.', '-', '_'));

    private static FileStream? TryLock(string suffix)
    {
        try
        {
            return new FileStream(Path.Combine(Folder, Name(suffix) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static SingleInstance? Acquire(string suffix, Action? beforeSignal = null, TimeSpan? acknowledgeTimeout = null, TimeSpan? takeoverTimeout = null, bool requestNewWindow = false)
        => Acquire(suffix, out _, beforeSignal, null, acknowledgeTimeout, takeoverTimeout, requestNewWindow: requestNewWindow);

    public static SingleInstance? Acquire(string suffix, out AcquireOutcome outcome, Action? beforeSignal = null, Func<bool>? prepareHandover = null,
        TimeSpan? acknowledgeTimeout = null, TimeSpan? takeoverTimeout = null, TimeSpan? handoverTimeout = null, bool requestNewWindow = false)
    {
        var path = Path.Combine(Folder, Name(suffix) + ".sock");
        outcome = AcquireOutcome.Acquired;
        if (TryLock(suffix) is { } first)
            return new SingleInstance(first, path);
        var handover = prepareHandover?.Invoke() == true;
        beforeSignal?.Invoke();
        // 連不上的兩種情況：第一個實例正在結束（等它放開鎖之後接手），或剛啟動、還沒開始接聽（過一下再問）
        var deadline = DateTime.UtcNow + (takeoverTimeout ?? DefaultTakeoverTimeout);
        do
        {
            var answer = handover ? Send(path, "handover", handoverTimeout ?? InstanceHandoverRules.AcceptTimeout) : string.Empty;
            if (answer == "accepted")
            {
                outcome = AcquireOutcome.HandedOver;
                return null;
            }
            if (answer != null)
            {
                handover = false;   // 不接交棒：照一般的再開一次，把它叫到前面
                if (Send(path, requestNewWindow ? "newWindow" : "activate", acknowledgeTimeout ?? DefaultAcknowledgeTimeout) == "ok")
                {
                    outcome = AcquireOutcome.ActivatedExisting;
                    return null;
                }
            }
            for (var i = 0; i < 5; i++)
            {
                if (TryLock(suffix) is { } taken)
                    return new SingleInstance(taken, path);
                Thread.Sleep(100);
            }
        }
        while (DateTime.UtcNow < deadline);
        outcome = AcquireOutcome.ActivatedExisting;
        return null;
    }

    public static bool IsRunning(string suffix)
    {
        if (TryLock(suffix) is not { } free)
            return true;
        free.Dispose();
        return false;
    }

    /// <summary>送一個要求、等回答。連不上回 null；連上了卻沒有在時限內回答（正在結束、卡住）回空字串</summary>
    private static string? Send(string path, string command, TimeSpan timeout)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveTimeout = (int)timeout.TotalMilliseconds, SendTimeout = 2000 };
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(path));
        }
        catch (SocketException)
        {
            return null;
        }
        try
        {
            socket.Send(Encoding.UTF8.GetBytes(command + "\n"));
            var buffer = new byte[64];
            var read = socket.Receive(buffer);
            return Encoding.UTF8.GetString(buffer, 0, read).Trim();
        }
        catch (SocketException)
        {
            return string.Empty;
        }
    }

    public void Listen(Func<bool> canShow, Action show, Func<bool>? acceptHandover = null, Action? openWindow = null)
    {
        File.Delete(socketPath);
        listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(8);
        _ = ServeAsync(listener, canShow, show, acceptHandover, openWindow, closing.Token);
    }

    /// <summary>一律非同步等連線：同步的 Accept 在 Mac 上叫不醒，關掉 socket 的那一方會一直等它（app 就結束不了）</summary>
    private static async Task ServeAsync(Socket server, Func<bool> canShow, Action show, Func<bool>? acceptHandover, Action? openWindow, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = await server.AcceptAsync(ct).ConfigureAwait(false);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(2000);
                var buffer = new byte[64];
                var command = Encoding.UTF8.GetString(buffer, 0, await client.ReceiveAsync(buffer, limit.Token).ConfigureAwait(false)).Trim();
                if (!canShow())
                    continue;   // 正在結束：不回應，對方會等我們放開鎖
                var reply = "ok";
                switch (command)
                {
                    case "handover":
                        reply = acceptHandover?.Invoke() == true ? "accepted" : "refused";
                        break;
                    case "newWindow" when openWindow != null:
                        openWindow();
                        break;
                    default:
                        show();
                        break;
                }
                await client.SendAsync(Encoding.UTF8.GetBytes(reply), limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // app 正在結束（迴圈的條件），或對方連上來卻不說要做什麼（等下一個）
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                Log.Info($"單一實例的連線：{ex.Message}");
                await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        closing.Cancel();
        listener?.Dispose();
        try
        {
            File.Delete(socketPath);
        }
        catch (IOException)
        {
        }
        gate.Dispose();
    }
}
