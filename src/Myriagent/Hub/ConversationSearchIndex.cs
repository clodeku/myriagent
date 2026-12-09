using System.Collections.Concurrent;
using System.Text;
using Myriagent.Core;

namespace Myriagent.Hub;

/// <summary>
/// 側欄的對話搜尋（web-protocol 的 <c>searchConversations</c>）在背景執行緒做的部分：載入過的對話用中樞在 UI 執行緒擷取的內文，
/// 沒載入過的讀 items.json（<see cref="ConversationSearchReader"/>：只留搜得到的內文），依檔案的修改時間與大小快取，下次沒變就不再讀。
/// <para>
/// 第一次搜尋不能把每個紀錄檔都讀一遍（2026-12-05 實機：325 個對話、1.4 GB，全部讀一遍 4～12 秒，app 每次重開都要再來一次）：
/// 一、要讀的檔幾個同時讀（<see cref="ReadParallelism"/>）；二、快取可以存成一個檔（<see cref="AttachFile"/>，內文合計只有紀錄檔的 1～2%），
/// 下次啟動先載入它，只重讀修改時間或大小變了的；三、載入過的對話在快取裡的那一份留著（它的檔沒變的話，重開後照樣不必讀）。
/// </para>
/// 只讀對話的資料夾；讀不到或損毀的這次只比標題。執行緒安全
/// </summary>
internal sealed class ConversationSearchIndex
{
    /// <summary>
    /// 一個要搜的對話：<paramref name="Texts"/>＝已在記憶體的內文（載入過的對話、複本）；null 時讀 <paramref name="ItemsPath"/>（null＝沒有內文）
    /// </summary>
    public sealed record Source(string ConversationId, string? Title, IReadOnlyList<string>? Texts, string? ItemsPath);

    /// <summary>符合的對話（照 sources 的順序）與內文片段（只有標題符合時是 null）</summary>
    public sealed record Hit(string ConversationId, string? Snippet);

    private sealed record Cached(long Stamp, long Length, string[] Texts);

    /// <summary>同時讀幾個紀錄檔（太多會和 app 其他的工作搶執行緒集區與磁碟）</summary>
    internal static readonly int ReadParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>索引檔的開頭（格式變了就換一個：不認得的整份不用，照沒有索引檔處理）</summary>
    private const uint FileMagic = 0x31495343; // "CSI1"

    /// <summary>索引檔裡單一個數量的上限（損毀的檔不能讓我們配置幾 GB）</summary>
    private const int MaxCount = 10_000_000;

    private readonly ConcurrentDictionary<string, Cached> cache = new(StringComparer.Ordinal);

    /// <summary>
    /// 刪除過的對話 → 第幾次刪除（<see cref="forgets"/> 當時的值）。正在讀檔的搜尋是在刪除之前擷取清單的：它讀完不能把剛刪掉的對話放回快取
    /// （會被寫進索引檔，要到下次搜尋才清掉）。從回收區還原的對話，之後才開始的搜尋照常快取
    /// </summary>
    private readonly ConcurrentDictionary<string, long> forgotten = new(StringComparer.Ordinal);

    private long forgets;

    /// <summary>保護 <see cref="filePath"/> 與載入（只載入一次）</summary>
    private readonly object loadGate = new();

    /// <summary>同時只有一個在寫索引檔</summary>
    private readonly object saveGate = new();

    private string? filePath;

    private volatile bool fileLoaded = true;

    /// <summary>快取和索引檔不一樣了（讀了新的檔、丟了不在清單的）：<see cref="SaveIfDirty"/> 才寫</summary>
    private int dirty;

    /// <summary>搜尋開始時記下、交給 <see cref="Read"/> 的那個數（測試用）</summary>
    internal long ForgetEpoch => Interlocked.Read(ref forgets);

    /// <summary>快取裡有幾個對話（測試用）</summary>
    internal int CachedCount => cache.Count;

    /// <summary>讀過幾次 items.json（測試用：確認沒變的檔案不重讀）</summary>
    internal int FileReads => Volatile.Read(ref fileReads);

    private int fileReads;

    /// <summary>寫過幾次索引檔（測試用）</summary>
    internal int FileSaves => Volatile.Read(ref fileSaves);

    private int fileSaves;

