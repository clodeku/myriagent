using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Myriagent.Core;

/// <summary>
/// 對話紀錄的尾段檔 <c>items.json.tail</c>（規則與由來在 <see cref="ItemsTailRules"/>；寫的是 <see cref="ItemsJsonFile"/>）。
/// 很大的 items.json 不再每次存檔整檔重寫：主檔不動，把「主檔第 cut 個位元組之後應該是什麼」寫成尾段檔。
/// 紀錄的內容＝主檔的前 cut 個位元組＋尾段檔的內容（payload）——和整檔寫一次的結果逐位元組相同，
/// 所以<b>讀 items.json 的內容一律經 <see cref="OpenRead"/></b>，不要自己開主檔（只讀主檔會少掉上次整檔寫入之後的項目；同步重整會把少掉的當成被刪了）。
/// <para>
/// 尾段檔的格式：第一行是一個 JSON 物件（<c>format</c>、<c>v</c>、<c>baseLength</c>＝它根據的主檔大小、<c>cut</c>、<c>cutHash</c>＝主檔 cut 之前 4 KB 的雜湊、
/// <c>restHash</c>＝主檔 cut 之後被取代的那一段的雜湊、<c>payloadLength</c>、<c>payloadHash</c>），換行之後就是 payload。
/// 認不認這份尾段只看內容（大小與三個雜湊），不看修改時間：資料夾被複製、還原之後照樣認得；主檔被整檔寫過（含舊版的 app 寫的）就對不上、尾段不算。
/// </para>
/// <para>
/// 寫入的順序保證任何時候當掉都讀得到一致的內容：尾段是寫暫存檔再取代；整檔寫入是先取代主檔、再刪尾段檔（中間當掉留下的尾段對不上新的主檔）。
/// 檔名含 <c>.json</c>：遠端的檔案守門（RemoteFileGuardRules.IsAppConversationEntry）照舊不給
/// </para>
/// </summary>
internal static class ItemsJsonTail
{
    public const string Suffix = ".tail";

    internal const int CutWindowBytes = 4096;

    private const int MaxHeaderBytes = 512;

    private const string FormatName = "items-tail";

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>尾段檔的檔頭（第一行）</summary>
    internal readonly record struct Header(long BaseLength, long Cut, ulong CutHash, ulong RestHash, long PayloadLength, ulong PayloadHash);

    public static string PathOf(string itemsPath) => itemsPath + Suffix;

    /// <summary>
    /// 開紀錄的內容來讀（唯讀、可以定位）：沒有尾段、或尾段對不上主檔（過時的）時就是主檔本身；有就是主檔的前段接尾段。
    /// 允許中樞同時存檔（存檔是寫暫存檔再取代）。主檔不在丟 FileNotFoundException；尾段檔在卻讀不了、主檔在讀的期間一直被換掉丟 IOException——
    /// 這時不能退回只讀主檔（內容可能少了尾段的項目），呼叫端當成「這次讀不到」
    /// </summary>
    public static Stream OpenRead(string itemsPath, int bufferSize = 1 << 16) => Open(itemsPath, bufferSize).Stream;

    /// <summary>
    /// 開好的紀錄：<paramref name="Tail"/>＝套用了尾段。其他欄位是磁碟上這一份的樣子（<see cref="ItemsJsonLayout.Adopt"/>：
    /// 讀進來之後的第一次存檔接著它寫，不必整檔重寫）
    /// </summary>
    internal readonly record struct Opened(Stream Stream, bool Tail)
    {
        /// <summary>主檔的大小與修改時間（取自開著的檔）</summary>
        public long MainLength { get; init; }

        public DateTime MainWrittenUtc { get; init; }

        /// <summary>套用了尾段時：主檔用到第幾個位元組、尾段檔的大小與修改時間、它的 payload 從哪裡開始</summary>
        public long Cut { get; init; }

        public long TailLength { get; init; }

        public DateTime TailWrittenUtc { get; init; }

        public int TailPayloadStart { get; init; }
    }

