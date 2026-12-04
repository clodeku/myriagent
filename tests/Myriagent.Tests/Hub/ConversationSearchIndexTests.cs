using System.Text;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 對話搜尋的索引（<see cref="ConversationSearchIndex"/>）：要讀的紀錄檔幾個同時讀、快取存成檔（app 重開後只重讀變了的）、
/// 載入過的對話在快取裡的那一份留著、刪除的對話從快取與索引檔拿掉、索引檔壞了照樣能搜
/// </summary>
public sealed class ConversationSearchIndexTests : IDisposable
{
    private readonly TempDirectory temp = new("search-index");

    public void Dispose() => temp.Dispose();

    private ConversationSearchIndex.Source Seed(string id, string text, string? title = null)
    {
        var path = temp.WriteFile(Path.Combine("conversations", id, "items.json"),
            $$"""[{"Kind":"User","Text":"{{text}}"},{"Kind":"Tool","Text":"","Output":"工具輸出 {{text}}"}]""");
        return new ConversationSearchIndex.Source(id, title ?? "標題 " + id, null, path);
    }

    private string IndexFile => temp.Combine("cache", "search-index.bin");

    private static List<string> Ids(ConversationSearchIndex index, IReadOnlyList<ConversationSearchIndex.Source> sources, string query)
        => index.Search(sources, ConversationSearchRules.Terms(query), CancellationToken.None).Select(h => h.ConversationId).ToList();

    [Fact]
    public void 很多紀錄檔同時讀_結果照清單的順序_各讀一次()
    {
        var sources = Enumerable.Range(0, 60).Select(k => Seed("c" + k.ToString("D2"), k % 3 == 0 ? "有關鍵字 " + k : "沒有 " + k)).ToList();
        var index = new ConversationSearchIndex();

        Ids(index, sources, "關鍵字").Should().Equal(sources.Where((_, k) => k % 3 == 0).Select(s => s.ConversationId));
        index.FileReads.Should().Be(60);
        Ids(index, sources, "沒有").Should().HaveCount(40);
        index.FileReads.Should().Be(60, "沒變的檔不重讀");
    }

    [Fact]
    public void 存成索引檔_重開後不必重讀_變了的那個才讀()
    {
        var sources = new[] { Seed("a", "蘋果的內容"), Seed("b", "香蕉的內容"), Seed("c", "橘子的內容") };
        var first = new ConversationSearchIndex();
        first.AttachFile(IndexFile);
        Ids(first, sources, "香蕉").Should().Equal("b");
        File.Exists(IndexFile).Should().BeFalse("搜尋本身不寫檔：回覆之後才由中樞在背景寫");
        first.SaveIfDirty();
        first.FileSaves.Should().Be(1);
        first.SaveIfDirty();
        first.FileSaves.Should().Be(1, "沒有變化不重寫");

        // app 重開：新的索引載入那個檔
        var second = new ConversationSearchIndex();
        second.AttachFile(IndexFile);
        Ids(second, sources, "內容").Should().Equal("a", "b", "c");
        second.FileReads.Should().Be(0, "修改時間與大小都沒變的不讀紀錄檔");
        second.SaveIfDirty();
        second.FileSaves.Should().Be(0);

        // 其中一個變了（內容與大小都不同）
        sources[1] = Seed("b", "香蕉換成了芭樂，而且變長");
        Ids(second, sources, "芭樂").Should().Equal("b");
        second.FileReads.Should().Be(1, "只重讀變了的那個");
        Ids(second, sources, "香蕉換成").Should().Equal("b");
        Ids(second, sources, "香蕉的內容").Should().BeEmpty("舊的內文不留");
        second.SaveIfDirty();
        second.FileSaves.Should().Be(1);
    }

    [Fact]
    public void 載入過的對話_快取裡的那一份留著_之後沒載入時不必重讀()
    {
        var a = Seed("a", "檔案裡的內容");
        var index = new ConversationSearchIndex();
        Ids(index, [a], "檔案裡").Should().Equal("a");
        index.FileReads.Should().Be(1);

        // 開了這個對話：用記憶體裡的（比檔案新），不讀檔；快取的那一份不丟
        var loaded = a with { Texts = ["記憶體裡比較新的內容"], ItemsPath = null };
        Ids(index, [loaded], "比較新").Should().Equal("a");
        Ids(index, [loaded], "檔案裡").Should().BeEmpty("載入過的只看記憶體裡的");
        index.CachedCount.Should().Be(1);

        // 之後又是沒載入的（app 重開）：檔沒變，不必重讀
        Ids(index, [a], "檔案裡").Should().Equal("a");
        index.FileReads.Should().Be(1);
    }

