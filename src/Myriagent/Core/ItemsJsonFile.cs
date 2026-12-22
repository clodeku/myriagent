using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Myriagent.Agents;
using Newtonsoft.Json;

namespace Myriagent.Core;

/// <summary>
/// 一個對話上次寫進 items.json 的樣子（<see cref="ItemsJsonFile"/>）：寫完的檔案大小與修改時間，以及每個快照項目（以物件本身為鍵）在檔案裡的位置、長度與雜湊。
/// 用了尾段檔（<see cref="ItemsJsonTail"/>）時另外記著主檔裡有哪些項目、尾段檔的樣子。
/// 背景存檔的執行緒與 UI 執行緒的同步存檔都會用：一律在 <see cref="Gate"/> 裡讀寫（<see cref="Tail"/>、<see cref="HasTail"/>、<see cref="RequestFullWrite"/> 例外，UI 執行緒直接用）
/// </summary>
internal sealed class ItemsJsonLayout
{
    internal readonly object Gate = new();

    internal string? Path;
    internal long Length;
    internal DateTime LastWriteUtc;

    /// <summary>快照項目 → 在檔案裡的位置；null＝沒有可以沿用的（還沒寫過、上次寫失敗）</summary>
    internal Dictionary<AgentChatItem, Segment>? Segments;

    /// <summary>主檔（上次整檔寫入）裡的項目，照順序；和這次要寫的清單比對前面有幾項沒變</summary>
    internal AgentChatItem?[]? BaseItems;

    /// <summary>主檔裡每一項的位置（和 <see cref="BaseItems"/> 對齊）</summary>
    internal Segment[]? BaseSegments;

    internal long TailLength;
    internal DateTime TailLastWriteUtc;

    /// <summary>尾段檔裡 payload 從哪裡開始（尾段的 <see cref="Segment.Offset"/> 是相對於它的）</summary>
    internal int TailPayloadStart;

    /// <summary>上次整檔寫入之後寫過的尾段檔合計多大（<see cref="ItemsTailRules.UseTail"/>：超過主檔的大小就整檔寫一次）</summary>
    internal long TailWrittenBytes;

    /// <summary>上次算雜湊的 cut（同一個 cut 不必重算主檔的那兩段）；-1＝還沒算</summary>
    internal long HashedCut = -1;

    internal ulong CutHash;
    internal ulong RestHash;

    private ItemsTailOptions? tail;
    private volatile bool hasTail;
    private volatile bool fullNext;

    /// <summary>尾段檔的門檻；null（預設）＝不用尾段、每次整檔寫</summary>
    internal ItemsTailOptions? Tail
    {
        get => Volatile.Read(ref tail);
        set => Volatile.Write(ref tail, value);
    }

    /// <summary>磁碟上有這個對話的尾段檔（上一次寫的是尾段）</summary>
    internal bool HasTail
    {
        get => hasTail;
        set => hasTail = value;
    }

    internal bool FullNext
    {
        get => fullNext;
        set => fullNext = value;
    }

    /// <summary>下一次存檔一定整檔寫（把尾段併回主檔）；app 不用（尾段寫多了自己會併），給測試</summary>
    internal void RequestFullWrite() => fullNext = true;

