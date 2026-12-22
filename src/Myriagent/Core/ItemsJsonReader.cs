using System.Buffers;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Myriagent.Agents;
using Newtonsoft.Json;

namespace Myriagent.Core;

/// <summary>
/// 對話紀錄（items.json）的快速讀法：結果和 <c>JsonConvert.DeserializeObject&lt;List&lt;AgentChatItem&gt;&gt;</c>（<see cref="JsonFile.Settings"/>）一模一樣，只是快很多。
/// <para>
/// 閒置的紀錄會從記憶體放掉、點回去再讀，幾百 MB 的紀錄讀一次要好幾秒。原本的讀法先把整個檔變成一個字串（大小是檔案的兩倍，
/// 留下很多大物件碎片）再交給 Newtonsoft 一個字一個字解析。
/// </para>
/// <para>
/// 現在以 <see cref="Utf8JsonReader"/> 直接掃 UTF-8 的位元組，並把檔案切成幾段同時解析：app 寫的檔是縮排的，每個項目的結尾是單獨一行、兩個空白的
/// <c>}</c>（JSON 的字串裡不能有真的換行，所以這個樣子不會出現在內文裡）。每一段各自以嚴格的 JSON 解析，切錯地方一定解析不過。
/// </para>
/// 形狀和 app 自己寫的有任何不一樣（欄位重複、大小寫不同、型別不對、時間格式不同、不認得的列舉名稱、註解、壞掉的 UTF-8…）一律不處理、回 null，
/// 呼叫端照原本的讀法整份重讀（含損毀時的備份）——快的這條路只處理確定看得懂的。
/// 欄位以反射對應：<see cref="AgentChatItem"/> 新增存檔的欄位不必改這裡（簡單的型別走快的，其他的交給 Newtonsoft 讀那一個值）
/// </summary>
internal static class ItemsJsonReader
{
    /// <summary>一段多大：太小則切換的成本變多，太大則最後幾段等一個執行緒</summary>
    private const int BlockBytes = 4 << 20;

    /// <summary>緩衝區的上限：單一個項目比這個還大時不處理</summary>
    private const int MaxBlockBytes = 1 << 29;

    /// <summary>最多幾段同時解析（讀檔的這條執行緒之外）：留核心給畫面與其他工作</summary>
    private static readonly int Workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

    /// <summary>一個項目的結尾（前面的 \r 不看）：換行、兩個空白、}、逗號</summary>
    private static readonly byte[] ItemEnd = "\n  },"u8.ToArray();

    /// <summary>壞掉的 UTF-8 丟例外（原本的讀法換成 U+FFFD：交給它）</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>內容只有幾種、一直重複的字串欄位（<see cref="Fields"/> 建立時要用：靜態欄位照宣告的順序初始化，要放在它前面）</summary>
    private static readonly string[] Repeating =
        [nameof(AgentChatItem.ToolName), nameof(AgentChatItem.ToolKind), nameof(AgentChatItem.ProcessInstance), nameof(AgentChatItem.Decision), nameof(AgentChatItem.AllowSessionLabel)];

    private static readonly Field[] Fields = BuildFields();

    /// <summary>形狀不是 app 自己寫的樣子：整份改用原本的讀法</summary>
    internal sealed class UnexpectedShapeException : Exception;

    /// <summary>解析一段（完整的 JSON 陣列，元素是物件或 null）；<paramref name="origin"/>＝這一段的第一個位元組在內容裡的位置</summary>
    internal delegate T BlockParser<out T>(ReadOnlySpan<byte> json, long origin);

    /// <summary>讀到的紀錄</summary>
    /// <param name="Items">項目，照檔案的順序</param>
    /// <param name="Snapshots">要求時：每一項的存檔快照（<see cref="AgentChatItem.CloneForSave"/>，在解析的執行緒上取；和 Items 對齊）</param>
    /// <param name="Segments">要求時：每一項在內容裡的位置與雜湊（和 Items 對齊）</param>
    /// <param name="LongDiffLines">有沒有超過上限的差異行（<see cref="DiffRules.MaxLineChars"/>；AgentHub.LongDiffLines.cs 就不必再逐行找一遍）</param>
    internal sealed record Result(List<AgentChatItem> Items, List<AgentChatItem>? Snapshots, List<ItemsJsonLayout.Segment>? Segments, bool LongDiffLines);

