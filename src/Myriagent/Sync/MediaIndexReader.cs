using System.Text;
using System.Text.Json;
using Myriagent.Agents;
using Myriagent.Core;
using Newtonsoft.Json;
using JsonSerializer = Newtonsoft.Json.JsonSerializer;

namespace Myriagent.Sync;

/// <summary>
/// 沒載入的對話：從 items.json 讀出「哪個項目有哪些附件與媒體」（<see cref="LocalMediaResolver"/> 替遠端找圖片影片在哪裡）。
/// <para>
/// 2026-12-23 實機：手機打開一個很久沒看的大對話（幾百 MB），二十幾張圖全部破圖。閒置的紀錄 12-17 起會從記憶體放掉，
/// 遠端要圖時就得重讀整份檔；原本交給 Newtonsoft 反序列化，用不到的欄位也一個字一個字解析，一次要好幾秒，電腦滿載時超過
/// 伺服器等首位元組的 15 秒。現在直接掃 UTF-8 的位元組、切成幾段同時掃
/// （<see cref="ItemsJsonReader.ReadBlocks"/>），只有真的帶附件的那幾個值才交給 Newtonsoft。
/// </para>
/// 形狀和 app 自己寫的有任何不一樣就整份改用原本的讀法（<see cref="ReadSlow"/>），結果相同
/// </summary>
internal static class MediaIndexReader
{
    private const int SlowReadBufferBytes = 64 * 1024;

    private static readonly JsonSerializer IndexSerializer = CreateIndexSerializer();

    private static int slowReads;

    /// <summary>有幾次改用原本的讀法（測試與基準用：正常的檔應該是 0）</summary>
    internal static int SlowReads => Volatile.Read(ref slowReads);

    /// <summary>
    /// 項目 id → 附件、媒體路徑與留下的副本；沒有附件也沒有媒體的項目不放（<see cref="MediaServerRules.Resolve"/> 對它們和對不在的一樣回 null）。
    /// 讀不到、損毀丟 IOException、JsonException
    /// </summary>
    public static Dictionary<string, AgentChatItem> Read(string path)
    {
        // 很大的紀錄另有尾段檔：讀接起來的內容（ItemsJsonTail）。一次讀一大段，不要 FileStream 再緩衝一次
        using var stream = ItemsJsonTail.OpenRead(path, 1);
        try
        {
            return ReadFast(stream);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or Newtonsoft.Json.JsonException or ItemsJsonReader.UnexpectedShapeException
                                       or InvalidOperationException or DecoderFallbackException)
        {
            Interlocked.Increment(ref slowReads);
            stream.Position = 0;
            return ReadSlow(stream);
        }
    }

    /// <summary>快的讀法：每個項目要的四個欄位各最多出現一次，其他欄位不看內容（照樣檢查整份是合格的 JSON）</summary>
    internal static Dictionary<string, AgentChatItem> ReadFast(Stream stream)
    {
        var map = new Dictionary<string, AgentChatItem>(StringComparer.Ordinal);
        foreach (var part in ItemsJsonReader.ReadBlocks(stream, static (json, _) => Parse(json)))
        {
            foreach (var item in part)
                map[item.Id] = item;
        }
        return map;
    }

