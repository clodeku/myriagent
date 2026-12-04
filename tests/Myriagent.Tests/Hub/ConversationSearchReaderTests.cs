using System.Text;
using Myriagent.Hub;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 對話搜尋讀 items.json 的兩條路（<see cref="ConversationSearchReader"/>）：快的那條（直接掃 UTF-8）只處理 app 自己寫出來的形狀，
/// 結果要和原本的 Newtonsoft 讀法一模一樣；形狀有任何不一樣就整份改用原本的讀法（<see cref="ConversationSearchReader.SlowReads"/> 加一）
/// </summary>
public sealed class ConversationSearchReaderTests : IDisposable
{
    private readonly TempDirectory temp = new("search-reader");

    public void Dispose() => temp.Dispose();

    private string File(string name, string json, bool bom = false)
    {
        var path = temp.Combine(name);
        System.IO.File.WriteAllBytes(path, [.. bom ? new byte[] { 0xEF, 0xBB, 0xBF } : [], .. new UTF8Encoding(false).GetBytes(json)]);
        return path;
    }

    private static string[]? Slow(string path)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(path);
            return ConversationSearchReader.ReadSlow(stream);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>快的讀法直接讀（不退回）；不是它看得懂的形狀時丟例外</summary>
    private static string[] Fast(string path)
    {
        using var stream = System.IO.File.OpenRead(path);
        return ConversationSearchReader.ReadFast(stream);
    }

    [Fact]
    public void app寫出來的形狀_快的讀法和原本的一樣_不退回()
    {
        var path = File("items.json", """
            [
              { "Id": "1", "Kind": "User", "Status": "Done", "Text": "第一則\n有換行、\"引號\"、\\ 反斜線與 😀", "Attachments": [], "Answers": {}, "Ord": 1 },
              { "Id": "2", "Kind": "Tool", "Text": "不算", "Output": "很長的輸出", "Input": { "Text": "巢狀的 Text 不看", "Kind": "User", "deep": [ { "Text": "也不看" } ] } },
              { "Id": "3", "Kind": "Assistant", "Text": "回覆 \u4e2d\u6587 跳脫", "MediaPaths": ["C:\\a.png"] },
              { "Id": "4", "Kind": "Thinking", "Text": "思考不算" },
              { "Id": "5", "Kind": "PlanApproval", "Text": "計畫內容" },
              { "Id": "6", "Kind": "Assistant", "Text": "" },
              { "Id": "7", "Kind": "Assistant", "Text": null },
              { "Id": "8", "Kind": "Assistant" },
              { "Id": "9", "Kind": "以後才有的種類", "Text": "不認得的種類不算" },
              { "Id": "10", "Kind": "0", "Text": "數字的字串照 Enum.TryParse（0＝User）" },
              { "Id": "11", "Kind": "user", "Text": "大小寫不對不算" },
              { "Id": "12", "Text": "Kind 寫在後面", "Kind": "User" },
              { "Id": "13", "Text": "Kind 寫在後面而且搜不到", "Kind": "Tool" },
              { "Id": "14", "Kind": null, "Text": "沒有種類" },
              null,
              {}
            ]
            """);
        var before = ConversationSearchReader.SlowReads;

        var fast = ConversationSearchReader.ReadTexts(path);

        fast.Should().Equal("第一則\n有換行、\"引號\"、\\ 反斜線與 😀", "回覆 中文 跳脫", "計畫內容", "數字的字串照 Enum.TryParse（0＝User）", "Kind 寫在後面");
        fast.Should().Equal(Slow(path));
        ConversationSearchReader.SlowReads.Should().Be(before, "看得懂的形狀不退回原本的讀法");
    }

    [Fact]
    public void 很大的值跨好幾個緩衝區_結果一樣()
    {
        // 緩衝區一開始 1 MB：一段 3 MB 的工具輸出（要換大的）、後面接著搜得到的內文，另有一段 2.5 MB 的回覆本身
        var big = new string('輸', 1_000_000);
        var reply = string.Concat(Enumerable.Repeat("很長的回覆\\n", 150_000));
        var sb = new StringBuilder("[");
        for (var k = 0; k < 40; k++)
            sb.Append("{\"Kind\":\"Tool\",\"Text\":\"\",\"Output\":\"").Append(big, 0, 20_000 + k * 500).Append("\"},{\"Kind\":\"User\",\"Text\":\"第 ").Append(k).Append(" 則\"},");
        sb.Append("{\"Kind\":\"Tool\",\"Output\":\"").Append(big).Append("\"},{\"Kind\":\"Assistant\",\"Text\":\"").Append(reply).Append("\"},{\"Kind\":\"User\",\"Text\":\"最後一則\"}]");
        var path = File("big.json", sb.ToString());

        var fast = Fast(path);

        fast.Should().HaveCount(42);
        fast[^1].Should().Be("最後一則");
        fast[^2].Length.Should().Be(150_000 * 6);
        fast.Should().Equal(Slow(path));
    }

    [Fact]
    public void 開頭有BOM照樣讀()
    {
        var path = File("bom.json", """[{"Kind":"User","Text":"有 BOM"}]""", bom: true);
        Fast(path).Should().Equal("有 BOM");
        Slow(path).Should().Equal("有 BOM");
    }

    public static TheoryData<string, string> OddShapes() => new()
    {
        { "Kind 是數字", """[{"Kind":0,"Text":"數字的種類"}]""" },
        { "Text 是數字", """[{"Kind":"User","Text":123}]""" },
        { "Kind 重複", """[{"Kind":"Tool","Kind":"User","Text":"最後一個算"}]""" },
        { "Text 重複", """[{"Kind":"User","Text":"前面的","Text":"後面的"}]""" },
        { "欄位名稱大小寫不同", """[{"kind":"User","text":"Newtonsoft 不分大小寫"}]""" },
        { "欄位名稱有跳脫", """[{"\u004bind":"User","Text":"跳脫的名稱"}]""" },
        { "元素不是物件", """[{"Kind":"User","Text":"前面"},5]""" },
        { "有註解", "[/* 註解 */{\"Kind\":\"User\",\"Text\":\"有註解\"}]" },
        { "NaN", """[{"Kind":"User","Text":"有 NaN","Score":NaN}]""" },
        { "最外層是 null", "null" },
        { "最外層是物件", """{"Kind":"User","Text":"不是陣列"}""" },
        { "陣列後面還有東西", """[{"Kind":"User","Text":"後面有雜訊"}] xyz""" },
        { "截斷", """[{"Kind":"User","Text":"寫到一半""" },
        { "空的檔", "" },
        { "落單的代理字元跳脫", """[{"Kind":"User","Text":"壞掉的字 \ud83d 還在"}]""" },
    };

    [Theory]
    [MemberData(nameof(OddShapes))]
    public void 不是app寫的形狀_整份改用原本的讀法_結果和以前一樣(string name, string json)
    {
        var path = File("odd.json", json);
        var before = ConversationSearchReader.SlowReads;

        var texts = ConversationSearchReader.ReadTexts(path);

        ConversationSearchReader.SlowReads.Should().Be(before + 1, name + "：快的讀法不處理，退回原本的");
        if (Slow(path) is { } expected)
            texts.Should().Equal(expected, name);
        else
            texts.Should().BeNull(name + "：原本的讀法也讀不了（這次只比標題）");
    }

    [Fact]
    public void 檔案不存在回null()
        => ConversationSearchReader.ReadTexts(temp.Combine("沒有這個檔.json")).Should().BeNull();
}