    /// <summary>
    /// 剛從磁碟讀進來的紀錄當成「上次寫的樣子」：以前載入之後第一次存檔沒有東西可以沿用，很大的對話要在 UI 執行緒
    /// 複製全部項目、背景再整檔重寫一次。
    /// <paramref name="snapshots"/>＝每一項的存檔快照（讀的時候取的，照檔案的順序）；<paramref name="segments"/>＝它們在讀到的內容裡的位置與雜湊。
    /// 檔案的框和 app 寫的不是逐位元組相同的樣子（手動改過、更早的格式）、有 null 的項目、位置對不上主檔與尾段的交界，都回 false（不接手，照舊整檔寫）。
    /// 之後沿用照樣核對：開檔核對大小與修改時間、複製時逐段核對雜湊
    /// </summary>
    internal bool Adopt(string path, in ItemsJsonTail.Opened opened, long contentLength, IReadOnlyList<AgentChatItem?> snapshots, Segment[] segments)
    {
        if (segments.Length == 0 || snapshots.Count != segments.Length || !ItemsJsonFile.IsFramedAsWritten(segments, contentLength))
            return false;
        // 主檔裡有前面幾項；套用了尾段的話，主檔用到 cut 為止，剛好是某一項的結尾
        var inMain = segments.Length;
        if (opened.Tail)
        {
            inMain = 0;
            while (inMain < segments.Length && segments[inMain].Offset + segments[inMain].Length <= opened.Cut)
                inMain++;
            if (inMain == 0 || segments[inMain - 1].Offset + segments[inMain - 1].Length != opened.Cut)
                return false;
        }

        var map = new Dictionary<AgentChatItem, Segment>(segments.Length, ReferenceEqualityComparer.Instance);
        var baseItems = new AgentChatItem?[inMain];
        for (var i = 0; i < segments.Length; i++)
        {
            if (snapshots[i] is not { } snapshot)
                return false;
            if (i < inMain)
                baseItems[i] = snapshot;
            else
                segments[i] = segments[i] with { Offset = segments[i].Offset - opened.Cut, InTail = true };
            map[snapshot] = segments[i];
        }

        lock (Gate)
        {
            Path = path;
            Length = opened.MainLength;
            LastWriteUtc = opened.MainWrittenUtc;
            Segments = map;
            BaseItems = baseItems;
            BaseSegments = inMain == segments.Length ? segments : segments[..inMain];
            HasTail = opened.Tail;
            TailLength = opened.TailLength;
            TailLastWriteUtc = opened.TailWrittenUtc;
            TailPayloadStart = opened.TailPayloadStart;
            TailWrittenBytes = opened.TailLength;
            HashedCut = -1;
            FullNext = false;
        }
        return true;
    }

    /// <summary>測試用：上一次寫入沿用了幾項、序列化了幾項、是不是因為核對不過而整份重寫</summary>
    internal (int Reused, int Serialized, bool Fallback) LastWrite;

    /// <summary>測試用：上一次寫的是尾段檔（主檔沒動）</summary>
    internal bool LastWriteWasTail;

    /// <param name="InTail">在尾段檔裡（<paramref name="Offset"/> 相對於 payload 的開頭）；false＝在主檔</param>
    internal readonly record struct Segment(long Offset, int Length, ulong Hash, bool InTail = false);
}