    /// <summary>
    /// 讀整份紀錄（<paramref name="stream"/> 從目前的位置讀到結尾）；看不懂回 null。讀檔的例外（IOException）照丟。
    /// <paramref name="blockBytes"/> 給測試調小
    /// </summary>
    public static List<AgentChatItem>? TryRead(Stream stream, int blockBytes = BlockBytes) => TryRead(stream, capture: false, blockBytes)?.Items;

    /// <param name="capture">連存檔快照與每一項的位置一起（<see cref="ItemsJsonLayout.Adopt"/>：載入之後第一次存檔接著這份檔案寫）</param>
    internal static Result? TryRead(Stream stream, bool capture, int blockBytes = BlockBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        try
        {
            return Read(stream, capture, blockBytes);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or Newtonsoft.Json.JsonException or UnexpectedShapeException
                                       or InvalidOperationException or DecoderFallbackException or FormatException or OverflowException)
        {
            return null;
        }
    }

    private static Result Read(Stream stream, bool capture, int blockBytes)
    {
        var parts = ReadBlocks(stream, (json, origin) => Parse(json, origin, capture), blockBytes);
        return parts.Count == 1 ? parts[0] : Join(parts, capture);
    }

    /// <summary>
    /// 把整份內容切成幾段、同時解析，照檔案的順序回每一段的結果（媒體的索引 <c>MediaIndexReader</c> 也用它：只取幾個欄位，不建整份項目）。
    /// 看不懂的丟例外（<see cref="UnexpectedShapeException"/>、JsonException…），呼叫端改用原本的讀法
    /// </summary>
    internal static List<T> ReadBlocks<T>(Stream stream, BlockParser<T> parse, int blockBytes = BlockBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(parse);
        var parts = new List<Task<T>>();
        using var slots = new SemaphoreSlim(Workers + 1);
        var pool = new BufferPool();
        // 多留 2 個位元組：段落前後補 [ 與 ]
        var buffer = pool.Rent(blockBytes + 2);
        try
        {
            var (filled, first) = (0, true);
            // 緩衝區的第一個位元組在內容裡的位置
            var origin = 0L;
            while (true)
            {
                var final = false;
                while (filled < buffer.Length - 2)
                {
                    var read = stream.Read(buffer, filled, buffer.Length - 2 - filled);
                    if (read == 0)
                    {
                        final = true;
                        break;
                    }
                    filled += read;
                }
                if (final)
                {
                    // 開頭的 BOM（app 寫的沒有；手動存過的檔可能有）
                    var start = first && filled >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
                    if (!first)
                        buffer[0] = (byte)'[';
                    // 最後一段（小的檔只有這一段）在這條執行緒解析
                    var last = parse(buffer.AsSpan(start, filled - start), origin + start);
                    Task.WaitAll(parts.ToArray());
                    return [.. parts.Select(p => p.Result), last];
                }

                var at = buffer.AsSpan(0, filled).LastIndexOf(ItemEnd);
                if (at < 0)
                {
                    // 這一段裡沒有任何項目的結尾（很大的一個項目）：換大一倍的再讀
                    if (buffer.Length >= MaxBlockBytes)
                        throw new UnexpectedShapeException();
                    var larger = pool.Rent((buffer.Length - 2) * 2 + 2);
                    Buffer.BlockCopy(buffer, 0, larger, 0, filled);
                    pool.Return(buffer);
                    buffer = larger;
                    continue;
                }

                // 切在逗號：這一段到 } 為止、補上 ]；下一段從逗號開始、把逗號換成 [
                var comma = at + ItemEnd.Length - 1;
                var next = pool.Rent(Math.Max(blockBytes, filled - comma) + 2);
                Buffer.BlockCopy(buffer, comma, next, 0, filled - comma);
                var begin = first && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
                if (!first)
                    buffer[0] = (byte)'[';
                buffer[comma] = (byte)']';
                var (block, length, position) = (buffer, comma + 1 - begin, origin + begin);
                buffer = next;
                filled -= comma;
                origin += comma;
                first = false;
                slots.Wait();
                // 前面有一段看不懂就不必再讀了
                if (parts.Find(static p => p.IsFaulted) is not null)
                {
                    slots.Release();
                    throw new UnexpectedShapeException();
                }
                parts.Add(Task.Run(() =>
                {
                    try
                    {
                        return parse(block.AsSpan(begin, length), position);
                    }
                    finally
                    {
                        pool.Return(block);
                        slots.Release();
                    }
                }));
            }
        }
        catch (AggregateException ex) when (ex.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Throw(inner);
            throw;
        }
        finally
        {
            // 還在解析的都結束才放掉（它們握著緩衝區與名額）；錯誤上面已經處理過
            foreach (var part in parts)
                part.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Wait();
        }
    }