    /// <summary>同 <see cref="OpenRead"/>，另外回報磁碟上這一份的樣子</summary>
    internal static Opened Open(string itemsPath, int bufferSize = 1 << 16)
    {
        var tailPath = PathOf(itemsPath);
        for (var attempt = 0; ; attempt++)
        {
            var main = new FileStream(itemsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize, FileOptions.SequentialScan);
            try
            {
                var length = main.Length;
                var written = File.GetLastWriteTimeUtc(main.SafeFileHandle);
                byte[]? tail;
                DateTime tailWritten;
                lock (Gate)
                    tail = ReadTailFile(tailPath, out tailWritten);
                // 讀尾段的期間主檔被整檔換掉了（手上是舊的主檔，剛讀到的尾段、或「沒有尾段」是對新主檔說的）：重來
                if (!SameFile(itemsPath, length, written))
                {
                    if (attempt >= 3)
                        throw new IOException($"{itemsPath} 在讀的期間一直被換掉");
                    main.Dispose();
                    Thread.Sleep(15 * (attempt + 1));
                    continue;
                }
                if (tail is null || !TryParse(tail, out var header, out var payloadStart) || !Matches(main, length, header))
                    return new Opened(main, false) { MainLength = length, MainWrittenUtc = written };
                return new Opened(new MergedStream(main, header.Cut, tail, payloadStart), true)
                {
                    MainLength = length,
                    MainWrittenUtc = written,
                    Cut = header.Cut,
                    TailLength = tail.Length,
                    TailWrittenUtc = tailWritten,
                    TailPayloadStart = payloadStart,
                };
            }
            catch
            {
                main.Dispose();
                throw;
            }
        }
    }

    /// <summary>快取的鍵：主檔（與尾段檔）的大小與修改時間（<see cref="ItemsTailRules.Stamp"/>）；主檔不在回 null</summary>
    public static (long Length, long Ticks)? Stamp(string itemsPath)
    {
        var main = new FileInfo(itemsPath);
        if (!main.Exists)
            return null;
        FileInfo? tail;
        lock (Gate)
            tail = Entry(PathOf(itemsPath));
        return tail is not null
            ? ItemsTailRules.Stamp(main.Length, main.LastWriteTimeUtc.Ticks, tail.Length, tail.LastWriteTimeUtc.Ticks)
            : ItemsTailRules.Stamp(main.Length, main.LastWriteTimeUtc.Ticks, null, 0);
    }

    /// <summary>這個紀錄有沒有尾段檔（看資料夾的項目，見 <see cref="Entry"/>）</summary>
    public static bool Exists(string itemsPath)
    {
        lock (Gate)
            return Entry(PathOf(itemsPath)) is not null;
    }

    /// <summary>
    /// 「取代、刪除、改名尾段檔」與「看尾段檔在不在、讀它」互斥（整個程序一把：取代只要幾微秒、尾段檔通常幾百 KB）。
    /// Windows 以改名取代檔案對旁觀者不是原子的：取代的那一瞬間別人看它是「不在」（開檔回找不到、資料夾裡也列不到，不只是被拒絕）——
    /// 讀的一方會以為沒有尾段、只讀主檔，少掉尾段裡的項目（機器很忙時讀寫同時進行的測試才抓到，約每百萬次讀一次）。
    /// 主檔的取代不必：主檔換掉之後舊的尾段對不上（讀的時候不算），拿著舊主檔的一方由 <see cref="SameFile"/> 發現重來。
    /// 只保護這個程序裡的讀寫（app 只有一個程序）；別的程序直接讀檔不保證
    /// </summary>
    internal static readonly object Gate = new();

    /// <summary>以改名把寫好的暫存檔換成尾段檔（在 <see cref="Gate"/> 裡：正在讀的等它換完、它等正在讀的讀完）</summary>
    internal static void Replace(string temp, string tailPath)
    {
        lock (Gate)
            JsonFile.ReplaceWithRetry(temp, tailPath);
    }

