using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;

namespace MyriagentHub.Realtime;

/// <summary>
/// 每台電腦和伺服器之間實際傳了多少位元組（電腦狀態面板的資料流，2026-12-18；sync-protocol 14.8 的「資料流」）：Kestrel 的每條 TCP 連線在 TLS 之下
/// 包一層只計數的管線（<see cref="Wrap"/>），認證之後的中介程式把連線記成是哪一台的（<see cref="LinkCounter.Owner"/>：裝置 hub 的 WebSocket、
/// 媒體與檔案的 HTTP 請求都算——同一條連線只會是同一個用戶端），<see cref="Take"/> 回上一次取用之後每台各傳了多少。
/// <list type="bullet">
/// <item>只計數、不碰內容；沒有記成任何一台的連線（瀏覽器、還沒認證的）不算。</item>
/// <item>連線關閉時還沒取用的量先記在那台名下（短的 HTTP 連線在兩次取用之間開了又關也算得到）。</item>
/// <item><see cref="Discount"/> 扣掉面板自己造成的流量（狀態回報與轉送）：沒有傳輸時面板要是靜止的。</item>
/// </list>
/// 只在記憶體；計數用 Interlocked（每次讀寫都會經過），其餘一把鎖
/// </summary>
internal sealed class LinkTraffic
{
    private readonly ConcurrentDictionary<LinkCounter, byte> live = new();
    private readonly object gate = new();

    /// <summary>已關閉的連線還沒取用的量、與要扣掉的量（可以是負的）：電腦 → (up, down)</summary>
    private readonly Dictionary<string, (long Up, long Down)> carried = new(StringComparer.Ordinal);

    /// <summary>目前開著、在計數的連線數（測試與診斷用）</summary>
    public int LiveCount => live.Count;

    /// <summary>一條新的連線：開始計數</summary>
    public LinkCounter Open()
    {
        var counter = new LinkCounter();
        live[counter] = 0;
        return counter;
    }

    /// <summary>連線關閉：還沒取用的量記到那台名下（沒有記成任何一台的就丟掉）</summary>
    public void Close(LinkCounter counter)
    {
        ArgumentNullException.ThrowIfNull(counter);
        if (!live.TryRemove(counter, out _))
            return;
        var (up, down) = counter.TakeDelta();
        if (counter.Owner is not { } owner || (up == 0 && down == 0))
            return;
        lock (gate)
            Add(owner, up, down);
    }

    /// <summary>把這段時間的量扣掉一些（面板自己的狀態回報）：下一次 <see cref="Take"/> 時算進去，扣過頭由呼叫端當成 0</summary>
    public void Discount(string deviceId, long up, long down)
    {
        if (string.IsNullOrEmpty(deviceId) || (up <= 0 && down <= 0))
            return;
        lock (gate)
            Add(deviceId, -Math.Max(0, up), -Math.Max(0, down));
    }

    /// <summary>上一次取用之後每台各傳了多少位元組（up＝電腦 → 伺服器、down＝伺服器 → 電腦；可能是負的：扣得比量到的多）</summary>
    public Dictionary<string, (long Up, long Down)> Take()
    {
        Dictionary<string, (long Up, long Down)> result;
        lock (gate)
        {
            result = new Dictionary<string, (long Up, long Down)>(carried, StringComparer.Ordinal);
            carried.Clear();
        }

        foreach (var counter in live.Keys)
        {
            // 還不知道是哪一台的先不取（認證之後才記得上：交握與第一個請求的位元組留到那時一起算）
            if (counter.Owner is not { } owner)
                continue;
            var (up, down) = counter.TakeDelta();
            if (up == 0 && down == 0)
                continue;
            var sum = result.GetValueOrDefault(owner);
            result[owner] = (sum.Up + up, sum.Down + down);
        }

        return result;
    }

    private void Add(string deviceId, long up, long down)
    {
        var sum = carried.GetValueOrDefault(deviceId);
        carried[deviceId] = (sum.Up + up, sum.Down + down);
    }

