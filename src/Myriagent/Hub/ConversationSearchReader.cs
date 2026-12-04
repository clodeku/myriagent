using System.Buffers;
using System.Text;
using System.Text.Json;
using Myriagent.Agents;
using Newtonsoft.Json;
using JsonSerializer = Newtonsoft.Json.JsonSerializer;

namespace Myriagent.Hub;

/// <summary>
/// 側欄的對話搜尋讀 items.json 的部分：只留搜得到的內文（<see cref="ConversationSearchRules.IsSearchable"/> 的種類、非空的 <c>Text</c>）。
/// <para>
/// 紀錄檔很大（2026-12-05 實機：325 個對話合計 1.4 GB、最大一個 365 MB），裡面九成以上是搜不到的東西（工具的輸出、渲染好的 HTML）。
/// 以前整份交給 Newtonsoft 反序列化，用不到的欄位也一個一個轉成字串，全部讀一遍要 3.7 秒的 CPU、配置幾 GB 的垃圾。
/// 現在先以 <see cref="Utf8JsonReader"/> 直接掃 UTF-8 的位元組：只把搜得到的那幾段 <c>Text</c> 轉成字串，其他的值只找到結尾就跳過。
/// 形狀和 app 自己寫出來的有任何不一樣（不是物件的陣列、<c>Kind</c>／<c>Text</c> 不是字串、重複的欄位、註解、NaN、BOM 以外的雜訊…）
/// 就整份改用原本的 Newtonsoft 讀法重讀一次（<see cref="ReadSlow"/>），結果和以前完全一樣——快的那條路只處理確定看得懂的。
/// </para>
/// 只讀：不經 <c>JsonFile.TryRead</c>（損毀時會把原檔改名），讀不到或損毀回 null
/// </summary>
internal static class ConversationSearchReader
{
    /// <summary>一開始的緩衝區；一個值（一段工具輸出）比它大時加倍</summary>
    private const int InitialBuffer = 1 << 20;

    /// <summary>緩衝區的上限：單一個值比這個還大時改用原本的讀法（一個字一個字串流，不必整個放進記憶體）</summary>
    private const int MaxBuffer = 1 << 29;

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>種類的名稱（UTF-8）→ 搜不搜得到：items.json 的 <c>Kind</c> 幾乎都是這幾個，比對位元組就好、不必轉成字串</summary>
    private static readonly (byte[] Name, bool Searchable)[] KnownKinds = Enum.GetValues<AgentItemKind>()
        .Select(kind => (Encoding.UTF8.GetBytes(kind.ToString()), ConversationSearchRules.IsSearchable(kind)))
        .ToArray();

    private static int slowReads;

    /// <summary>有幾次改用原本的讀法（測試與基準用：正常的檔應該是 0）</summary>
    internal static int SlowReads => Volatile.Read(ref slowReads);

    private sealed class UnexpectedShapeException : Exception;