    /// <summary>
    /// 快取存到這個檔（第一次用到時載入）。沒呼叫過就只在記憶體（測試的預設）。內容是對話內文的副本：放在資料根目錄的 cache 底下，
    /// 刪除對話時要 <see cref="Forget"/>
    /// </summary>
    public void AttachFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (loadGate)
        {
            filePath = path;
            fileLoaded = false;
        }
    }

    /// <summary>
    /// 依序搜每個對話，回符合的；取消時丟 <see cref="OperationCanceledException"/>。搜完（沒取消）後把快取裡不在這次清單的對話丟掉（刪除的）
    /// </summary>
    public List<Hit> Search(IReadOnlyList<Source> sources, IReadOnlyList<string> terms, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(terms);
        var hits = new List<Hit>();
        if (terms.Count == 0)
            return hits;
        EnsureFileLoaded();
        var epoch = Interlocked.Read(ref forgets);

        // 先看每個檔要不要讀（修改時間與大小都沒變的用快取），要讀的幾個同時讀，再照清單的順序比對
        var texts = new IReadOnlyList<string>[sources.Count];
        var stale = new List<(int Index, string Path, long Stamp, long Length)>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        for (var k = 0; k < sources.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[k];
            listed.Add(source.ConversationId);
            if (source.Texts is { } inMemory)
                texts[k] = inMemory;
            else if (source.ItemsPath is { } path)
            {
                if (Probe(source.ConversationId, path, out var stamp, out var length) is { } cached)
                    texts[k] = cached;
                else
                    stale.Add((k, path, stamp, length));
            }
            else
                texts[k] = Array.Empty<string>();
        }
        if (stale.Count > 0)
        {
            Parallel.ForEach(stale, new ParallelOptions { MaxDegreeOfParallelism = ReadParallelism, CancellationToken = ct },
                s => texts[s.Index] = Read(sources[s.Index].ConversationId, s.Path, s.Stamp, s.Length, epoch));
        }

        for (var k = 0; k < sources.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            if (ConversationSearchRules.Match(sources[k].Title, texts[k], terms) is { } match)
                hits.Add(new Hit(sources[k].ConversationId, match.Snippet));
        }
        foreach (var id in cache.Keys)
        {
            if (!listed.Contains(id) && cache.TryRemove(id, out _))
                Volatile.Write(ref dirty, 1);
        }
        return hits;
    }

    /// <summary>
    /// 這個檔要不要讀：修改時間與大小都沒變回快取的內文；檔案不在了回空的（快取丟掉）；看不了（被鎖住）回上次的（沒有就是空的）。
    /// 回 null＝要讀（<paramref name="stamp"/>、<paramref name="length"/> 是這次看到的）
    /// </summary>
    private IReadOnlyList<string>? Probe(string conversationId, string path, out long stamp, out long length)
    {
        (stamp, length) = (0, 0);
        try
        {
            // 很大的紀錄另有尾段檔（ItemsJsonTail）：把它的大小與修改時間算進去
            if (ItemsJsonTail.Stamp(path) is not var (itemsLength, itemsTicks))
            {
                if (cache.TryRemove(conversationId, out _))
                    Volatile.Write(ref dirty, 1);
                return Array.Empty<string>();
            }
            (stamp, length) = (itemsTicks, itemsLength);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return cache.TryGetValue(conversationId, out var stale) ? stale.Texts : Array.Empty<string>();
        }
        return cache.TryGetValue(conversationId, out var hit) && hit.Stamp == stamp && hit.Length == length ? hit.Texts : null;
    }

    /// <summary>
    /// 讀 items.json 的內文並記進快取；讀不到、損毀時用上次的（沒有就是空的），下次再讀。<paramref name="epoch"/> 是這次搜尋開始時的
    /// <see cref="forgets"/>：這個對話在那之後被刪除的話不記進快取（這次的結果照樣用讀到的）
    /// </summary>
    internal IReadOnlyList<string> Read(string conversationId, string path, long stamp, long length, long epoch)
    {
        Interlocked.Increment(ref fileReads);
        var texts = ConversationSearchReader.ReadTexts(path);
        if (texts is null)
            return cache.TryGetValue(conversationId, out var previous) ? previous.Texts : Array.Empty<string>();
        cache[conversationId] = new Cached(stamp, length, texts);
        // 先放再看：刪除是先記號再拿掉，兩邊不管怎麼交錯，最後都不在快取裡
        if (forgotten.TryGetValue(conversationId, out var at) && at > epoch)
            cache.TryRemove(conversationId, out _);
        Volatile.Write(ref dirty, 1);
        return texts;
    }

    /// <summary>讀 items.json、只留搜得到的內文；讀不到或損毀回 null</summary>
    internal static string[]? ReadTexts(string path) => ConversationSearchReader.ReadTexts(path);

    /// <summary>
    /// 對話刪掉了（或搬進回收區）：快取與索引檔裡都不留它的內文。接了索引檔時在背景執行緒做（索引檔還沒載入時要先載入才拿得掉），
    /// 沒接時只清記憶體
    /// </summary>
    public Task Forget(string conversationId)
    {
        ArgumentNullException.ThrowIfNull(conversationId);
        forgotten[conversationId] = Interlocked.Increment(ref forgets);
        bool hasFile;
        lock (loadGate)
            hasFile = filePath is not null;
        if (!hasFile)
        {
            cache.TryRemove(conversationId, out _);
            return Task.CompletedTask;
        }
        return Task.Run(() =>
        {
            EnsureFileLoaded();
            if (cache.TryRemove(conversationId, out _))
            {
                Volatile.Write(ref dirty, 1);
                SaveIfDirty();
            }
        });
    }

    /// <summary>第一次用到時載入索引檔（沒有、讀不了、格式不認得都當成沒有：之後照常讀紀錄檔、存新的蓋掉）</summary>
    private void EnsureFileLoaded()
    {
        if (fileLoaded)
            return;
        lock (loadGate)
        {
            if (fileLoaded || filePath is null)
                return;
            try
            {
                if (!File.Exists(filePath))
                    return;
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                using var reader = new BinaryReader(stream, Encoding.UTF8);
                if (reader.ReadUInt32() != FileMagic)
                    return;
                var count = reader.ReadInt32();
                if (count is < 0 or > MaxCount)
                    return;
                var loaded = new List<(string Id, Cached Entry)>(Math.Min(count, 4096));
                for (var k = 0; k < count; k++)
                {
                    var id = reader.ReadString();
                    var (stamp, length, n) = (reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt32());
                    if (n is < 0 or > MaxCount)
                        return;
                    var texts = new string[n];
                    for (var t = 0; t < n; t++)
                        texts[t] = reader.ReadString();
                    loaded.Add((id, new Cached(stamp, length, texts)));
                }
                // 整份都讀得懂才用（讀到一半壞掉的不留半份）；這次執行已經讀過的檔比索引檔新，不蓋掉
                foreach (var (id, entry) in loaded)
                    cache.TryAdd(id, entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
            {
                Log.Info($"對話搜尋的索引檔讀不了，這次重新建立：{ex.GetType().Name}");
            }
            finally
            {
                fileLoaded = true;
            }
        }
    }

    /// <summary>
    /// 快取有變就寫進索引檔（寫暫存檔再取代）。搜尋回覆之後、刪除對話之後在背景執行緒呼叫；沒接索引檔、沒有變化時什麼都不做。
    /// 寫不了只記一筆（下次有變化再寫）
    /// </summary>
    public void SaveIfDirty()
    {
        string? path;
        lock (loadGate)
            path = filePath;
        if (path is null)
            return;
        // 還沒載入就寫會把檔裡其他對話的內文蓋掉
        EnsureFileLoaded();
        lock (saveGate)
        {
            if (Interlocked.Exchange(ref dirty, 0) == 0)
                return;
            var temp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var entries = cache.ToArray();
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(FileMagic);
                    writer.Write(entries.Length);
                    foreach (var (id, entry) in entries)
                    {
                        writer.Write(id);
                        writer.Write(entry.Stamp);
                        writer.Write(entry.Length);
                        writer.Write(entry.Texts.Length);
                        foreach (var text in entry.Texts)
                            writer.Write(text);
                    }
                }
                File.Move(temp, path, overwrite: true);
                Interlocked.Increment(ref fileSaves);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref dirty, 1);
                Log.Info($"對話搜尋的索引檔寫不了：{ex.GetType().Name}");
                try
                {
                    File.Delete(temp);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
