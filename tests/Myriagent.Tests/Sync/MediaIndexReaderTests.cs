using System.Diagnostics;
using System.Text;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Sync;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json;
using Xunit.Abstractions;

namespace Myriagent.Tests.Sync;

/// <summary>
/// 沒載入的對話的媒體索引（<see cref="MediaIndexReader"/>）：快的讀法和原本的結果一樣、看不懂的形狀交給原本的讀法；
/// <c>MYRIAGENT_MEDIA_INDEX_BENCH=&lt;items.json&gt;</c> 對實機的檔唯讀比對並量時間
/// </summary>
public sealed class MediaIndexReaderTests(ITestOutputHelper output)
{
    private static MemoryStream Bytes(string json) => new(Encoding.UTF8.GetBytes(json));

    private static string Dump(Dictionary<string, AgentChatItem> map)
        => JsonConvert.SerializeObject(map.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { p.Key, p.Value.Id, p.Value.Attachments, p.Value.MediaPaths, p.Value.KeptMedia }));

    private static void ShouldMatchSlow(string json)
    {
        var fast = MediaIndexReader.ReadFast(Bytes(json));
        Dump(fast).Should().Be(Dump(MediaIndexReader.ReadSlow(Bytes(json))));
    }

    /// <summary>一份像樣的紀錄：各種欄位、跳脫的路徑、夠大、會切成好幾段同時掃</summary>
    private static List<AgentChatItem> Items(int seed, int count)
    {
        var random = new Random(seed);
        var items = new List<AgentChatItem>();
        for (var i = 0; i < count; i++)
        {
            var item = new AgentChatItem
            {
                Id = $"item-{i}",
                Kind = (AgentItemKind)random.Next(0, 5),
                Text = new string('字', random.Next(0, 4000)) + "\"跳脫\\\n",
                Output = random.Next(3) == 0 ? new string('o', random.Next(0, 60_000)) : null,
            };
            if (random.Next(3) == 0)
                item.MediaPaths = Enumerable.Range(0, random.Next(1, 40)).Select(n => $@"C:\repo\圖 {i}\shot-{n}.png").ToList();
            if (random.Next(4) == 0)
                item.Attachments = [new AgentAttachment { Id = $"att-{i}", FileName = "圖\"1\".png", StoredPath = $@"C:\x\{i}.png", Kind = AgentAttachmentKind.Image }];
            if (item.MediaPaths.Count > 0 && random.Next(2) == 0)
                item.KeptMedia = item.MediaPaths.ToDictionary(p => p, p => ".kept/" + Path.GetFileName(p));
            items.Add(item);
        }
        return items;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void 和原本的讀法結果相同_不用改用慢的(int seed)
    {
        using var dir = new TempDirectory("media-index");
        var path = Path.Combine(dir.Root, "items.json");
        JsonFile.Write(path, Items(seed, 1200));
        new FileInfo(path).Length.Should().BeGreaterThan(9 << 20, "要切成好幾段");

        using var stream = ItemsJsonTail.OpenRead(path, 1);
        var fast = MediaIndexReader.ReadFast(stream);
        stream.Position = 0;
        Dump(fast).Should().Be(Dump(MediaIndexReader.ReadSlow(stream)));
        fast.Should().NotBeEmpty();
    }

    [Fact]
    public void 單一個項目比一段大_照樣讀得到()
    {
        var item = new AgentChatItem { Id = "a", Output = new string('x', 6 << 20), MediaPaths = Enumerable.Range(0, 30_000).Select(n => $@"C:\repo\out\screenshot-{n}-abcdefghijklmnop.png").ToList() };
        var json = JsonConvert.SerializeObject(new[] { new AgentChatItem { Id = "0", MediaPaths = [@"C:\0.png"] }, item, new AgentChatItem { Id = "b", MediaPaths = [@"C:\b.png"] } }, JsonFile.Settings);

        var map = MediaIndexReader.ReadFast(Bytes(json));

        map["a"].MediaPaths.Should().HaveCount(30_000).And.EndWith(@"C:\repo\out\screenshot-29999-abcdefghijklmnop.png");
        map["b"].MediaPaths.Should().Equal(@"C:\b.png");
        map["0"].MediaPaths.Should().Equal(@"C:\0.png");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("""[{"Id":null,"MediaPaths":["a"]}]""")]
    [InlineData("""[{"MediaPaths":["a"]}]""")]
    [InlineData("""[{"Id":"a","MediaPaths":null,"Attachments":null,"KeptMedia":null}]""")]
    [InlineData("""[{"Id":"a","MediaPaths":["x"],"KeptMedia":{}}]""")]
    [InlineData("""[{"Id":"a","MediaPaths":["x",null],"Attachments":[ ]}]""")]
    [InlineData("""[{"Id":"a","MediaPaths":[ "C:\\圖\\\u0041\"1\".png" ],"KeptMedia":{ "C:\\a":"b", "C:\\a":"c", "d":null }}]""")]
    // 欄位的順序不同、巢狀的同名欄位不算
    [InlineData("""[{"Questions":[{"Id":"q","MediaPaths":["no"]}],"MediaPaths":["x"],"Id":"a"}]""")]
    // 同一個 id 兩次（app 不會寫出來）：有媒體的最後一個為準
    [InlineData("""[{"Id":"a","MediaPaths":["x"]},{"Id":"a","MediaPaths":["y"]}]""")]
    [InlineData("""[{"Id":"a","MediaPaths":["x"]},{"Id":"a","MediaPaths":[]}]""")]
    public void 各種合格的形狀和原本的讀法相同(string json) => ShouldMatchSlow(json);

    [Theory]
    [InlineData("""[{"id":"a","mediaPaths":["x"]}]""")]
    [InlineData("""[{"Id":"a","MediaPaths":["x"],"MediaPaths":["y"]}]""")]
    [InlineData("""[{"Id":5,"MediaPaths":["x"]}]""")]
    [InlineData("""[{"Id":"a","MediaPaths":["x",7]}]""")]
    [InlineData("""[{"Id":"a","Text":NaN,"MediaPaths":["x"]}]""")]
    [InlineData("""[{"Id":"a",/* 註解 */"MediaPaths":["x"]}]""")]
    public void 看不懂的形狀改用原本的讀法_結果照舊(string json)
    {
        FluentActions.Invoking(() => MediaIndexReader.ReadFast(Bytes(json))).Should().Throw<Exception>();
        using var dir = new TempDirectory("media-index");
        var path = Path.Combine(dir.Root, "items.json");
        File.WriteAllText(path, json);

        var map = MediaIndexReader.Read(path);

        Dump(map).Should().Be(Dump(MediaIndexReader.ReadSlow(Bytes(json))));
        map.Should().ContainKey(json.Contains("\"Id\":5", StringComparison.Ordinal) ? "5" : "a");
    }

    [Theory]
    [InlineData("""[{"Id":"a","MediaPaths":["x"]}""")]
    [InlineData("""[{"Id":"a","MediaPaths":{"x":1}}]""")]
    [InlineData("""{"Id":"a"}""")]
    public void 損毀的照原本丟Json例外(string json)
    {
        using var dir = new TempDirectory("media-index");
        var path = Path.Combine(dir.Root, "items.json");
        File.WriteAllText(path, json);

        FluentActions.Invoking(() => MediaIndexReader.Read(path)).Should().Throw<JsonException>();
    }

    [Fact]
    public void 實機的檔_新舊讀法比對與時間()
    {
        if (Environment.GetEnvironmentVariable("MYRIAGENT_MEDIA_INDEX_BENCH") is not { Length: > 0 } path)
            return;
        var slowBefore = MediaIndexReader.SlowReads;
        var clock = Stopwatch.StartNew();
        var fast = MediaIndexReader.Read(path);
        var fastMs = clock.ElapsedMilliseconds;
        clock.Restart();
        Dictionary<string, AgentChatItem> slow;
        using (var stream = ItemsJsonTail.OpenRead(path, 1))
            slow = MediaIndexReader.ReadSlow(stream);
        var slowMs = clock.ElapsedMilliseconds;
        clock.Restart();
        MediaIndexReader.Read(path);
        output.WriteLine($"{new FileInfo(path).Length / 1048576.0:0.0} MB、{fast.Count} 個帶媒體的項目：快 {fastMs} ms（第二次 {clock.ElapsedMilliseconds}）、原本 {slowMs} ms");
        MediaIndexReader.SlowReads.Should().Be(slowBefore, "單獨跑這一項時：app 自己寫的檔快的讀法一定看得懂");
        Dump(fast).Should().Be(Dump(slow));
    }
}