    /// <summary>讀 items.json、只留搜得到的內文；讀不到或損毀回 null（不改名、不記錯誤：開對話時的讀取才處理）</summary>
    public static string[]? ReadTexts(string path)
    {
        try
        {
            // 中樞存檔是寫暫存檔再取代：讀的時候允許別人寫入與取代，不擋住存檔。自己有緩衝區，不要 FileStream 再緩衝一次
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            try
            {
                return ReadFast(stream);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or UnexpectedShapeException or InvalidOperationException or DecoderFallbackException)
            {
                Interlocked.Increment(ref slowReads);
                stream.Position = 0;
                return ReadSlow(stream);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 快的讀法：最外層是物件（或 null）的陣列，每個物件的 <c>Kind</c>、<c>Text</c> 是字串或 null、各最多出現一次；其他欄位不看內容。
    /// 不是這個形狀丟例外（<see cref="ReadTexts"/> 改用 <see cref="ReadSlow"/>）
    /// </summary>
    internal static string[] ReadFast(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = ArrayPool<byte>.Shared.Rent(InitialBuffer);
        try
        {
            var texts = new List<string>();
            var state = new JsonReaderState();
            var scan = new Scan();
            var (filled, final, first) = (0, false, true);
            while (true)
            {
                while (!final && filled < buffer.Length)
                {
                    var read = stream.Read(buffer, filled, buffer.Length - filled);
                    if (read == 0)
                        final = true;
                    else
                        filled += read;
                }
                // 開頭的 BOM（app 寫的沒有；手動存過的檔可能有）
                var start = first && filled >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
                first = false;
                var reader = new Utf8JsonReader(buffer.AsSpan(start, filled - start), final, state);
                while (reader.Read())
                    scan.Token(ref reader, texts);
                state = reader.CurrentState;
                if (final)
                    break;
                var consumed = start + (int)reader.BytesConsumed;
                var rest = filled - consumed;
                // 剩下的（還沒結束的那個值）佔了一半以上：換大一倍的，不然每次只多讀一點、同一個值重掃很多次
                if (rest > buffer.Length / 2)
                {
                    if (buffer.Length >= MaxBuffer)
                        throw new UnexpectedShapeException();
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, consumed, larger, 0, rest);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                else if (consumed > 0)
                    Buffer.BlockCopy(buffer, consumed, buffer, 0, rest);
                filled = rest;
            }
            if (!scan.Ended)
                throw new UnexpectedShapeException();
            return texts.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>掃到哪裡（跨緩衝區留著）：現在這個項目的種類搜不搜得到、內文、下一個值是哪個欄位的</summary>
    private struct Scan
    {
        private enum Field
        {
            Other,
            Kind,
            Text,
        }

        private Field pending;
        private bool started, seenKind, seenText, searchable;
        private string? text;

        /// <summary>最外層的陣列結束了</summary>
        public bool Ended { get; private set; }

        public void Token(ref Utf8JsonReader reader, List<string> texts)
        {
            var type = reader.TokenType;
            switch (reader.CurrentDepth)
            {
                case 0:
                    // 整份就是一個陣列
                    if (type == JsonTokenType.StartArray && !started)
                        started = true;
                    else if (type == JsonTokenType.EndArray && started && !Ended)
                        Ended = true;
                    else
                        throw new UnexpectedShapeException();
                    break;
                case 1:
                    // 陣列的元素：物件或 null
                    if (type == JsonTokenType.StartObject)
                        (pending, seenKind, seenText, searchable, text) = (Field.Other, false, false, false, null);
                    else if (type == JsonTokenType.EndObject)
                    {
                        if (searchable && !string.IsNullOrEmpty(text))
                            texts.Add(text);
                        text = null;
                    }
                    else if (type != JsonTokenType.Null)
                        throw new UnexpectedShapeException();
                    break;
                case 2:
                    // 項目的欄位：名稱，接著是值（巢狀的值只在開頭看一次，裡面的深度更深、不看）
                    if (type == JsonTokenType.PropertyName)
                    {
                        // app 寫的欄位名稱沒有跳脫、大小寫固定；原本的讀法（Newtonsoft）名稱不分大小寫也認，那種檔交給它
                        var name = reader.ValueSpan;
                        if (reader.ValueIsEscaped)
                            throw new UnexpectedShapeException();
                        pending = name.SequenceEqual("Kind"u8) ? Field.Kind : name.SequenceEqual("Text"u8) ? Field.Text : Field.Other;
                        if (pending == Field.Other && name.Length == 4 && (Ascii.EqualsIgnoreCase(name, "Kind"u8) || Ascii.EqualsIgnoreCase(name, "Text"u8)))
                            throw new UnexpectedShapeException();
                        break;
                    }
                    if (pending == Field.Kind)
                    {
                        if (seenKind || type is not (JsonTokenType.String or JsonTokenType.Null))
                            throw new UnexpectedShapeException();
                        seenKind = true;
                        searchable = type == JsonTokenType.String && IsSearchable(ref reader);
                    }
                    else if (pending == Field.Text)
                    {
                        if (seenText || type is not (JsonTokenType.String or JsonTokenType.Null))
                            throw new UnexpectedShapeException();
                        seenText = true;
                        // 種類已經知道搜不到的（工具、思考…）不必把內文轉成字串；Kind 寫在 Text 後面的（app 不會這樣寫）先留著
                        text = type == JsonTokenType.String && (searchable || !seenKind) ? reader.GetString() : null;
                    }
                    pending = Field.Other;
                    break;
            }
        }

        /// <summary>同原本的判斷：<c>Enum.TryParse</c>（分大小寫，數字的字串也收）＋有定義＋搜得到</summary>
        private static bool IsSearchable(ref Utf8JsonReader reader)
        {
            foreach (var (name, searchable) in KnownKinds)
            {
                if (reader.ValueTextEquals(name))
                    return searchable;
            }
            return Searchable(reader.GetString());
        }
    }

    private static bool Searchable(string? kind)
        => Enum.TryParse<AgentItemKind>(kind, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed) && ConversationSearchRules.IsSearchable(parsed);

    /// <summary>原本的讀法（Newtonsoft 反序列化成只有兩個欄位的型別）：慢，但 app 寫過的各種形狀它都讀過。最外層是 null 回 null</summary>
    internal static string[]? ReadSlow(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16, leaveOpen: true);
        // 時間欄位不解析成 DateTime（只要種類與文字）
        using var json = new JsonTextReader(reader) { DateParseHandling = DateParseHandling.None };
        var items = JsonSerializer.CreateDefault().Deserialize<List<SearchItem>>(json);
        if (items is null)
            return null;
        var texts = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (item is not null && !string.IsNullOrEmpty(item.Text) && Searchable(item.Kind))
                texts.Add(item.Text);
        }
        return texts.ToArray();
    }

    /// <summary>items.json 裡搜尋要的兩個欄位（其他欄位略過；種類以字串讀，不認得的種類不算內文、也不讓整份讀不了）</summary>
    private sealed class SearchItem
    {
        [JsonProperty("Kind")]
        public string? Kind { get; set; }

        [JsonProperty("Text")]
        public string? Text { get; set; }
    }
}
