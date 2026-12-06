using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Myriagent.Sync;
using Myriagent.Tests.Sync.WithHub;

namespace Myriagent.Tests.Sync;

/// <summary>
/// 建立連線的上限（SyncTimingRules.ConnectTimeout）：伺服器部署換版那幾秒建立的連線 TCP 連得上、之後一直沒有回應（2026-10-22 實測卡 330 秒）。
/// 這裡以本機只接受連線、從不讀寫的 TCP 伺服器重現
/// </summary>
public sealed class SignalRSyncTransportTests
{
    /// <summary>上限沒作用時測試不會永遠卡住：到這個時間就以取消結束（斷言會失敗）</summary>
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task 伺服器接受連線卻一直不回應_到了上限丟連線逾時()
    {
        using var server = new SilentServer();
        using var guard = new CancellationTokenSource(Guard);
        var transport = new SignalRSyncTransport(TimeSpan.FromMilliseconds(500));
        var watch = Stopwatch.StartNew();

        var thrown = await Record.ExceptionAsync(() => transport.ConnectAsync(Request(server.Uri), new RecordingSessionEvents(), guard.Token));

        thrown.Should().BeOfType<SyncTransportException>().Which.Failure.Code.Should().Be(SyncFailureRules.ConnectTimeoutCode);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15), "上限是 0.5 秒，不是等到系統斷線");
        server.Accepted.Should().BeGreaterThan(0, "TCP 連上了，卡在之後的 TLS");
    }

    [Fact]
    public async Task 呼叫端取消照原樣丟出_不算連線逾時()
    {
        using var server = new SilentServer();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var transport = new SignalRSyncTransport(TimeSpan.FromSeconds(20));

        var thrown = await Record.ExceptionAsync(() => transport.ConnectAsync(Request(server.Uri), new RecordingSessionEvents(), cancel.Token));

        thrown.Should().BeAssignableTo<OperationCanceledException>("引擎停止時的取消不是連線失敗");
    }

    [Fact]
    public async Task 連不上的埠_照原本的分類不算逾時()
    {
        var port = FreePort();
        using var guard = new CancellationTokenSource(Guard);
        var transport = new SignalRSyncTransport(TimeSpan.FromSeconds(20));

        var thrown = await Record.ExceptionAsync(() => transport.ConnectAsync(Request(new Uri($"https://127.0.0.1:{port}")), new RecordingSessionEvents(), guard.Token));

        var failure = thrown.Should().BeOfType<SyncTransportException>().Which.Failure;
        failure.Code.Should().BeNull();
        failure.Detail.Should().Be("伺服器連不上");
    }

    /// <summary>
    /// 呼叫途中連線斷掉：一律轉成暫時性的 SyncTransportException，引擎照退避重連、不記成本機的錯誤。
    /// 伺服器逾時（30 秒沒收到伺服器的訊息，SignalR 以 TimeoutException 結束在途的呼叫）常在筆電睡醒時發生
    /// </summary>
    [Fact]
    public async Task 呼叫途中伺服器逾時_算暫時性的斷線_不是本機的錯誤()
    {
        var timeout = new TimeoutException("Server timeout (30000.00ms) elapsed without receiving a message from the server.");

        var thrown = await Record.ExceptionAsync(() => SignalRSyncTransport.RunAsync(() => Task.FromException(timeout), handshake: false, CancellationToken.None));

        var failure = thrown.Should().BeOfType<SyncTransportException>().Which.Failure;
        failure.Kind.Should().Be(SyncFailureKind.Transient);
        thrown!.InnerException.Should().BeSameAs(timeout);
    }

    [Theory]
    [InlineData(typeof(TimeoutException), true)]
    [InlineData(typeof(TaskCanceledException), true)]
    [InlineData(typeof(InvalidOperationException), true)]
    [InlineData(typeof(ObjectDisposedException), true)]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(System.Net.WebSockets.WebSocketException), true)]
    [InlineData(typeof(System.Security.Authentication.AuthenticationException), true)]
    [InlineData(typeof(ArgumentException), false)]
    [InlineData(typeof(NullReferenceException), false)]
    [InlineData(typeof(Newtonsoft.Json.JsonSerializationException), false)]
    public void 哪些例外算連線斷掉(Type type, bool loss)
    {
        var ex = type == typeof(ObjectDisposedException) ? new ObjectDisposedException("x") : (Exception)Activator.CreateInstance(type)!;
        SignalRSyncTransport.IsConnectionLoss(ex).Should().Be(loss, type.Name);
    }

    [Fact]
    public async Task 不是連線的錯誤照原樣丟出_交握中斷線算未證明()
    {
        var bug = new ArgumentException("程式的錯誤");
        (await Record.ExceptionAsync(() => SignalRSyncTransport.RunAsync(() => Task.FromException(bug), handshake: false, CancellationToken.None)))
            .Should().BeSameAs(bug, "程式的錯誤要讓引擎記下來，不能當成斷線");

        var thrown = await Record.ExceptionAsync(() => SignalRSyncTransport.RunAsync(() => Task.FromException(new TimeoutException()), handshake: true, CancellationToken.None));
        thrown.Should().BeOfType<SyncTransportException>().Which.Failure.Kind.Should().Be(SyncFailureKind.NotProven);
    }

    private static SyncConnectRequest Request(Uri server) => new(server, server, "chd_test", DevTrustEnv: true);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>只接受 TCP 連線、從不讀寫也不關閉（用戶端的 TLS ClientHello 一直等不到回應）</summary>
    private sealed class SilentServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly List<Socket> sockets = [];
        private readonly CancellationTokenSource stop = new();

        public SilentServer()
        {
            listener.Start();
            Uri = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
            _ = AcceptLoopAsync();
        }

        public Uri Uri { get; }

        public int Accepted
        {
            get
            {
                lock (sockets)
                    return sockets.Count;
            }
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var socket = await listener.AcceptSocketAsync(stop.Token);
                    lock (sockets)
                        sockets.Add(socket);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // 測試結束
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            lock (sockets)
            {
                foreach (var socket in sockets)
                    socket.Dispose();
            }
            stop.Dispose();
        }
    }
}
