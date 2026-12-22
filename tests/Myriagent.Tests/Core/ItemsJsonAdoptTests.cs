using System.Text;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json;

namespace Myriagent.Tests.Core;

/// <summary>
/// 剛讀進來的紀錄接著磁碟上那一份存（<see cref="ItemsJsonLayout.Adopt"/>、<see cref="ConversationStore.LoadForUse"/>）：
/// 第一次存檔就只寫變了的，寫出來一律和整份序列化逐位元組相同；檔案不是 app 寫的樣子、讀完之後被別的程式改過都照舊整檔寫
/// </summary>
public sealed class ItemsJsonAdoptTests : IDisposable
{
    private const string Id = "0123456789abcdef0123456789abcdef";

    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly ItemsTailOptions Always = new(MinBaseBytes: 1);
    private static readonly DateTime Clock = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Local);

    private readonly TempDirectory temp = new("items-adopt");
    private readonly ConversationStore store;
    private readonly string path;

    public ItemsJsonAdoptTests()
    {
        store = new ConversationStore(temp.Root);
        path = store.GetItemsPath(Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public void Dispose() => temp.Dispose();

    private static AgentChatItem New(int n, Random random)
    {
        var item = (n % 4) switch
        {
            0 => new AgentChatItem { Kind = AgentItemKind.User, Text = "第 " + n + " 則，\"引號\"、反斜線 \\、表情 😀" },
            1 => new AgentChatItem { Kind = AgentItemKind.Assistant, Text = new string('字', random.Next(0, 400)) + "\r\n  },\r\n  {" },
            2 => new AgentChatItem
            {
                Kind = AgentItemKind.Tool, ToolName = "Edit", Diff = Enumerable.Range(0, random.Next(1, 30)).Select(i => new AgentDiffLine(i % 2 == 0 ? "+" : "-", "一行 " + i)).ToList(),
            },
            _ => new AgentChatItem { Kind = AgentItemKind.User, Text = "附圖", Attachments = [new AgentAttachment { FileName = "a.png", StoredPath = @"C:\暫存\a.png" }] },
        };
        item.Id = "i" + n;
        item.CreatedAt = item.UpdatedAt = Clock.AddSeconds(n);
        return item;
    }

    private static List<AgentChatItem> Sample(int count)
    {
        var random = new Random(1222);
        return Enumerable.Range(0, count).Select(i => New(i, random)).ToList();
    }

    private static byte[] Full(IReadOnlyList<AgentChatItem?> items) => Utf8.GetBytes(JsonConvert.SerializeObject(items, JsonFile.Settings));

    private byte[] Merged()
    {
        using var stream = ItemsJsonTail.OpenRead(path);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private void Save(ItemsSaveCache cache, List<AgentChatItem> items)
    {
        cache.Layout.Tail = Always;
        ItemsJsonFile.Write(path, cache.Take(items), cache.Layout, createDirectory: false);
        Merged().Should().Equal(Full(items), "主檔接尾段和整份序列化逐位元組相同");
    }

    [Fact]
    public void 讀進來之後第一次存檔_只序列化變了的_主檔不動()
    {
        ItemsJsonFile.WriteFull(path, Sample(200));
        var main = File.ReadAllBytes(path);
        var loaded = store.LoadForUse(Id, saveCacheMinBytes: 1);
        loaded.Status.Should().Be(JsonReadStatus.Ok);
        loaded.LongDiffLines.Should().BeFalse();
        var cache = loaded.SaveCache!;
        cache.Should().NotBeNull();
        var items = loaded.Items;
        items[^1].Text = "改過";
        items.Add(new AgentChatItem { Id = "new", Kind = AgentItemKind.Assistant, Text = "新的", CreatedAt = Clock, UpdatedAt = Clock });

        Save(cache, items);
        cache.Layout.LastWriteWasTail.Should().BeTrue();
        cache.Layout.LastWrite.Fallback.Should().BeFalse();
        File.ReadAllBytes(path).Should().Equal(main);
    }

    /// <summary>讀進來、改一些、存、再讀……每一次都從磁碟重來（有時主檔、有時接著尾段檔），內容一直和整份序列化相同</summary>
    [Fact]
    public void 反覆讀與存_亂數改動_內容一直正確()
    {
        var random = new Random(20260101);
        var expected = Sample(60);
        ItemsJsonFile.WriteFull(path, expected);
        var next = expected.Count;
        var (tails, tailLoads) = (0, 0);
        for (var round = 0; round < 60; round++)
        {
            var loaded = store.LoadForUse(Id, saveCacheMinBytes: 1);
            Full(loaded.Items).Should().Equal(Full(expected), "第 {0} 回讀到的就是上一回存的", round);
            loaded.SaveCache.Should().NotBeNull("第 {0} 回", round);
            var (items, cache) = (loaded.Items, loaded.SaveCache!);
            tailLoads += cache.Layout.HasTail ? 1 : 0;
            for (var save = random.Next(1, 4); save > 0; save--)
            {
                for (var change = random.Next(0, 4); change > 0; change--)
                {
                    // 大多改後面的，偶爾改前面、刪一項
                    var at = random.Next(5) == 0 ? random.Next(items.Count) : items.Count - 1 - random.Next(Math.Min(6, items.Count));
                    if (random.Next(8) == 0 && items.Count > 20)
                        items.RemoveAt(at);
                    else
                        items[at].Text = "改 " + round + "/" + save + "/" + change;
                }
                for (var add = random.Next(0, 3); add > 0; add--)
                    items.Add(New(next++, random));
                Save(cache, items);
                cache.Layout.LastWrite.Fallback.Should().BeFalse("接手的位置與雜湊都對");
                tails += cache.Layout.LastWriteWasTail ? 1 : 0;
            }
            expected = items;
        }
        tails.Should().BeGreaterThan(20, "這個測試要真的走到只寫尾段");
        tailLoads.Should().BeGreaterThan(20, "也要真的從含尾段的紀錄接手");
    }

    [Fact]
    public void 讀完之後檔案被別的程式改過_不沿用_整檔寫()
    {
        ItemsJsonFile.WriteFull(path, Sample(80));
        var loaded = store.LoadForUse(Id, saveCacheMinBytes: 1);
        // 換成別的內容（大小與修改時間都不同）
        ItemsJsonFile.WriteFull(path, Sample(30));
        loaded.Items[^1].Text = "改過";
        Save(loaded.SaveCache!, loaded.Items);
        loaded.SaveCache!.Layout.LastWriteWasTail.Should().BeFalse();
        File.ReadAllBytes(path).Should().Equal(Full(loaded.Items));

        // 大小與修改時間都一樣、內容不同：複製時逐段核對雜湊發現
        var again = store.LoadForUse(Id, saveCacheMinBytes: 1);
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf("引號"u8);
        bytes[at] = "符號"u8[0];
        bytes[at + 1] = "符號"u8[1];
        bytes[at + 2] = "符號"u8[2];
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
        again.Items.RemoveAt(0);
        Save(again.SaveCache!, again.Items);
    }

    [Theory]
    [InlineData("compact")]
    [InlineData("spaces")]
    [InlineData("null")]
    [InlineData("empty")]
    [InlineData("trailing")]
    public void 不是app寫的樣子_讀得到內容_不接手(string shape)
    {
        var items = Sample(10);
        var text = Utf8.GetString(Full(items));
        text = shape switch
        {
            "compact" => JsonConvert.SerializeObject(items, new JsonSerializerSettings { NullValueHandling = JsonFile.Settings.NullValueHandling, Converters = JsonFile.Settings.Converters }),
            "spaces" => text.Replace("\r\n  {", "\r\n   {", StringComparison.Ordinal),
            "null" => text[..^3] + ",\r\n  null\r\n]",
            "empty" => "[]",
            _ => text + "\r\n",
        };
        File.WriteAllText(path, text, Utf8);
        var loaded = store.LoadForUse(Id, saveCacheMinBytes: 1);
        loaded.Status.Should().Be(JsonReadStatus.Ok);
        loaded.Items.Should().HaveCount(shape switch { "null" => 11, "empty" => 0, _ => 10 });
        loaded.SaveCache.Should().BeNull("位置和 app 寫的框對不上：第一次照舊整檔寫");
    }

    [Fact]
    public void 主檔不到門檻不準備_超過上限的差異行會說()
    {
        var items = Sample(10);
        items[2].Diff!.Add(new AgentDiffLine("+", new string('x', DiffRules.MaxLineChars + 1)));
        ItemsJsonFile.WriteFull(path, items);
        var loaded = store.LoadForUse(Id);
        loaded.SaveCache.Should().BeNull();
        loaded.LongDiffLines.Should().BeTrue();
        store.LoadForUse(Id, new FileInfo(path).Length + 1).SaveCache.Should().BeNull();
        store.LoadForUse(Id, new FileInfo(path).Length).SaveCache.Should().NotBeNull();
        store.LoadForUse("ffffffffffffffffffffffffffffffff", 1).Status.Should().Be(JsonReadStatus.Missing);
    }

    [Fact]
    public void 沒帶清單的項目共用空的清單_寫不進去也不會互相影響()
    {
        var a = new AgentChatItem { Id = "a" }.CloneForSave();
        var b = new AgentChatItem { Id = "b", MediaPaths = ["x"] }.CloneForSave();
        a.MediaPaths.Should().BeEmpty();
        b.MediaPaths.Should().Equal("x");
        var source = new AgentChatItem { Id = "c" };
        var clone = source.CloneForSave();
        source.MediaPaths.Add("之後才加的");
        clone.MediaPaths.Should().BeEmpty("快照不跟著變");
        new AgentChatItem { Id = "d" }.CloneForSave().MediaPaths.Should().BeEmpty();
    }
}