/// <summary>
/// 增量寫 items.json：輸出與 <see cref="JsonFile.Write{T}"/> 整份序列化逐位元組相同（JSON 陣列、縮排），但上次寫過、物件沒換的快照項目
/// （ItemsSaveCache 沿用的快照；快照建立後就不再改）不再序列化，直接從上一份檔案照位置複製位元組，只序列化有變動的。
/// 2026-10-25 實測：執行中的對話有 1 萬多個項目、items.json 53 MB 時，整份序列化一次 105～260 ms（每 30 秒的定期存檔在背景、一輪結束的存檔在 UI 執行緒）。
/// 沿用之前先核對上一份檔案的大小與修改時間，複製時逐段核對雜湊：任何一項對不上（被別的程式改過、換掉）就捨棄這次的暫存檔、整份重新序列化。
/// 寫法同 JsonFile.Write：先寫暫存檔、落盤後再取代。
/// <para>
/// 很大的檔不每次整檔寫（<see cref="ItemsJsonLayout.Tail"/> 有設時；2026-12-09）：前面沒變的項目留在主檔不動，後面的寫成尾段檔
/// （<see cref="ItemsJsonTail"/>，主檔的前段接尾段和整檔寫的結果逐位元組相同）；尾段寫多了、或前面的項目變了，才整檔寫一次、刪掉尾段檔。
/// <b>整檔寫 items.json 的路徑一律在取代主檔之後刪尾段檔</b>（這裡與 <see cref="WriteFull{T}"/>），不要直接用 JsonFile.Write 寫 items.json
/// </para>
/// </summary>
internal static class ItemsJsonFile
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>
    /// 縮排陣列的框：Newtonsoft 寫成「[」＋每項之前的換行與縮排（項目之間另加「,」）＋項目＋最後的換行＋「]」，空陣列是「[]」。
    /// 由 Newtonsoft 自己寫一次兩個 null 的陣列推出來（不寫死換行字元）；格式和預期的不同時 <see cref="Framing"/> 是 null，一律整份序列化
    /// </summary>
    private static readonly (byte[] Before, byte[] End)? Framing = DetectFraming();

    /// <summary>
    /// 這些項目在內容裡的位置，是不是和 <see cref="Write"/> 寫出來的框逐位元組對得上（第一項前面、每兩項之間、最後面各隔多少）。
    /// 只看位置：讀的一方已經確定項目之間只有空白與逗號
    /// </summary>
    internal static bool IsFramedAsWritten(ReadOnlySpan<ItemsJsonLayout.Segment> segments, long contentLength)
    {
        if (Framing is not { } framing || segments.Length == 0)
            return false;
        var at = 1L + framing.Before.Length;
        foreach (var segment in segments)
        {
            if (segment.Offset != at || segment.Length <= 0)
                return false;
            at += segment.Length + 1 + framing.Before.Length;
        }
        return at - 1 - framing.Before.Length + framing.End.Length + 1 == contentLength;
    }

    /// <summary>
    /// 寫 <paramref name="items"/>（快照：寫的期間不會被改）。<paramref name="layout"/> 記著上次寫的樣子，寫完更新成這一次的；
    /// 失敗（丟例外）時清掉，下一次整份序列化
    /// </summary>
    public static void Write(string path, IReadOnlyList<AgentChatItem?> items, ItemsJsonLayout layout, bool createDirectory = true)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(layout);
        if (Framing is not { } framing)
        {
            WriteFull(path, items, createDirectory);
            return;
        }
        lock (layout.Gate)
        {
            try
            {
                WriteLocked(path, items, layout, framing, createDirectory);
            }
            catch
            {
                layout.Segments = null;
                throw;
            }
        }
    }

    /// <summary>整份序列化寫 items.json（沒有增量存檔的快取時），寫好之後刪掉尾段檔（<see cref="ItemsJsonTail"/>：它是根據舊的主檔寫的）</summary>
    public static void WriteFull<T>(string path, T items, bool createDirectory = true)
    {
        JsonFile.Write(path, items, createDirectory);
        ItemsJsonTail.Delete(path);
    }

    private static void WriteLocked(string path, IReadOnlyList<AgentChatItem?> items, ItemsJsonLayout layout, (byte[] Before, byte[] End) framing, bool createDirectory)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (createDirectory && !string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var previous = string.Equals(layout.Path, path, StringComparison.OrdinalIgnoreCase) ? layout.Segments : null;
        var old = previous is null ? null : Sources.Open(path, layout);
        try
        {
            // 前面的項目沒變、尾段還不算大：主檔不動，只寫尾段檔
            string? why = null;
            if (old is not null && TryWriteTail(path, items, layout, framing, old, previous!, out why))
                return;
            // 尾段寫好了卻換不上去：上一份已經放開，重新開來複製
            if (old is { Disposed: true })
                old = Sources.Open(path, layout);
            WriteMain(path, items, layout, framing, ref old, previous);
            // 很大的紀錄整檔寫了一次：記下原因（查「為什麼沒有只寫尾段」；正常是偶爾一次）
            if (layout.Tail is { } options && layout.Length >= options.MinBaseBytes)
                Log.Info($"{path} 整檔寫（{layout.Length / 1048576.0:F1} MB；{why ?? "這次執行第一次存這個對話，或剛到用尾段的大小"}）");
        }
        finally
        {
            old?.Dispose();
        }
    }

    /// <summary>整檔寫主檔（沿用的項目從上一份主檔或尾段檔複製），取代之後刪掉尾段檔</summary>
    private static void WriteMain(
        string path,
        IReadOnlyList<AgentChatItem?> items,
        ItemsJsonLayout layout,
        (byte[] Before, byte[] End) framing,
        ref Sources? old,
        Dictionary<AgentChatItem, ItemsJsonLayout.Segment>? previous)
    {
        var temp = path + ".tmp";
        var segments = new Dictionary<AgentChatItem, ItemsJsonLayout.Segment>(items.Count, ReferenceEqualityComparer.Instance);
        var byIndex = new ItemsJsonLayout.Segment[items.Count];
        if (!TryWrite(temp, items, framing, old, previous, segments, byIndex, out var reused))
        {
            // 上一份檔案的內容和記下的不同：這次整份序列化
            Log.Warn($"{path} 和上次寫的內容對不上，整份重新寫");
            old!.Dispose();
            old = null;
            segments.Clear();
            TryWrite(temp, items, framing, null, null, segments, byIndex, out _);
            layout.LastWrite = (0, items.Count, true);
        }
        else
        {
            layout.LastWrite = (reused, items.Count - reused, false);
        }

        // 取代之前放開上一份（開著的檔 Windows 不給取代）
        old?.Dispose();
        old = null;
        JsonFile.ReplaceWithRetry(temp, path);
        // 先換主檔、再刪尾段：中間當掉留下的尾段對不上新的主檔，讀的時候不算（ItemsJsonTail）
        ItemsJsonTail.Delete(path);
        var info = new FileInfo(path);
        layout.Path = path;
        layout.Length = info.Length;
        layout.LastWriteUtc = info.LastWriteTimeUtc;
        layout.Segments = segments;
        var baseItems = new AgentChatItem?[items.Count];
        for (var i = 0; i < baseItems.Length; i++)
            baseItems[i] = items[i];
        layout.BaseItems = baseItems;
        layout.BaseSegments = byIndex;
        layout.HasTail = false;
        layout.TailLength = 0;
        layout.TailWrittenBytes = 0;
        layout.HashedCut = -1;
        layout.FullNext = false;
        layout.LastWriteWasTail = false;
    }

    /// <summary>
    /// 只寫尾段檔：<paramref name="items"/> 前面和主檔一樣的那幾項（同一個快照物件）留在主檔，之後的全部寫進尾段（沒變的從主檔或上一份尾段複製）。
    /// 不適合（沒開、主檔還小、第一項就變了、尾段太大或寫得夠多了、上一份對不上）回 false，呼叫端整檔寫（<paramref name="why"/> 是原因）；
    /// 寫好回 true（<paramref name="old"/> 已經關掉）。
    /// 「和主檔一樣」：同一個快照物件；帶附件、問卷、計畫這類巢狀內容的項目每次存檔都重新取快照（AgentChatItem.SameForSave 不逐層比），
    /// 物件換了就序列化出來和主檔那一段比（長度與雜湊）——不然長對話裡第一個帶附件的訊息之後全部都得進尾段
    /// </summary>
    private static bool TryWriteTail(
        string path,
        IReadOnlyList<AgentChatItem?> items,
        ItemsJsonLayout layout,
        (byte[] Before, byte[] End) framing,
        Sources old,
        Dictionary<AgentChatItem, ItemsJsonLayout.Segment> previous,
        out string? why)
    {
        why = null;
        var options = layout.Tail;
        var baseItems = layout.BaseItems;
        var baseSegments = layout.BaseSegments;
        if (options is null || baseItems is null || baseSegments is null)
            return false;
        if (layout.FullNext)
        {
            why = "把尾段併回主檔";
            return false;
        }
        if (layout.Length < options.MinBaseBytes)
            return false;
        using var chunks = new ChunkSerializer();
        var limit = Math.Min(items.Count, baseItems.Length);
        var keep = 0;
        for (; keep < limit; keep++)
        {
            var item = items[keep];
            if (ReferenceEquals(item, baseItems[keep]))
                continue;
            if (item is null || baseItems[keep] is null)
                break;
            var bytes = chunks.Serialize(item);
            if (bytes.Length != baseSegments[keep].Length || Hash(bytes) != baseSegments[keep].Hash)
                break;
        }
        if (keep == 0)
        {
            why = "第一項就變了";
            return false;
        }
        var cut = baseSegments[keep - 1].Offset + baseSegments[keep - 1].Length;
        var estimate = Math.Max(layout.Length - cut, layout.HasTail ? layout.TailLength : 0);
        if (!ItemsTailRules.UseTail(options, layout.Length, layout.TailWrittenBytes, estimate))
        {
            why = estimate > options.MaxTailBytes
                ? $"第 {keep + 1} 項（共 {items.Count} 項）變了，之後有 {estimate / 1048576.0:F1} MB"
                : $"尾段已經寫了 {layout.TailWrittenBytes / 1048576.0:F1} MB";
            return false;
        }
        if (layout.HashedCut != cut)
        {
            if (ItemsJsonTail.RegionHash(old.Main, ItemsJsonTail.CutWindowStart(cut), cut) is not { } cutHash
                || ItemsJsonTail.RegionHash(old.Main, cut, layout.Length) is not { } restHash)
            {
                why = "主檔讀不滿";
                return false;
            }
            (layout.HashedCut, layout.CutHash, layout.RestHash) = (cut, cutHash, restHash);
        }

        var segments = new Dictionary<AgentChatItem, ItemsJsonLayout.Segment>(items.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < keep; i++)
        {
            if (items[i] is { } kept)
                segments.TryAdd(kept, baseSegments[i]);
        }
        var reused = 0;
        byte[]? buffer = null;
        using var payload = new MemoryStream((int)Math.Min(estimate + (1 << 16), options.MaxTailBytes + (1 << 16)));
        try
        {
            for (var i = keep; i < items.Count; i++)
            {
                payload.WriteByte((byte)',');
                payload.Write(framing.Before);
                var item = items[i];
                var offset = payload.Position;
                if (item is not null && previous.TryGetValue(item, out var seg))
                {
                    if (!old.TryRead(seg, ref buffer, out var bytes))
                    {
                        why = "上一份的內容對不上";
                        return false;
                    }
                    payload.Write(bytes);
                    segments.TryAdd(item, new ItemsJsonLayout.Segment(offset, seg.Length, seg.Hash, InTail: true));
                    reused++;
                }
                else
                {
                    var bytes = chunks.Serialize(item);
                    payload.Write(bytes);
                    if (item is not null)
                        segments.TryAdd(item, new ItemsJsonLayout.Segment(offset, bytes.Length, Hash(bytes), InTail: true));
                }
                if (payload.Length > options.MaxTailBytes)
                {
                    why = $"尾段超過 {options.MaxTailBytes / 1048576.0:F1} MB";
                    return false;
                }
            }
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
        }
        payload.Write(framing.End);
        payload.WriteByte((byte)']');

        var body = payload.GetBuffer().AsSpan(0, (int)payload.Length);
        var header = ItemsJsonTail.BuildHeader(new ItemsJsonTail.Header(layout.Length, cut, layout.CutHash, layout.RestHash, body.Length, Hash(body)));
        var tailPath = ItemsJsonTail.PathOf(path);
        var temp = tailPath + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.None))
        {
            stream.Write(header);
            stream.Write(body);
            stream.Flush(flushToDisk: true);   // 先落盤再取代（同主檔）
        }
        // 取代之前放開上一份尾段
        old.Dispose();
        try
        {
            ItemsJsonTail.Replace(temp, tailPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 上一份尾段正被別的程式開著、或剛被刪掉還沒真的消失：這次改成整檔寫（主檔換好之後尾段本來就要刪）
            why = "尾段檔換不上去：" + ex.Message;
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // 暫存檔留著不影響：下次寫會蓋掉
            }
            return false;
        }
        var info = new FileInfo(tailPath);
        layout.Segments = segments;
        layout.HasTail = true;
        layout.TailLength = info.Length;
        layout.TailLastWriteUtc = info.LastWriteTimeUtc;
        layout.TailPayloadStart = header.Length;
        layout.TailWrittenBytes += info.Length;
        layout.LastWrite = (keep + reused, items.Count - keep - reused, false);
        layout.LastWriteWasTail = true;
        return true;
    }

    /// <summary>
    /// 上一份檔案（主檔，與上次寫的尾段檔）開著來複製沿用的項目。大小或修改時間和上次寫完的不同（被別的程式寫過）、開不了，
    /// <see cref="Open"/> 回 null（整份序列化）
    /// </summary>
    private sealed class Sources : IDisposable
    {
        private readonly FileStream? tail;
        private readonly int tailPayloadStart;

        private Sources(FileStream main, FileStream? tail, int tailPayloadStart)
        {
            Main = main;
            this.tail = tail;
            this.tailPayloadStart = tailPayloadStart;
        }

        public FileStream Main { get; }

        public bool Disposed { get; private set; }

        public static Sources? Open(string path, ItemsJsonLayout layout)
        {
            if (OpenVerified(path, layout.Length, layout.LastWriteUtc) is not { } main)
                return null;
            if (!layout.HasTail)
                return new Sources(main, null, 0);
            if (OpenVerified(ItemsJsonTail.PathOf(path), layout.TailLength, layout.TailLastWriteUtc) is not { } tail)
            {
                main.Dispose();
                return null;
            }
            return new Sources(main, tail, layout.TailPayloadStart);
        }

        /// <summary>讀一個沿用的項目的位元組（下一次呼叫之前有效）；雜湊對不上、讀不滿回 false</summary>
        public bool TryRead(ItemsJsonLayout.Segment seg, ref byte[]? buffer, out ReadOnlySpan<byte> bytes)
        {
            bytes = default;
            var source = seg.InTail ? tail : Main;
            if (source is null)
                return false;
            if (buffer is null || buffer.Length < seg.Length)
            {
                if (buffer is not null)
                    ArrayPool<byte>.Shared.Return(buffer);
                buffer = ArrayPool<byte>.Shared.Rent(Math.Max(seg.Length, 1 << 16));
            }
            var span = buffer.AsSpan(0, seg.Length);
            var position = seg.InTail ? tailPayloadStart + seg.Offset : seg.Offset;
            if (position + seg.Length > source.Length)
                return false;
            if (source.Position != position)
                source.Position = position;
            try
            {
                source.ReadExactly(span);
            }
            catch (EndOfStreamException)
            {
                // 上一份檔案比記下的短（不該發生：大小核對過）：同雜湊對不上
                return false;
            }
            if (Hash(span) != seg.Hash)
                return false;
            bytes = span;
            return true;
        }

        public void Dispose()
        {
            Disposed = true;
            Main.Dispose();
            tail?.Dispose();
        }

        private static FileStream? OpenVerified(string path, long length, DateTime lastWriteUtc)
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
                if (stream.Length == length && File.GetLastWriteTimeUtc(stream.SafeFileHandle) == lastWriteUtc)
                    return stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 不在了、被占用：整份序列化
            }
            stream?.Dispose();
            return null;
        }
    }

    /// <summary>寫暫存檔；沿用的項目在上一份檔案裡的雜湊對不上時回 false（暫存檔作廢，呼叫端整份重寫）</summary>
    private static bool TryWrite(
        string temp,
        IReadOnlyList<AgentChatItem?> items,
        (byte[] Before, byte[] End) framing,
        Sources? old,
        Dictionary<AgentChatItem, ItemsJsonLayout.Segment>? previous,
        Dictionary<AgentChatItem, ItemsJsonLayout.Segment> segments,
        ItemsJsonLayout.Segment[] byIndex,
        out int reused)
    {
        reused = 0;
        byte[]? buffer = null;
        using var chunks = new ChunkSerializer();
        try
        {
            using var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.None);
            stream.WriteByte((byte)'[');
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0)
                    stream.WriteByte((byte)',');
                stream.Write(framing.Before);
                var item = items[i];
                var offset = stream.Position;
                if (item is not null && old is not null && previous!.TryGetValue(item, out var seg))
                {
                    if (!old.TryRead(seg, ref buffer, out var bytes))
                        return false;
                    stream.Write(bytes);
                    byIndex[i] = new ItemsJsonLayout.Segment(offset, seg.Length, seg.Hash);
                    segments.TryAdd(item, byIndex[i]);
                    reused++;
                }
                else
                {
                    var bytes = chunks.Serialize(item);
                    stream.Write(bytes);
                    byIndex[i] = new ItemsJsonLayout.Segment(offset, bytes.Length, Hash(bytes));
                    if (item is not null)
                        segments.TryAdd(item, byIndex[i]);
                }
            }
            if (items.Count > 0)
                stream.Write(framing.End);
            stream.WriteByte((byte)']');
            stream.Flush(flushToDisk: true);   // 先落盤再取代：斷電時不會出現「改名成功但內容是空的」
            return true;
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 一項一項序列化：同一支 JsonTextWriter 一直停在「陣列裡」，每項寫完取出它的位元組（去掉前面的「,」與換行縮排）——巢狀內容的縮排和整份序列化時相同
    /// </summary>
    private sealed class ChunkSerializer : IDisposable
    {
        private readonly JsonSerializer serializer = JsonSerializer.CreateDefault(JsonFile.Settings);
        private readonly MemoryStream buffer = new();
        private readonly StreamWriter text;
        private readonly JsonTextWriter json;
        private bool first = true;

        public ChunkSerializer()
        {
            text = new StreamWriter(buffer, Utf8, 1 << 16, leaveOpen: true);
            json = new JsonTextWriter(text) { Formatting = serializer.Formatting, CloseOutput = false, AutoCompleteOnClose = false };
            json.WriteStartArray();
            json.Flush();
            buffer.SetLength(0);
        }

        /// <summary>這一項在陣列裡的位元組（下一次呼叫之前有效）</summary>
        public ReadOnlySpan<byte> Serialize(AgentChatItem? item)
        {
            buffer.SetLength(0);
            serializer.Serialize(json, item);
            json.Flush();
            var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
            if (!first)
                bytes = bytes[1..];
            first = false;
            return bytes[Framing!.Value.Before.Length..];
        }

        public void Dispose()
        {
            ((IDisposable)json).Dispose();
            text.Dispose();
            buffer.Dispose();
        }
    }

    /// <summary>以 Newtonsoft 寫兩個 null 的陣列，推出「每項之前」與「最後」的位元組；和預期的形狀不同回 null</summary>
    private static (byte[] Before, byte[] End)? DetectFraming()
    {
        try
        {
            using var stream = new MemoryStream();
            JsonFile.Serialize(stream, new object?[] { null, null });
            var s = Utf8.GetString(stream.ToArray());
            // 預期：[ B null , B null E ]
            var first = s.IndexOf("null", StringComparison.Ordinal);
            var second = s.IndexOf("null", first + 4, StringComparison.Ordinal);
            if (first < 1 || second < 0 || s[0] != '[' || s[^1] != ']')
                return null;
            var before = s[1..first];
            if (s[(first + 4)..second] != "," + before)
                return null;
            var end = s[(second + 4)..^1];
            using var empty = new MemoryStream();
            JsonFile.Serialize(empty, Array.Empty<object>());
            if (Utf8.GetString(empty.ToArray()) != "[]" || before.Length == 0 || before.Trim().Length != 0 || end.Trim().Length != 0)
                return null;
            return (Utf8.GetBytes(before), Utf8.GetBytes(end));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>核對用的 64 位元雜湊（不是密碼學用途；只防上一份檔案在兩次寫入之間被改過）：一次吃 8 個位元組，53 MB 約 10 ms</summary>
    internal static ulong Hash(ReadOnlySpan<byte> data)
    {
        const ulong P1 = 0x9E3779B185EBCA87UL;
        const ulong P2 = 0xC2B2AE3D27D4EB4FUL;
        var h = ((ulong)data.Length + 1) * P1;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (var w in words)
            h = BitOperations.RotateLeft(h ^ (w * P2), 31) * P1;
        for (var i = words.Length * 8; i < data.Length; i++)
            h = BitOperations.RotateLeft(h ^ (data[i] * P2), 31) * P1;
        h ^= h >> 33;
        h *= P2;
        h ^= h >> 29;
        return h;
    }
}