    /// <summary>
    /// 尾段檔在資料夾裡的項目（大小與修改時間取自資料夾，不開檔）；不在回 null。要在 <see cref="Gate"/> 裡呼叫。
    /// 不用 File.Exists／FileInfo.Exists：它們要開檔查屬性，檔案等待刪除時會被拒絕，而它們把任何錯誤都當成「不在」
    /// </summary>
    private static FileInfo? Entry(string tailPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(tailPath));
        if (string.IsNullOrEmpty(directory))
            return null;
        try
        {
            foreach (var info in new DirectoryInfo(directory).EnumerateFiles(Path.GetFileName(tailPath)))
                return info;
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>刪掉尾段檔（主檔整檔寫好之後）；不在不算錯，刪不掉只記警告——留下的尾段對不上新的主檔，讀的時候不算</summary>
    public static void Delete(string itemsPath)
    {
        var tailPath = PathOf(itemsPath);
        try
        {
            lock (Gate)
            {
                if (File.Exists(tailPath))
                    File.Delete(tailPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"刪不掉 {tailPath}（對不上主檔、讀的時候不算）：{ex.Message}");
        }
    }

    /// <summary>
    /// 套用尾段之後解析不了（不該發生：大小與雜湊都核對過）：把尾段檔改名成 <c>items.json.corrupt-tail-時間</c> 留著，之後只讀主檔。
    /// 名稱以 <c>items.json.corrupt-</c> 開頭：同步的重整看到它就不拿這份紀錄推斷刪除（ConversationStore.ItemsCorruptBackupExists）
    /// </summary>
    public static void Quarantine(string itemsPath)
    {
        var tailPath = PathOf(itemsPath);
        var backup = $"{itemsPath}.corrupt-tail-{DateTime.Now:yyyyMMdd-HHmmss}";
        try
        {
            lock (Gate)
                File.Move(tailPath, backup, overwrite: true);
            Log.Warn($"{tailPath} 套用之後解析不了，已改名成 {backup}，這個對話只讀主檔");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"把解析不了的 {tailPath} 改名失敗：{ex.Message}");
        }
    }

    /// <summary>
    /// 尾段檔整個讀進來；不在回 null。太大（不該發生）回空的（當成對不上）。開不了、讀不了丟 IOException／UnauthorizedAccessException。要在 <see cref="Gate"/> 裡呼叫。
    /// 存檔正在刪它、換它的那一瞬間 Windows 回「拒絕存取」（還有人開著的檔被刪除時是等待刪除的狀態；取代的途中也是）：隔一下再試幾次
    /// </summary>
    private static byte[]? ReadTailFile(string tailPath, out DateTime writtenUtc)
    {
        writtenUtc = default;
        for (var attempt = 0; ; attempt++)
        {
            // 絕大多數的對話沒有尾段檔：先看資料夾裡有沒有，不靠例外
            if (Entry(tailPath) is null)
                return null;
            try
            {
                using var stream = new FileStream(tailPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
                if (stream.Length > ItemsTailRules.MaxReadableTailBytes)
                    return [];
                writtenUtc = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                return bytes;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (attempt < 5 && ex is UnauthorizedAccessException or EndOfStreamException)
            {
                Thread.Sleep(10 * (attempt + 1));
            }
        }
    }

    private static bool SameFile(string path, long length, DateTime lastWriteUtc)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == length && info.LastWriteTimeUtc == lastWriteUtc;
    }

    internal static byte[] BuildHeader(Header header)
    {
        var json = new JObject
        {
            ["format"] = FormatName,
            ["v"] = 1,
            ["baseLength"] = header.BaseLength,
            ["cut"] = header.Cut,
            ["cutHash"] = Hex(header.CutHash),
            ["restHash"] = Hex(header.RestHash),
            ["payloadLength"] = header.PayloadLength,
            ["payloadHash"] = Hex(header.PayloadHash),
        };
        return Utf8.GetBytes(json.ToString(Formatting.None) + "\n");
    }

    /// <summary>解析檔頭並核對 payload 的大小與雜湊；格式不對、不完整回 false</summary>
    internal static bool TryParse(ReadOnlySpan<byte> file, out Header header, out int payloadStart)
    {
        header = default;
        payloadStart = 0;
        var newline = file[..Math.Min(file.Length, MaxHeaderBytes)].IndexOf((byte)'\n');
        if (newline <= 0)
            return false;
        try
        {
            if (JToken.Parse(Utf8.GetString(file[..newline])) is not JObject json
                || json["format"] is not JValue { Type: JTokenType.String, Value: FormatName } || Number(json["v"]) != 1
                || Number(json["baseLength"]) is not { } baseLength || Number(json["cut"]) is not { } cut
                || Number(json["payloadLength"]) is not { } payloadLength
                || Unhex(json["cutHash"]) is not { } cutHash || Unhex(json["restHash"]) is not { } restHash || Unhex(json["payloadHash"]) is not { } payloadHash)
                return false;
            payloadStart = newline + 1;
            var payload = file[payloadStart..];
            if (cut < 1 || cut > baseLength || payloadLength != payload.Length || payloadLength < 1 || ItemsJsonFile.Hash(payload) != payloadHash)
                return false;
            header = new Header(baseLength, cut, cutHash, restHash, payloadLength, payloadHash);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidCastException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>這份尾段是不是根據這個主檔寫的：大小、cut 之前的一小段、cut 之後被取代的整段都和寫的時候一樣</summary>
    internal static bool Matches(FileStream main, long mainLength, Header header)
        => mainLength == header.BaseLength
           && header.BaseLength - header.Cut <= ItemsTailRules.MaxReadableTailBytes
           && RegionHash(main, CutWindowStart(header.Cut), header.Cut) == header.CutHash
           && RegionHash(main, header.Cut, header.BaseLength) == header.RestHash;

    internal static long CutWindowStart(long cut) => Math.Max(0, cut - CutWindowBytes);

    /// <summary>
    /// 主檔 [<paramref name="from"/>, <paramref name="to"/>) 的雜湊（不動資料流的位置；一次讀 1 MB、各段的雜湊再合起來，不必把整段放進記憶體）；
    /// 讀不滿（檔案比說的短）回 null
    /// </summary>
    internal static ulong? RegionHash(FileStream file, long from, long to)
    {
        const int Chunk = 1 << 20;
        if (from < 0 || to < from)
            return null;
        var buffer = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            var hash = unchecked((ulong)(to - from + 1) * 0x9E3779B185EBCA87UL);
            for (var at = from; at < to;)
            {
                var span = buffer.AsSpan(0, (int)Math.Min(Chunk, to - at));
                var read = 0;
                while (read < span.Length)
                {
                    var n = RandomAccess.Read(file.SafeFileHandle, span[read..], at + read);
                    if (n <= 0)
                        return null;
                    read += n;
                }
                hash = unchecked(BitOperations.RotateLeft(hash ^ ItemsJsonFile.Hash(span), 27) * 0xC2B2AE3D27D4EB4FUL);
                at += span.Length;
            }
            return hash;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string Hex(ulong value) => value.ToString("x16", CultureInfo.InvariantCulture);

    private static ulong? Unhex(JToken? token)
        => token is JValue { Type: JTokenType.String, Value: string s } && s.Length == 16
           && ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static long? Number(JToken? token) => token is JValue { Type: JTokenType.Integer } value ? value.Value<long>() : null;

    /// <summary>主檔的前 cut 個位元組接尾段的 payload（唯讀）；關掉時一起關主檔</summary>
    private sealed class MergedStream : Stream
    {
        private readonly FileStream main;
        private readonly long cut;
        private readonly byte[] tail;
        private readonly int payloadStart;
        private readonly int payloadLength;
        private long position;

        public MergedStream(FileStream main, long cut, byte[] tail, int payloadStart)
        {
            this.main = main;
            this.cut = cut;
            this.tail = tail;
            this.payloadStart = payloadStart;
            payloadLength = tail.Length - payloadStart;
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => cut + payloadLength;

        public override long Position
        {
            get => position;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0)
                return 0;
            if (position < cut)
            {
                if (main.Position != position)
                    main.Position = position;
                var n = main.Read(buffer[..(int)Math.Min(buffer.Length, cut - position)]);
                if (n <= 0)
                    throw new EndOfStreamException("items.json 比尾段檔記的短");
                position += n;
                return n;
            }

            var at = position - cut;
            if (at >= payloadLength)
                return 0;
            var count = (int)Math.Min(buffer.Length, payloadLength - at);
            tail.AsSpan(payloadStart + (int)at, count).CopyTo(buffer);
            position += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                main.Dispose();
            base.Dispose(disposing);
        }
    }
}