    /// <summary>把一條連線的傳輸層包成會計數的（讀到的算電腦 → 伺服器、寫出的算伺服器 → 電腦）；內容原樣經過</summary>
    public static IDuplexPipe Wrap(IDuplexPipe transport, LinkCounter counter)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(counter);
        return new CountingPipe(new CountingReader(transport.Input, counter), new CountingWriter(transport.Output, counter));
    }

    private sealed class CountingPipe(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input { get; } = input;

        public PipeWriter Output { get; } = output;
    }

    /// <summary>讀取端：每次 AdvanceTo 把這次「用掉」的位元組數記下來（只看過、沒用掉的不算，之後用掉時才算），其餘原樣轉給裡面那個</summary>
    private sealed class CountingReader(PipeReader inner, LinkCounter counter) : PipeReader
    {
        /// <summary>最近一次讀到的緩衝（AdvanceTo 之前有效）：用來算用掉了幾個位元組</summary>
        private ReadOnlySequence<byte> last;

        private bool hasLast;

        public override bool TryRead(out ReadResult result)
        {
            if (!inner.TryRead(out result))
                return false;
            Remember(result);
            return true;
        }

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            var pending = inner.ReadAsync(cancellationToken);
            if (!pending.IsCompletedSuccessfully)
                return Await(pending);
            var result = pending.Result;
            Remember(result);
            return new ValueTask<ReadResult>(result);
        }

        private async ValueTask<ReadResult> Await(ValueTask<ReadResult> pending)
        {
            var result = await pending.ConfigureAwait(false);
            Remember(result);
            return result;
        }

        private void Remember(ReadResult result)
        {
            last = result.Buffer;
            hasLast = true;
        }

        public override void AdvanceTo(SequencePosition consumed)
        {
            Count(consumed);
            inner.AdvanceTo(consumed);
        }

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
        {
            Count(consumed);
            inner.AdvanceTo(consumed, examined);
        }

        /// <summary>計數絕不能讓讀取失敗：位置對不上（不該發生）就不算這一次</summary>
        private void Count(SequencePosition consumed)
        {
            if (!hasLast)
                return;
            hasLast = false;
            try
            {
                var used = last.Slice(last.Start, consumed).Length;
                if (used > 0)
                    counter.AddUp(used);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException or InvalidCastException)
            {
            }
            finally
            {
                last = default;
            }
        }

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
    }

    /// <summary>寫入端：Advance 與 WriteAsync 的位元組數記下來，其餘原樣轉給裡面那個</summary>
    private sealed class CountingWriter(PipeWriter inner, LinkCounter counter) : PipeWriter
    {
        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;

        public override long UnflushedBytes => inner.UnflushedBytes;

        public override void Advance(int bytes)
        {
            if (bytes > 0)
                counter.AddDown(bytes);
            inner.Advance(bytes);
        }

        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);

        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
        {
            if (source.Length > 0)
                counter.AddDown(source.Length);
            return inner.WriteAsync(source, cancellationToken);
        }

        public override void CancelPendingFlush() => inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);

        public override ValueTask CompleteAsync(Exception? exception = null) => inner.CompleteAsync(exception);
    }
}

/// <summary>
/// 一條連線的計數（<see cref="LinkTraffic"/>）：累計的位元組數與這條連線是哪一台電腦的。計數在傳輸層的執行緒、取用在轉送迴圈，都用 Interlocked
/// </summary>
internal sealed class LinkCounter
{
    private long up;
    private long down;
    private long takenUp;
    private long takenDown;
    private volatile string? owner;

    /// <summary>這條連線是哪一台電腦的（deviceId；認證之後的中介程式記上，沒記過是 null）</summary>
    public string? Owner
    {
        get => owner;
        set => owner = value;
    }

    /// <summary>累計：電腦 → 伺服器</summary>
    public long Up => Interlocked.Read(ref up);

    /// <summary>累計：伺服器 → 電腦</summary>
    public long Down => Interlocked.Read(ref down);

    public void AddUp(long bytes) => Interlocked.Add(ref up, bytes);

    public void AddDown(long bytes) => Interlocked.Add(ref down, bytes);

    /// <summary>上一次取用之後多了多少（同時只會有一個呼叫端：<see cref="LinkTraffic.Take"/> 或關閉時）</summary>
    internal (long Up, long Down) TakeDelta()
    {
        var nowUp = Interlocked.Read(ref up);
        var nowDown = Interlocked.Read(ref down);
        var result = (nowUp - Interlocked.Exchange(ref takenUp, nowUp), nowDown - Interlocked.Exchange(ref takenDown, nowDown));
        return result;
    }
}

/// <summary>連線層的功能：這條連線的計數（HttpContext.Features 拿得到連線層的功能，認證之後的中介程式靠它記是哪一台）</summary>
internal interface ILinkCounterFeature
{
    LinkCounter Counter { get; }
}

internal sealed class LinkCounterFeature(LinkCounter counter) : ILinkCounterFeature
{
    public LinkCounter Counter { get; } = counter;
}

/// <summary>
/// 認證與授權之後：請求帶著裝置的身分時，把它所在的連線記成那一台的（<see cref="LinkTraffic"/>）。同一條連線上之後的請求再記一次也一樣
/// </summary>
internal sealed class LinkOwnerMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext http)
    {
        if (http.Features.Get<ILinkCounterFeature>() is { } feature && feature.Counter.Owner is null
            && http.User.FindFirst(MyriagentHub.Auth.HubClaims.DeviceId)?.Value is { Length: > 0 } deviceId)
            feature.Counter.Owner = deviceId;
        return next(http);
    }
}
