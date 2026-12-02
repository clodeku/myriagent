using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Myriagent.Remote;

namespace Myriagent.RemoteDesk;

/// <summary>
/// 連到服務的管道（<see cref="DeskServiceRules"/> 的協定：一行要求、一行回覆）。以「識別」層級連線：服務只需要知道我們是誰，
/// 不讓它以我們的身分做事。每個呼叫都有逾時；服務回錯誤丟 <see cref="InvalidOperationException"/>
/// </summary>
internal sealed class DeskServiceClient : IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    private readonly NamedPipeClientStream pipe;
    private readonly MemoryStream pending = new();
    private readonly byte[] chunk = new byte[4096];

    private DeskServiceClient(NamedPipeClientStream pipe) => this.pipe = pipe;

    public static DeskServiceClient Connect(string pipeName, TimeSpan timeout)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect((int)timeout.TotalMilliseconds);
            return new DeskServiceClient(pipe);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    public DeskServiceHello Hello()
    {
        var reply = Call(DeskServiceRules.HelloRequest());
        return DeskServiceRules.ParseHello(reply) ?? throw Failure(reply);
    }

    public DeskServiceProbe Probe()
    {
        var reply = Call(DeskServiceRules.ProbeRequest());
        return DeskServiceRules.ParseProbe(reply) ?? throw Failure(reply);
    }

    /// <summary>請服務在這個工作階段開（或沿用）擷取用的幫手；回幫手的管道名稱</summary>
    public string Open()
    {
        var reply = Call(DeskServiceRules.OpenRequest());
        return DeskServiceRules.ParseOpen(reply) ?? throw Failure(reply);
    }

    /// <summary>
    /// 請幫手建立安全桌面輸入的金鑰：把伺服器簽的 deskOpen 信封交給它驗，回它這個工作階段的公鑰。
    /// 幫手不收（沒有信任的伺服器、信封驗不過）丟 <see cref="InvalidOperationException"/>
    /// </summary>
    public string SecureOpen(Security.CommandEnvelope envelope, string session)
    {
        var reply = Call(DeskServiceRules.SecureOpenRequest(envelope));
        return DeskServiceRules.ParseSecureOpen(reply, session) ?? throw Failure(reply);
    }

    /// <summary>把一包以服務的金鑰加密的輸入轉給幫手（這裡解不開，只是轉送）；回注入了幾個事件</summary>
    public int SecureInput(string session, long n, string ct)
    {
        var reply = Call(DeskServiceRules.SecureInputRequest(session, n, ct));
        return DeskServiceRules.ParseSecureInput(reply) ?? throw Failure(reply);
    }

    /// <summary>
    /// 把一份更新（<see cref="DeskServiceRules.UpdateParts"/> 的每個檔）分段送進服務、請它驗過就換版。回要換成的版本；
    /// 服務不收（不比現在的新、簽章不對、正在用）丟 <see cref="InvalidOperationException"/>。回覆之後服務會重新啟動、這條連線跟著斷
    /// </summary>
    public string SelfUpdate(IReadOnlyDictionary<string, byte[]> parts)
    {
        var begin = Call(DeskServiceRules.UpdateBeginRequest(parts.ToDictionary(pair => pair.Key, pair => pair.Value.Length, StringComparer.Ordinal)));
        var id = DeskServiceRules.ParseUpdateBegin(begin) ?? throw Failure(begin);
        foreach (var name in DeskServiceRules.UpdateParts)
        {
            var bytes = parts[name];
            for (var offset = 0; offset < bytes.Length; offset += DeskServiceRules.UpdateChunkBytes)
            {
                var length = Math.Min(DeskServiceRules.UpdateChunkBytes, bytes.Length - offset);
                var put = Call(DeskServiceRules.UpdatePutRequest(id, name, offset, bytes.AsSpan(offset, length)));
                if (DeskServiceRules.ParseUpdatePut(put) != offset + length)
                    throw Failure(put);
            }
        }

        var apply = Call(DeskServiceRules.UpdateApplyRequest(id));
        return DeskServiceRules.ParseUpdateApply(apply) ?? throw Failure(apply);
    }

    /// <summary>
    /// 向幫手要一張畫面：ok 時畫面（BGRA，<c>OutW×OutH×4</c> 個位元組）寫進 <paramref name="bgra"/>；unchanged、failed 不動它。
    /// 回覆對不上要求的大小丟 <see cref="IOException"/>（之後的資料對不齊了，這條連線不能再用）
    /// </summary>
    public DeskServiceCaptureHeader Capture(DeskServiceCaptureRequest request, byte[] bgra)
    {
        var bytes = DeskServiceRules.CaptureBytes(request.OutW, request.OutH);
        if (bgra.Length < bytes)
            throw new ArgumentException("緩衝太小", nameof(bgra));
        using var timeout = new CancellationTokenSource(CallTimeout);
        try
        {
            var reply = Call(DeskServiceRules.CaptureRequest(request), timeout.Token);
            if (DeskServiceRules.ErrorOf(reply) is { } error)
                throw new InvalidOperationException($"{error.Code}：{error.Message}");
            var header = DeskServiceRules.ParseCaptureReply(reply, bytes) ?? throw new IOException("幫手的回覆和要求的大小對不上");
            if (header.Bytes > 0)
                ReadExact(bgra, header.Bytes, timeout.Token);
            return header;
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("幫手沒有在時間內回覆");
        }
    }

    /// <summary>伺服器模式：幫手那個工作階段的螢幕與虛擬桌面</summary>
    public DeskServiceScreens Screens()
    {
        var reply = Call(DeskServiceRules.ScreensRequest());
        return DeskServiceRules.ParseScreens(reply) ?? throw Failure(reply);
    }

    /// <summary>伺服器模式：在目前的輸入桌面注入明文的輸入；回注入了幾個事件（0＝切不過去）</summary>
    public int Input(DeskServiceHubInput input)
    {
        var reply = Call(DeskServiceRules.InputRequest(input));
        return DeskServiceRules.ParseInputReply(reply) ?? throw Failure(reply);
    }

    /// <summary>伺服器模式：放開還按著的按鍵與滑鼠鍵</summary>
    public void Release()
    {
        var reply = Call(DeskServiceRules.ReleaseRequest());
        if (DeskServiceRules.ErrorOf(reply) is not null)
            throw Failure(reply);
    }

    private static InvalidOperationException Failure(string reply)
    {
        var error = DeskServiceRules.ErrorOf(reply);
        return new InvalidOperationException(error is null ? "服務的回覆看不懂" : $"{error.Code}：{error.Message}");
    }

    /// <summary>送一行、等一行</summary>
    internal string Call(string request)
    {
        using var timeout = new CancellationTokenSource(CallTimeout);
        try
        {
            return Call(request, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("服務沒有在時間內回覆");
        }
    }

    private string Call(string request, CancellationToken ct)
    {
        pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), ct).AsTask().GetAwaiter().GetResult();
        pipe.FlushAsync(ct).GetAwaiter().GetResult();
        while (true)
        {
            var buffer = pending.GetBuffer();
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, (int)pending.Length);
            if (newline >= 0)
            {
                var line = Encoding.UTF8.GetString(buffer, 0, newline).TrimEnd('\r');
                var rest = (int)pending.Length - newline - 1;
                Buffer.BlockCopy(buffer, newline + 1, buffer, 0, rest);
                pending.SetLength(rest);
                return line;
            }

            if (pending.Length > DeskServiceRules.MaxLineChars * 3)
                throw new IOException("服務的回覆太長");
            var read = pipe.ReadAsync(chunk, ct).AsTask().GetAwaiter().GetResult();
            if (read <= 0)
                throw new IOException("服務關掉了連線");
            pending.Seek(0, SeekOrigin.End);
            pending.Write(chunk, 0, read);
        }
    }

    /// <summary>讀正好 <paramref name="count"/> 個位元組（那一行後面緊接的資料）：先拿讀那一行時多讀進來的，不夠的再從管道讀</summary>
    private void ReadExact(byte[] target, int count, CancellationToken ct)
    {
        var have = (int)Math.Min(pending.Length, count);
        if (have > 0)
        {
            var buffer = pending.GetBuffer();
            Buffer.BlockCopy(buffer, 0, target, 0, have);
            var rest = (int)pending.Length - have;
            Buffer.BlockCopy(buffer, have, buffer, 0, rest);
            pending.SetLength(rest);
        }

        while (have < count)
        {
            var read = pipe.ReadAsync(target.AsMemory(have, count - have), ct).AsTask().GetAwaiter().GetResult();
            if (read <= 0)
                throw new IOException("服務關掉了連線");
            have += read;
        }
    }

    public void Dispose() => pipe.Dispose();
}