    /// <summary>一段：回帶附件或媒體的項目，照檔案的順序</summary>
    private static List<AgentChatItem> Parse(ReadOnlySpan<byte> json)
    {
        var items = new List<AgentChatItem>();
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new ItemsJsonReader.UnexpectedShapeException();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.StartObject)
            {
                if (ReadItem(ref reader, json) is { } item)
                    items.Add(item);
            }
            else if (reader.TokenType != JsonTokenType.Null)
                throw new ItemsJsonReader.UnexpectedShapeException();
        }
        // 陣列之後還有東西會在這裡丟例外（同原本的讀法）
        if (reader.Read())
            throw new ItemsJsonReader.UnexpectedShapeException();
        return items;
    }

    private static AgentChatItem? ReadItem(ref Utf8JsonReader reader, ReadOnlySpan<byte> json)
    {
        string? id = null;
        List<AgentAttachment>? attachments = null;
        List<string>? mediaPaths = null;
        Dictionary<string, string>? keptMedia = null;
        var seen = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var field = FieldOf(ref reader);
            reader.Read();
            if (field == Field.Other)
            {
                reader.Skip();
                continue;
            }
            // 同一個欄位出現兩次：原本的讀法有自己的規則（清單接在一起、其他的後面蓋前面），交給它
            if ((seen & (1 << (int)field)) != 0)
                throw new ItemsJsonReader.UnexpectedShapeException();
            seen |= 1 << (int)field;
            if (reader.TokenType == JsonTokenType.Null)
                continue;
            switch (field)
            {
                case Field.Id:
                    id = StringOrNull(ref reader);
                    break;
                case Field.Attachments:
                {
                    var start = (int)reader.TokenStartIndex;
                    reader.Skip();
                    var value = json[start..(int)reader.BytesConsumed];
                    // 絕大多數的項目都是空的 []：不必交給 Newtonsoft
                    if (!value.SequenceEqual("[]"u8))
                        attachments = JsonConvert.DeserializeObject<List<AgentAttachment>>(Encoding.UTF8.GetString(value), JsonFile.Settings);
                    break;
                }
                case Field.MediaPaths:
                    mediaPaths = Strings(ref reader);
                    break;
                case Field.KeptMedia:
                    keptMedia = StringMap(ref reader);
                    break;
            }
        }
        return id is null ? null : Create(id, attachments, mediaPaths, keptMedia);
    }

    /// <summary>字串（或 null）的陣列。直接讀：大的紀錄有兩萬多個帶媒體的項目，每個都經 Newtonsoft 要多花一秒</summary>
    private static List<string>? Strings(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new ItemsJsonReader.UnexpectedShapeException();
        List<string>? list = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            (list ??= new()).Add(StringOrNull(ref reader)!);
        return list;
    }

    /// <summary>值是字串（或 null）的物件；同一個鍵出現兩次以後面的為準（同原本的讀法）</summary>
    private static Dictionary<string, string> StringMap(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new ItemsJsonReader.UnexpectedShapeException();
        var map = new Dictionary<string, string>();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var key = reader.GetString()!;
            reader.Read();
            map[key] = StringOrNull(ref reader)!;
        }
        return map;
    }

    private static string? StringOrNull(ref Utf8JsonReader reader)
        => reader.TokenType is JsonTokenType.String or JsonTokenType.Null ? reader.GetString() : throw new ItemsJsonReader.UnexpectedShapeException();

    private enum Field
    {
        Other,
        Id,
        Attachments,
        MediaPaths,
        KeptMedia,
    }

    /// <summary>app 寫的欄位名稱沒有跳脫、大小寫固定；原本的讀法名稱不分大小寫也認，那種檔交給它</summary>
    private static Field FieldOf(ref Utf8JsonReader reader)
    {
        if (reader.ValueIsEscaped)
            throw new ItemsJsonReader.UnexpectedShapeException();
        var name = reader.ValueSpan;
        var (field, expected) = name.Length switch
        {
            2 => (Field.Id, "Id"),
            9 => (Field.KeptMedia, "KeptMedia"),
            10 => (Field.MediaPaths, "MediaPaths"),
            11 => (Field.Attachments, "Attachments"),
            _ => (Field.Other, string.Empty),
        };
        if (field == Field.Other || !Ascii.EqualsIgnoreCase(name, expected))
            return Field.Other;
        if (!Ascii.Equals(name, expected))
            throw new ItemsJsonReader.UnexpectedShapeException();
        return field;
    }

    /// <summary>沒有附件也沒有媒體的項目回 null（不放進索引）</summary>
    private static AgentChatItem? Create(string id, List<AgentAttachment>? attachments, List<string>? mediaPaths, Dictionary<string, string>? keptMedia)
        => attachments is { Count: > 0 } || mediaPaths is { Count: > 0 }
            ? new AgentChatItem { Id = id, Attachments = attachments ?? [], MediaPaths = mediaPaths ?? [], KeptMedia = keptMedia }
            : null;

    /// <summary>原本的讀法：以串流反序列化成 <see cref="IndexEntry"/>（不建文字與工具輸出的物件，其他欄位略過；合併前審查 R1）</summary>
    internal static Dictionary<string, AgentChatItem> ReadSlow(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, SlowReadBufferBytes, leaveOpen: true);
        using var json = new JsonTextReader(reader);
        var map = new Dictionary<string, AgentChatItem>(StringComparer.Ordinal);
        foreach (var entry in IndexSerializer.Deserialize<List<IndexEntry>>(json) ?? [])
        {
            if (entry?.Id is { } id && Create(id, entry.Attachments, entry.MediaPaths, entry.KeptMedia) is { } item)
                map[id] = item;
        }
        return map;
    }

    /// <summary>存檔的設定（同 items.json 的 <see cref="JsonFile.Settings"/>）；和 JsonConvert.DeserializeObject 一樣檢查陣列之後沒有多餘的內容</summary>
    private static JsonSerializer CreateIndexSerializer()
    {
        var serializer = JsonSerializer.Create(JsonFile.Settings);
        serializer.CheckAdditionalContent = true;
        return serializer;
    }

    /// <summary>items.json 一個項目裡索引要的欄位（名稱同 <see cref="AgentChatItem"/>）</summary>
    private sealed class IndexEntry
    {
        public string? Id { get; set; }

        public List<AgentAttachment>? Attachments { get; set; }

        public List<string>? MediaPaths { get; set; }

        public Dictionary<string, string>? KeptMedia { get; set; }
    }
}