    /// <summary>這一次讀檔自己的緩衝區：用完就整批放掉，不留在共用的池子裡佔著幾十 MB</summary>
    private sealed class BufferPool
    {
        private readonly Stack<byte[]> free = new();

        public byte[] Rent(int size)
        {
            lock (free)
            {
                if (free.TryPeek(out var top) && top.Length >= size)
                    return free.Pop();
            }
            return GC.AllocateUninitializedArray<byte>(size);
        }

        public void Return(byte[] buffer)
        {
            lock (free)
                free.Push(buffer);
        }
    }

    private static Result Join(IReadOnlyList<Result> parts, bool capture)
    {
        var count = parts.Sum(p => p.Items.Count);
        var items = new List<AgentChatItem>(count);
        var snapshots = capture ? new List<AgentChatItem>(count) : null;
        var segments = capture ? new List<ItemsJsonLayout.Segment>(count) : null;
        var longDiffLines = false;
        foreach (var part in parts)
        {
            items.AddRange(part.Items);
            snapshots?.AddRange(part.Snapshots!);
            segments?.AddRange(part.Segments!);
            longDiffLines |= part.LongDiffLines;
        }
        return new Result(items, snapshots, segments, longDiffLines);
    }

    private static Result Parse(ReadOnlySpan<byte> json, long origin, bool capture)
    {
        var items = new List<AgentChatItem>(json.Length / 4096 + 4);
        var snapshots = capture ? new List<AgentChatItem>(items.Capacity) : null;
        var segments = capture ? new List<ItemsJsonLayout.Segment>(items.Capacity) : null;
        var longDiffLines = false;
        var cache = new StringCache();
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new UnexpectedShapeException();
        while (true)
        {
            Next(ref reader);
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                {
                    var start = (int)reader.TokenStartIndex;
                    var item = ReadItem(ref reader, json, cache);
                    items.Add(item);
                    longDiffLines |= DiffRules.HasLongLine(item.Diff);
                    if (capture)
                    {
                        var bytes = json[start..(int)reader.BytesConsumed];
                        snapshots!.Add(item.CloneForSave());
                        segments!.Add(new ItemsJsonLayout.Segment(origin + start, bytes.Length, ItemsJsonFile.Hash(bytes)));
                    }
                    break;
                }
                case JsonTokenType.Null:
                    items.Add(null!);
                    // 有 null 的不接手（ItemsJsonLayout.Adopt）
                    snapshots?.Add(null!);
                    segments?.Add(default);
                    break;
                case JsonTokenType.EndArray:
                    // 陣列之後還有東西會在這裡丟例外（同 JsonConvert.DeserializeObject）
                    if (reader.Read())
                        throw new UnexpectedShapeException();
                    return new Result(items, snapshots, segments, longDiffLines);
                default:
                    throw new UnexpectedShapeException();
            }
        }
    }

    private static AgentChatItem ReadItem(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, StringCache cache)
    {
        var item = new AgentChatItem();
        // 欄位照宣告的順序寫，下一個欄位多半就在上一個的後面：從那裡開始找
        var expected = 0;
        ulong seen = 0;
        while (true)
        {
            Next(ref reader);
            if (reader.TokenType == JsonTokenType.EndObject)
                return item;
            var index = Find(ref reader, expected);
            if (index < 0)
            {
                // 不認得的欄位略過（之後的版本新增的）；只有大小寫不同的，Newtonsoft 會認，交給它
                var name = reader.GetString();
                foreach (var field in Fields)
                {
                    if (string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase))
                        throw new UnexpectedShapeException();
                }
                Next(ref reader);
                reader.Skip();
                continue;
            }
            // 同一個欄位出現兩次：清單會接在一起、其他的後面蓋前面，交給 Newtonsoft
            if ((seen & (1UL << index)) != 0)
                throw new UnexpectedShapeException();
            seen |= 1UL << index;
            expected = index + 1;
            Next(ref reader);
            // null 一律略過、保留預設值（NullValueHandling.Ignore）
            if (reader.TokenType != JsonTokenType.Null)
                Fields[index].Read(ref reader, json, item, cache);
        }
    }

    private static int Find(ref Utf8JsonReader reader, int expected)
    {
        for (var i = 0; i < Fields.Length; i++)
        {
            var index = expected + i;
            if (index >= Fields.Length)
                index -= Fields.Length;
            if (reader.ValueTextEquals(Fields[index].Utf8Name))
                return index;
        }
        return -1;
    }

    private static void Next(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
            throw new UnexpectedShapeException();
    }

    private static string ReadString(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.String ? reader.GetString()! : throw new UnexpectedShapeException();

    private static string? ReadStringOrNull(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.Null ? null : ReadString(ref reader);

    /// <summary>
    /// 一段裡重複出現的短字串共用同一個物件（工具名稱、種類、差異行的記號：八萬個項目、七十幾萬行差異，內容只有十幾種）。
    /// 每一段一個（不跨執行緒）
    /// </summary>
    private sealed class StringCache
    {
        private const int MaxBytes = 48;

        private readonly string?[] slots = new string?[64];

        public string? Get(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType != JsonTokenType.String)
                throw new UnexpectedShapeException();
            var bytes = reader.ValueSpan;
            if (reader.HasValueSequence || bytes.Length is 0 or > MaxBytes)
                return reader.GetString();
            var slot = (bytes[0] * 31 + bytes[^1] * 7 + bytes.Length) & (slots.Length - 1);
            if (slots[slot] is { } known && reader.ValueTextEquals(known))
                return known;
            return slots[slot] = reader.GetString();
        }
    }

    // ───────────────────────────── 欄位 ─────────────────────────────

    private abstract class Field(string name)
    {
        public string Name { get; } = name;

        public byte[] Utf8Name { get; } = Encoding.UTF8.GetBytes(name);

        /// <summary>讀這個欄位的值（<paramref name="reader"/> 停在值的第一個 token，不是 null）</summary>
        public abstract void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache);
    }

    private sealed class StringField(PropertyInfo property, bool repeating) : Field(property.Name)
    {
        private readonly Action<AgentChatItem, string?> set = Setter<string?>(property);

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
            => set(item, repeating ? cache.Get(ref reader) : ReadString(ref reader));
    }

    private sealed class BoolField(PropertyInfo property) : Field(property.Name)
    {
        private readonly Action<AgentChatItem, bool> set = Setter<bool>(property);

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
            => set(item, reader.TokenType switch
            {
                JsonTokenType.True => true,
                JsonTokenType.False => false,
                _ => throw new UnexpectedShapeException(),
            });
    }

    private sealed class LongField(PropertyInfo property) : Field(property.Name)
    {
        private readonly Action<AgentChatItem, long?> set = Setter<long?>(property);

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
            => set(item, reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var value) ? value : throw new UnexpectedShapeException());
    }

    private sealed class DateTimeField(PropertyInfo property) : Field(property.Name)
    {
        /// <summary>yyyy-MM-ddTHH:mm:ss 加時區（Z 或 +08:00）的長度；秒的小數最多 7 位</summary>
        private const int MinLength = 20, MaxLength = 33;

        private readonly Action<AgentChatItem, DateTime> set = Setter<DateTime>(property);

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
        {
            if (reader.TokenType != JsonTokenType.String || reader.ValueIsEscaped || reader.ValueSpan is not { Length: >= MinLength and <= MaxLength } text)
                throw new UnexpectedShapeException();
            // 一定要帶時區：沒帶的兩邊解讀不同
            if (text[^1] != (byte)'Z' && (text[^3] != (byte)':' || text[^6] is not ((byte)'+' or (byte)'-')))
                throw new UnexpectedShapeException();
            if (!reader.TryGetDateTimeOffset(out var value))
                throw new UnexpectedShapeException();
            // 同 Newtonsoft（DateTimeZoneHandling.Local）：先換成 UTC 再轉本機時間
            set(item, value.UtcDateTime.ToLocalTime());
        }
    }

    private sealed class EnumField<T>(PropertyInfo property) : Field(property.Name) where T : struct, Enum
    {
        private readonly Action<AgentChatItem, T> set = Setter<T>(property);

        private readonly (byte[] Name, T Value)[] names = Enum.GetValues<T>().Select(v => (Encoding.UTF8.GetBytes(v.ToString()), v)).ToArray();

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                foreach (var (name, value) in names)
                {
                    if (!reader.ValueTextEquals(name))
                        continue;
                    set(item, value);
                    return;
                }
            }
            throw new UnexpectedShapeException();
        }
    }

    private sealed class StringListField(PropertyInfo property) : Field(property.Name)
    {
        private readonly Func<AgentChatItem, List<string>?> get = Getter<List<string>?>(property);
        private readonly Action<AgentChatItem, List<string>?> set = Setter<List<string>?>(property);

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new UnexpectedShapeException();
            var list = get(item);
            if (list is null)
                set(item, list = new List<string>());
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndArray)
                    return;
                list.Add(ReadStringOrNull(ref reader)!);
            }
        }
    }

    private sealed class StringMapField(PropertyInfo property) : Field(property.Name)
    {
        private readonly Func<AgentChatItem, Dictionary<string, string>?> get = Getter<Dictionary<string, string>?>(property);
        private readonly Action<AgentChatItem, Dictionary<string, string>?> set = Setter<Dictionary<string, string>?>(property);

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new UnexpectedShapeException();
            var map = get(item);
            if (map is null)
                set(item, map = new Dictionary<string, string>());
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                    return;
                var key = reader.GetString()!;
                Next(ref reader);
                map[key] = ReadStringOrNull(ref reader)!;
            }
        }
    }

    /// <summary>差異行（<see cref="AgentDiffLine"/>：T、S 兩個字串）：最多的一種，八萬個項目的紀錄有七十幾萬行</summary>
    private sealed class DiffField(PropertyInfo property) : Field(property.Name)
    {
        private readonly Func<AgentChatItem, List<AgentDiffLine>?> get = Getter<List<AgentDiffLine>?>(property);
        private readonly Action<AgentChatItem, List<AgentDiffLine>?> set = Setter<List<AgentDiffLine>?>(property);

        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new UnexpectedShapeException();
            var list = get(item);
            if (list is null)
                set(item, list = new List<AgentDiffLine>());
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndArray)
                    return;
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new UnexpectedShapeException();
                Next(ref reader);
                if (reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("T"u8))
                    throw new UnexpectedShapeException();
                Next(ref reader);
                var mark = cache.Get(ref reader);
                Next(ref reader);
                if (reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("S"u8))
                    throw new UnexpectedShapeException();
                Next(ref reader);
                var text = ReadStringOrNull(ref reader);
                Next(ref reader);
                if (reader.TokenType != JsonTokenType.EndObject)
                    throw new UnexpectedShapeException();
                list.Add(new AgentDiffLine(mark!, text!));
            }
        }
    }

    /// <summary>
    /// 其他的（附件、問卷、答案、計畫步驟、媒體參照、掛了自己的轉換器的…）：很少出現，把這一個值交給 Newtonsoft 填進項目，規則完全照它。
    /// 沒有內容的（[]、{}）而欄位本來就有空的清單時不必
    /// </summary>
    private sealed class OtherField(PropertyInfo property, bool hasDefault) : Field(property.Name)
    {
        public override void Read(ref Utf8JsonReader reader, ReadOnlySpan<byte> json, AgentChatItem item, StringCache cache)
        {
            var start = (int)reader.TokenStartIndex;
            var type = reader.TokenType;
            if (type is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                var depth = reader.CurrentDepth;
                Next(ref reader);
                if (reader.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject)
                {
                    if (hasDefault)
                        return;
                }
                else
                {
                    while (reader.CurrentDepth > depth || reader.TokenType is not (JsonTokenType.EndArray or JsonTokenType.EndObject))
                        Next(ref reader);
                }
            }
            var raw = StrictUtf8.GetString(json[start..(int)reader.BytesConsumed]);
            JsonConvert.PopulateObject($"{{\"{Name}\":{raw}}}", item, JsonFile.Settings);
        }
    }

    /// <summary>要讀的欄位：照宣告的順序（Newtonsoft 寫的順序）；<c>JsonIgnore</c> 的不算（出現在檔裡當成不認得的略過，同 Newtonsoft）</summary>
    private static Field[] BuildFields()
    {
        var sample = new AgentChatItem();
        var fields = typeof(AgentChatItem).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p is { CanRead: true, CanWrite: true } && p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(p => Create(p, p.GetValue(sample) is not null))
            .ToArray();
        // 重複欄位以 64 個位元記（ReadItem）
        return fields.Length <= 64 ? fields : throw new InvalidOperationException("AgentChatItem 的欄位超過 64 個：ItemsJsonReader.ReadItem 的 seen 要換大的");
    }

    private static Field Create(PropertyInfo property, bool hasDefault)
    {
        var type = property.PropertyType;
        // 欄位自己掛了轉換器或 JsonProperty（改名、必填…）：規則只有 Newtonsoft 知道。改了名字的在快的這條路會當成不認得，所以直接擋下
        if (property.GetCustomAttribute<JsonPropertyAttribute>() is not null)
            throw new InvalidOperationException($"AgentChatItem.{property.Name} 掛了 JsonProperty：ItemsJsonReader 還不認得");
        if (property.GetCustomAttribute<JsonConverterAttribute>() is not null)
            return new OtherField(property, hasDefault);
        if (type == typeof(string))
            return new StringField(property, Repeating.Contains(property.Name));
        if (type == typeof(bool))
            return new BoolField(property);
        if (type == typeof(long?))
            return new LongField(property);
        if (type == typeof(DateTime))
            return new DateTimeField(property);
        if (type.IsEnum && type.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType == typeof(Newtonsoft.Json.Converters.StringEnumConverter))
            return (Field)Activator.CreateInstance(typeof(EnumField<>).MakeGenericType(type), property)!;
        if (type == typeof(List<string>))
            return new StringListField(property);
        if (type == typeof(List<AgentDiffLine>))
            return new DiffField(property);
        if (type == typeof(Dictionary<string, string>))
            return new StringMapField(property);
        return new OtherField(property, hasDefault);
    }

    private static Action<AgentChatItem, T> Setter<T>(PropertyInfo property) => property.GetSetMethod()!.CreateDelegate<Action<AgentChatItem, T>>();

    private static Func<AgentChatItem, T> Getter<T>(PropertyInfo property) => property.GetGetMethod()!.CreateDelegate<Func<AgentChatItem, T>>();
}