    [Fact]
    public async Task 刪除的對話_快取與索引檔都不留它的內文()
    {
        var sources = new List<ConversationSearchIndex.Source> { Seed("a", "要留下的內容"), Seed("b", "要刪掉的祕密內容") };
        var first = new ConversationSearchIndex();
        first.AttachFile(IndexFile);
        Ids(first, sources, "內容").Should().HaveCount(2);
        first.SaveIfDirty();
        Encoding.UTF8.GetString(File.ReadAllBytes(IndexFile)).Should().Contain("要刪掉的祕密內容");

        // app 重開之後還沒搜尋過（索引檔還沒載入）就刪除：照樣要從檔裡拿掉
        var second = new ConversationSearchIndex();
        second.AttachFile(IndexFile);
        await second.Forget("b");
        var bytes = Encoding.UTF8.GetString(File.ReadAllBytes(IndexFile));
        bytes.Should().NotContain("要刪掉的祕密內容").And.Contain("要留下的內容");
        second.CachedCount.Should().Be(1);

        // 清單裡沒有的對話（別的路徑刪掉的）搜尋之後也丟掉，下次存檔就不在了
        sources.RemoveAt(0);
        Ids(second, sources, "內容").Should().Equal("b");
        second.SaveIfDirty();
        Encoding.UTF8.GetString(File.ReadAllBytes(IndexFile)).Should().NotContain("要留下的內容");
    }

    [Fact]
    public async Task 搜尋讀檔途中刪除的對話_讀完不放回快取_還原之後的搜尋照常快取()
    {
        var a = Seed("a", "刪除時正在讀的內容");
        var info = new FileInfo(a.ItemsPath!);
        var index = new ConversationSearchIndex();
        index.AttachFile(IndexFile);

        // 搜尋開始（記下 epoch）之後、讀完之前，對話被刪除
        var epoch = index.ForgetEpoch;
        await index.Forget("a");
        index.Read("a", a.ItemsPath!, info.LastWriteTimeUtc.Ticks, info.Length, epoch).Should().Equal(["刪除時正在讀的內容"], "這次的結果照樣用讀到的");
        index.CachedCount.Should().Be(0, "剛刪掉的不放回快取");
        index.SaveIfDirty();
        if (File.Exists(IndexFile))
            Encoding.UTF8.GetString(File.ReadAllBytes(IndexFile)).Should().NotContain("刪除時正在讀的內容");

        // 從回收區還原（同一個 id 又在清單裡）：之後才開始的搜尋照常快取
        Ids(index, [a], "正在讀").Should().Equal("a");
        index.CachedCount.Should().Be(1);
        var reads = index.FileReads;
        Ids(index, [a], "正在讀").Should().Equal("a");
        index.FileReads.Should().Be(reads);
    }

    [Fact]
    public async Task 沒接索引檔_只在記憶體_Forget照樣清掉()
    {
        var a = Seed("a", "內容");
        var index = new ConversationSearchIndex();
        Ids(index, [a], "內容").Should().Equal("a");
        index.SaveIfDirty();
        index.FileSaves.Should().Be(0);
        Directory.Exists(temp.Combine("cache")).Should().BeFalse();
        await index.Forget("a");
        index.CachedCount.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void 索引檔壞了_當成沒有_照常讀紀錄檔並存新的蓋掉(int kind)
    {
        // 空的檔、不是索引檔的內容、開頭對但筆數大得離譜
        byte[] content = kind switch
        {
            0 => [],
            1 => Encoding.UTF8.GetBytes("不是索引檔的內容，長一點長一點長一點"),
            _ => [0x43, 0x53, 0x49, 0x31, 0xFF, 0xFF, 0xFF, 0x7F],
        };
        Directory.CreateDirectory(Path.GetDirectoryName(IndexFile)!);
        File.WriteAllBytes(IndexFile, content);
        var a = Seed("a", "還是找得到");
        var index = new ConversationSearchIndex();
        index.AttachFile(IndexFile);

        Ids(index, [a], "找得到").Should().Equal("a");
        index.FileReads.Should().Be(1);
        index.SaveIfDirty();

        var reopened = new ConversationSearchIndex();
        reopened.AttachFile(IndexFile);
        Ids(reopened, [a], "找得到").Should().Equal("a");
        reopened.FileReads.Should().Be(0, "新存的索引檔讀得懂");
    }

    [Fact]
    public void 索引檔截斷在一半_不留半份()
    {
        var sources = new[] { Seed("a", "第一個對話的內容"), Seed("b", "第二個對話的內容") };
        var first = new ConversationSearchIndex();
        first.AttachFile(IndexFile);
        Ids(first, sources, "內容").Should().HaveCount(2);
        first.SaveIfDirty();
        var bytes = File.ReadAllBytes(IndexFile);
        File.WriteAllBytes(IndexFile, bytes[..(bytes.Length - 10)]);

        var second = new ConversationSearchIndex();
        second.AttachFile(IndexFile);
        Ids(second, sources, "內容").Should().HaveCount(2);
        second.FileReads.Should().Be(2, "截斷的索引檔整份不用，兩個紀錄檔都重讀");
    }

    [Fact]
    public void 取消_丟例外_之後照常搜()
    {
        var sources = Enumerable.Range(0, 8).Select(k => Seed("c" + k, "內容 " + k)).ToList();
        var index = new ConversationSearchIndex();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => index.Search(sources, ConversationSearchRules.Terms("內容"), cts.Token);

        act.Should().Throw<OperationCanceledException>();
        Ids(index, sources, "內容").Should().HaveCount(8);
    }
}
