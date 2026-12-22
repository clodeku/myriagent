using System.Diagnostics;
using System.Reflection;
using System.Text;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Newtonsoft.Json;
using Xunit.Abstractions;

namespace Myriagent.Tests.Core;

/// <summary>
/// 對話紀錄的快速讀法（<see cref="ItemsJsonReader"/>）：讀到的和 Newtonsoft 一模一樣，
/// 看不懂的形狀一律回 null（呼叫端照原本的讀法重讀）
/// </summary>
public sealed class ItemsJsonReaderTests(ITestOutputHelper output)
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private static List<AgentChatItem>? Fast(string json, int blockBytes = 4 << 20) => Fast(Utf8.GetBytes(json), blockBytes);

    private static List<AgentChatItem>? Fast(byte[] json, int blockBytes = 4 << 20)
    {
        using var stream = new MemoryStream(json);
        return ItemsJsonReader.TryRead(stream, blockBytes);
    }

    private static List<AgentChatItem> Slow(string json) => JsonConvert.DeserializeObject<List<AgentChatItem>>(json, JsonFile.Settings)!;

    private static string Dump(object? items) => JsonConvert.SerializeObject(items, JsonFile.Settings);

    /// <summary>逐項逐欄比：存檔的樣子相同之外，時間的種類、清單是不是 null、字典的內容也要一樣</summary>
    private static void ShouldMatch(List<AgentChatItem>? fast, List<AgentChatItem> slow)
    {
        fast.Should().NotBeNull();
        fast!.Count.Should().Be(slow.Count);
        for (var i = 0; i < slow.Count; i++)
        {
            if (slow[i] is null)
            {
                fast[i].Should().BeNull();
                continue;
            }
            foreach (var p in typeof(AgentChatItem).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var (a, b) = (p.GetValue(fast[i]), p.GetValue(slow[i]));
                if (b is DateTime time)
                    ((DateTime)a!).Should().Be(time).And.BeIn(time.Kind, "第 {0} 項的 {1}", i, p.Name);
                else if (b is null)
                    a.Should().BeNull("第 {0} 項的 {1}", i, p.Name);
                else
                    Dump(a).Should().Be(Dump(b), "第 {0} 項的 {1}", i, p.Name);
            }
        }
    }

    /// <summary>每個存檔的欄位都有內容的項目（以反射填：之後新增的欄位也會比到）</summary>
    private static AgentChatItem Filled(int n)
    {
        var item = new AgentChatItem();
        foreach (var p in typeof(AgentChatItem).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is null))
            p.SetValue(item, Value(p.PropertyType, p.Name, n));
        return item;
    }

    private static object? Value(Type type, string name, int n)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string))
            return $"{name} {n}：中文、\"引號\"、反斜線 \\ 、換行\r\n  }},\r\n  {{ 與 tab\t、表情 😀、分隔\u2028\u0085、控制字元\u0001";
        if (type == typeof(bool))
            return n % 2 == 0;
        if (type == typeof(long))
            return 9_000_000_000L + n;
        if (type == typeof(int))
            return n;
        if (type == typeof(double))
            return n + 0.25;
        if (type == typeof(DateTime))
            return new DateTime(2026, 12, 22, 9, 8, 7, DateTimeKind.Local).AddTicks(n * 1234567L);
        if (type.IsEnum)
            return Enum.GetValues(type).GetValue(n % Enum.GetValues(type).Length);
        if (type == typeof(List<AgentDiffLine>))
            return new List<AgentDiffLine> { new("+", "加的一行 " + n), new("-", "\t刪的"), new(" ", string.Empty) };
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            var list = (System.Collections.IList)Activator.CreateInstance(type)!;
            list.Add(Value(type.GetGenericArguments()[0], name, n));
            list.Add(Value(type.GetGenericArguments()[0], name, n + 1));
            return list;
        }
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            var map = (System.Collections.IDictionary)Activator.CreateInstance(type)!;
            map.Add("C:\\路徑\\" + n + ".png", Value(type.GetGenericArguments()[1], name, n));
            map.Add("另一個", Value(type.GetGenericArguments()[1], name, n + 1));
            return map;
        }
        var made = Activator.CreateInstance(type, nonPublic: true)!;
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is null))
            p.SetValue(made, Value(p.PropertyType, p.Name, n));
        return made;
    }

    private static List<AgentChatItem> Sample(int count)
    {
        var items = new List<AgentChatItem>();
        for (var i = 0; i < count; i++)
            items.Add(i % 3 == 0 ? Filled(i) : new AgentChatItem { Kind = AgentItemKind.Tool, ToolName = "執行指令", ToolKind = "bash", Output = new string('字', i * 7 % 900) });
        return items;
    }

    [Theory]
    [InlineData(4 << 20)]   // 一段
    [InlineData(4096)]      // 很多段同時解析，還有比一段大的項目
    [InlineData(64)]        // 每一段都放不下一個項目：緩衝區一直加倍
    public void 每個欄位都和Newtonsoft讀到的一樣_不管切成幾段(int blockBytes)
    {
        var json = Dump(Sample(120));
        var fast = Fast(json, blockBytes);
        ShouldMatch(fast, Slow(json));
        Dump(fast).Should().Be(json, "讀進來再存回去逐位元組相同");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[ null, {} ]")]
    [InlineData("[{\"Id\":\"a\",\"Kind\":\"User\",\"Text\":\"沒有縮排\"},{\"Id\":\"b\"}]")]
    [InlineData("[{\"Id\":\"a\",\"之後的欄位\":{\"x\":[1,2,{\"y\":null}]},\"Text\":\"t\",\"Other\":3.5}]")]          // 不認得的欄位略過
    [InlineData("[{\"Id\":null,\"Kind\":null,\"Text\":null,\"MediaPaths\":null,\"Diff\":null,\"CreatedAt\":null,\"Ord\":null}]")]  // null 保留預設值…時間不比
    [InlineData("[{\"Diff\":[],\"MediaRefs\":[],\"KeptMedia\":{},\"MediaPaths\":[null,\"a\"],\"Answers\":{\"q\":[]}}]")]            // 空的和 null 不同
    [InlineData("[{\"NoticeKind\":\"之後才有的種類\",\"Source\":\"之後才有的來源\",\"Risk\":\"Unknown9\"}]")]                          // 不認得的名稱讀成 null
    [InlineData("[{\"RequestKey\":\"不存檔的\",\"Seq\":5}]")]
    [InlineData("[{\"CreatedAt\":\"2026-07-01T01:02:03Z\",\"UpdatedAt\":\"2026-07-01T01:02:03.4567891-05:30\"}]")]
    [InlineData("[{\"Text\":\"跳脫 \\u4e2d\\ud83d\\ude00 \\/ \\b\\f\"}]")]
    public void 少見但合法的形狀也和Newtonsoft一樣(string json)
    {
        var fast = Fast(json);
        fast.Should().NotBeNull();
        var slow = Slow(json);
        // 預設值每次都不同（新的識別碼、現在的時間）：檔裡沒寫的不比
        for (var i = 0; i < slow.Count; i++)
        {
            if (slow[i] is null)
                continue;
            if (!json.Contains("\"Id\":\"", StringComparison.Ordinal) || fast![i].Id != slow[i].Id)
                fast![i].Id = slow[i].Id;
            if (!json.Contains("\"CreatedAt\":\"", StringComparison.Ordinal))
                fast![i].CreatedAt = slow[i].CreatedAt;
            if (!json.Contains("\"UpdatedAt\":\"", StringComparison.Ordinal))
                fast![i].UpdatedAt = slow[i].UpdatedAt;
        }
        ShouldMatch(fast, slow);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[{}")]
    [InlineData("[{}] []")]
    [InlineData("[1]")]
    [InlineData("[{\"kind\":\"User\"}]")]                              // 大小寫不同：Newtonsoft 會認
    [InlineData("[{\"Text\":\"a\",\"Text\":\"b\"}]")]                  // 重複
    [InlineData("[{\"Text\":5}]")]
    [InlineData("[{\"Kind\":\"user\"}]")]
    [InlineData("[{\"Kind\":\"之後才有的種類\"}]")]                    // 原本會被當成損毀：由原本的讀法決定
    [InlineData("[{\"Kind\":1}]")]
    [InlineData("[{\"CanAllowForSession\":\"true\"}]")]
    [InlineData("[{\"Ord\":1.5}]")]
    [InlineData("[{\"CreatedAt\":\"2026-07-01T01:02:03\"}]")]          // 沒帶時區
    [InlineData("[{\"CreatedAt\":\"2026/07/01 01:02\"}]")]
    [InlineData("[{\"Diff\":[{\"S\":\"x\",\"T\":\"+\"}]}]")]
    [InlineData("[{\"Diff\":[{\"T\":\"+\"}]}]")]
    [InlineData("[/* 註解 */{}]")]
    [InlineData("[{\"Text\":\"\\ud83d\"}]")]                           // 半個表情
    [InlineData("[{\"Attachments\":[{\"Kind\":\"沒有這種\"}]}]")]
    public void 看不懂的形狀交回原本的讀法(string json) => Fast(json).Should().BeNull();

    [Fact]
    public void 壞掉的UTF8與中間一段壞掉都交回原本的讀法()
    {
        var bytes = Utf8.GetBytes(Dump(Sample(60)));
        var at = bytes.AsSpan().IndexOf(Utf8.GetBytes("中文"));
        bytes[at] = 0xFF;
        Fast(bytes).Should().BeNull();
        Fast(bytes, 4096).Should().BeNull();

        var json = Dump(Sample(60));
        var middle = json.IndexOf("\r\n  },", json.Length / 2, StringComparison.Ordinal);
        Fast(json.Remove(middle + 4, 1), 4096).Should().BeNull("少了一個括號");
        Fast(json[..(json.Length / 2)], 4096).Should().BeNull("寫到一半的檔");
    }

    [Fact]
    public void 開頭有BOM_換行只有LF_也讀得到()
    {
        var json = Dump(Sample(60));
        var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Utf8.GetBytes(json)).ToArray();
        ShouldMatch(Fast(bom), Slow(json));
        ShouldMatch(Fast(bom, 4096), Slow(json));
        var lf = json.Replace("\r\n", "\n", StringComparison.Ordinal);
        ShouldMatch(Fast(lf, 4096), Slow(lf));
    }

    [Fact]
    public void 重複的短字串共用同一個物件()
    {
        var fast = Fast(Dump(Sample(30)))!;
        fast[1].ToolName.Should().BeSameAs(fast[2].ToolName);
        fast[0].Diff![0].T.Should().BeSameAs(fast[3].Diff![0].T);
    }

    /// <summary>
    /// 真的資料：新舊讀法逐檔比對與耗時（唯讀）。<c>MYRIAGENT_ITEMS_LOAD_BENCH=&lt;conversations 資料夾（用副本）&gt;</c>，
    /// <c>MYRIAGENT_ITEMS_LOAD_BENCH_MIN</c>＝只比幾 MB 以上的
    /// </summary>
    [Fact]
    public void 實機資料逐檔比對與耗時()
    {
        var root = Environment.GetEnvironmentVariable("MYRIAGENT_ITEMS_LOAD_BENCH");
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return;
        var min = double.TryParse(Environment.GetEnvironmentVariable("MYRIAGENT_ITEMS_LOAD_BENCH_MIN"), out var m) ? m : 0;
        var (different, totalFast, totalSlow, count, fallbacks) = (0, 0.0, 0.0, 0, 0);
        foreach (var path in Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "items.json")).Where(File.Exists)
                     .Where(p => new FileInfo(p).Length >= min * 1e6).OrderByDescending(p => new FileInfo(p).Length))
        {
            GC.Collect();
            var pause = GC.GetTotalPauseDuration();
            var sw = Stopwatch.StartNew();
            List<AgentChatItem>? fast;
            using (var stream = ItemsJsonTail.OpenRead(path, 1))
                fast = ItemsJsonReader.TryRead(stream);
            var fastMs = sw.Elapsed.TotalMilliseconds;
            fallbacks += fast is null ? 1 : 0;
            var fastPause = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
            GC.Collect();
            var memory = GC.GetTotalMemory(true);
            pause = GC.GetTotalPauseDuration();
            sw.Restart();
            List<AgentChatItem>? slow;
            using (var reader = new StreamReader(ItemsJsonTail.OpenRead(path), Utf8))
                slow = JsonConvert.DeserializeObject<List<AgentChatItem>>(reader.ReadToEnd(), JsonFile.Settings);
            var slowMs = sw.Elapsed.TotalMilliseconds;
            var slowPause = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
            (totalFast, totalSlow, count) = (totalFast + fastMs, totalSlow + slowMs, count + 1);
            if (fast is null || slow is null || Dump(fast) != Dump(slow))
            {
                different++;
                output.WriteLine($"  不一樣：{path}（新 {fast?.Count ?? -1} 項、舊 {slow?.Count ?? -1} 項）");
            }
            if (count <= 12)
                output.WriteLine($"{Path.GetFileName(Path.GetDirectoryName(path))![..8]} {new FileInfo(path).Length / 1e6,7:F1} MB {slow?.Count,6} 項  新 {fastMs,6:F0} ms（停頓 {fastPause:F0}）／舊 {slowMs,6:F0} ms（停頓 {slowPause:F0}）  舊的之前還活著 {memory / 1e6:F0} MB");
        }
        output.WriteLine($"{count} 個檔：新 {totalFast / 1000:F2} 秒、舊 {totalSlow / 1000:F2} 秒，內容不同 {different} 個，看不懂的 {fallbacks} 個");
        different.Should().Be(0);
    }

    /// <summary>
    /// 真的資料：載入之後在 UI 執行緒做的事各花多久（載入後的掃描、第一次與之後的存檔快照、第一次存檔）。
    /// <c>MYRIAGENT_ITEMS_SAVE_BENCH=&lt;某個對話資料夾的副本&gt;</c>（會寫那一份的 items.json：一定要用副本）
    /// </summary>
    [Fact]
    public void 實機資料載入後的存檔耗時()
    {
        var directory = Environment.GetEnvironmentVariable("MYRIAGENT_ITEMS_SAVE_BENCH");
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;
        var store = new ConversationStore(Path.GetDirectoryName(Path.GetFullPath(directory))!);
        var path = store.GetItemsPath(Path.GetFileName(directory));
        File.Exists(path).Should().BeTrue();
        LoadedItems loaded = null!;
        for (var i = 0; i < 3; i++)
        {
            Time("只讀", () => (loaded = store.LoadForUse(Path.GetFileName(directory))).Items.Count);
            Time("讀、連存檔快取一起準備", () => (loaded = store.LoadForUse(Path.GetFileName(directory), 1)).Items.Count);
        }
        var items = loaded.Items;
        output.WriteLine($"{items.Count} 項、差異 {items.Sum(i => i.Diff?.Count ?? 0)} 行、接手 {loaded.SaveCache is not null}");
        if (loaded.SaveCache is { } adopted)
        {
            adopted.Layout.Tail = new ItemsTailOptions();
            List<AgentChatItem> first = null!;
            items[^1].Text += "。";
            Time("接手：第一次取快照", () => (first = adopted.Take(items)).Count);
            var held = loaded.SaveCache!.Layout.BaseItems!;
            output.WriteLine($"前面沿用 {first.TakeWhile((x, n) => n < held.Length && ReferenceEquals(x, held[n])).Count()} 項、主檔 {held.Length} 項、已寫的尾段 {adopted.Layout.TailWrittenBytes}");
            Time("接手：第一次存檔（背景）", () => { ItemsJsonFile.Write(path, first, adopted.Layout, createDirectory: false); return adopted.Layout.LastWriteWasTail ? 1 : 0; });
        }
        Time("載入後：找超過上限的差異行", () => items.Count(i => DiffRules.HasLongLine(i.Diff)));
        Time("載入後：收尾與內文圖片", () => items.Count(i => ItemLoadRules.FinalizeOnLoad(i)) + items.Count(i => i.Kind == AgentItemKind.Assistant && i.Text is { } t && t.Contains("![", StringComparison.Ordinal)));
        var cache = new ItemsSaveCache();
        cache.Layout.Tail = new ItemsTailOptions();
        List<AgentChatItem> snapshot = null!;
        Time("第一次取快照", () => (snapshot = cache.Take(items)).Count);
        Time("第一次存檔（背景）", () => { ItemsJsonFile.Write(path, snapshot, cache.Layout, createDirectory: false); return 0; });
        for (var i = 0; i < 4; i++)
        {
            items[^1].Text += "。";
            Time("之後取快照", () => (snapshot = cache.Take(items)).Count);
            Time("之後存檔（背景）", () => { ItemsJsonFile.Write(path, snapshot, cache.Layout, createDirectory: false); return 0; });
        }

        foreach (var log in Directory.EnumerateFiles(AppPaths.LogDirectory, "*.log"))
            output.WriteLine(string.Join(Environment.NewLine, File.ReadLines(log).Where(l => l.Contains("整檔寫", StringComparison.Ordinal))));

        void Time(string what, Func<int> action)
        {
            GC.Collect();
            var pause = GC.GetTotalPauseDuration();
            var allocated = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            var n = action();
            output.WriteLine($"{what,-16} {sw.Elapsed.TotalMilliseconds,7:F1} ms（停頓 {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:F0}、配置 {(GC.GetTotalAllocatedBytes(true) - allocated) / 1e6:F0} MB）{n}");
        }
    }
}
