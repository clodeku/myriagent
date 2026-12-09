using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Hub;
using Myriagent.Sync;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json;
using Xunit.Abstractions;

namespace Myriagent.Tests.Core;

/// <summary>
/// 對話紀錄的尾段檔（ItemsJsonTail、ItemsJsonFile 的尾段寫入、ItemsTailRules）：
/// 前面沒變的項目留在 items.json 不動、之後的寫成 items.json.tail，主檔的前段接尾段和整份序列化逐位元組相同；寫多了、前面變了就整檔寫並刪掉尾段；
/// 過時的、壞掉的尾段不算（只認內容，不看修改時間）；開對話、同步重整、媒體索引、搜尋讀到的都含尾段的項目
/// </summary>
public sealed class ItemsJsonTailTests(ITestOutputHelper output) : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>測試的門檻：多小的主檔都用尾段</summary>
    private static readonly ItemsTailOptions Always = new(MinBaseBytes: 1);

    private static readonly DateTime Clock = new(2026, 12, 9, 10, 0, 0, DateTimeKind.Local);

    private static AgentChatItem New(string id, string text, AgentItemKind kind = AgentItemKind.Assistant)
        => new() { Id = id, Kind = kind, Text = text, CreatedAt = Clock, UpdatedAt = Clock };

    private readonly TempDirectory temp = new("items-tail");

    public void Dispose() => temp.Dispose();

    private static byte[] Full(IReadOnlyList<AgentChatItem?> items) => Utf8.GetBytes(JsonConvert.SerializeObject(items, JsonFile.Settings));

    private static List<AgentChatItem> Sample(int count = 40)
    {
        // 時間固定：同樣的呼叫寫出逐位元組相同的檔
        var items = new List<AgentChatItem>();
        for (var i = 0; i < count; i++)
        {
            var item = i % 2 == 0
                ? new AgentChatItem { Id = "u" + i, Kind = AgentItemKind.User, Text = "第 " + i + " 則，中文與 \"引號\"" }
                : new AgentChatItem { Id = "t" + i, Kind = AgentItemKind.Tool, ToolName = "Bash", Detail = "dotnet test", Output = new string('字', 200 + i), Status = AgentItemStatus.Done };
            item.CreatedAt = item.UpdatedAt = Clock.AddSeconds(i);
            items.Add(item);
        }
        return items;
    }

    private static byte[] Merged(string path)
    {
        using var stream = ItemsJsonTail.OpenRead(path);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        copy.Length.Should().Be(stream.Length, "Length 就是接起來的長度");
        return copy.ToArray();
    }

    private static bool TailApplied(string path)
    {
        var (stream, tail) = ItemsJsonTail.Open(path);
        stream.Dispose();
        return tail;
    }

    /// <summary>存一次並確認讀到的內容（主檔接尾段）和整份序列化逐位元組相同、沒有留下暫存檔</summary>
    private string Save(IReadOnlyList<AgentChatItem> snapshot, ItemsJsonLayout layout, string name = "items.json")
    {
        var path = temp.Combine(name);
        ItemsJsonFile.Write(path, snapshot, layout);
        Merged(path).Should().Equal(Full(snapshot), "主檔接尾段和整份序列化逐位元組相同");
        File.Exists(path + ".tmp").Should().BeFalse();
        File.Exists(ItemsJsonTail.PathOf(path) + ".tmp").Should().BeFalse();
        if (!layout.HasTail)
        {
            File.Exists(ItemsJsonTail.PathOf(path)).Should().BeFalse("整檔寫之後尾段檔刪掉");
            File.ReadAllBytes(path).Should().Equal(Full(snapshot));
        }
        return path;
    }

    // ───────────────────────────── 規則 ─────────────────────────────

    [Fact]
    public void 規則_主檔夠大_尾段不超過上限_寫過的量不超過主檔才用尾段()
    {
        var options = new ItemsTailOptions(MinBaseBytes: 1000, MaxTailBytes: 500);
        ItemsTailRules.UseTail(null, 5000, 0, 10).Should().BeFalse("沒開");
        ItemsTailRules.UseTail(options, 999, 0, 10).Should().BeFalse("主檔還小");
        ItemsTailRules.UseTail(options, 5000, 0, 10).Should().BeTrue();
        ItemsTailRules.UseTail(options, 5000, 0, 501).Should().BeFalse("尾段會超過上限");
        ItemsTailRules.UseTail(options, 5000, 4990, 10).Should().BeTrue();
        ItemsTailRules.UseTail(options, 5000, 4991, 10).Should().BeFalse("寫過的尾段加上這一次超過主檔的大小：整檔寫一次");
        new ItemsTailOptions().MinBaseBytes.Should().Be(4L * 1024 * 1024);
        new ItemsTailOptions().MaxTailBytes.Should().Be(32L * 1024 * 1024);
    }

    [Fact]
    public void 規則_快取的鍵_沒有尾段時就是主檔的_有尾段時跟著尾段變()
    {
        ItemsTailRules.Stamp(100, 7, null, 0).Should().Be((100L, 7L), "和以前一樣：存在磁碟上的搜尋索引不必重建");
        var a = ItemsTailRules.Stamp(100, 7, 10, 3);
        a.Should().NotBe((100L, 7L));
        ItemsTailRules.Stamp(100, 7, 11, 3).Should().NotBe(a);
        ItemsTailRules.Stamp(100, 7, 10, 4).Should().NotBe(a);
    }

    // ───────────────────────────── 寫入 ─────────────────────────────

    [Fact]
    public void 寫入_前面沒變只寫尾段檔_主檔不動_改加刪之後接起來都和整份序列化相同()
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample();
        var path = Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeFalse("第一次一定整檔寫");
        var main = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);

        // 改最後一項、加兩項：只寫尾段
        live[^1].Output += "多一行";
        live.Add(new AgentChatItem { Id = "n1", Kind = AgentItemKind.Assistant, Text = "新的回覆" });
        live.Add(new AgentChatItem { Id = "n2", Kind = AgentItemKind.Tool, Output = "新的輸出" });
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeTrue();
        layout.HasTail.Should().BeTrue();
        layout.LastWrite.Should().Be((39, 3, false), "前 39 項留在主檔，改的那一項與新加的兩項序列化");
        File.ReadAllBytes(path).Should().Equal(main, "主檔沒動");
        File.GetLastWriteTimeUtc(path).Should().Be(stamp);
        TailApplied(path).Should().BeTrue();

        // 再加一項：尾段裡沒變的從上一份尾段複製
        live.Add(new AgentChatItem { Id = "n3", Kind = AgentItemKind.Assistant, Text = "再一則" });
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeTrue();
        layout.LastWrite.Should().Be((42, 1, false));

        // 改主檔中段的一項：它之後的都進尾段（沒變的從主檔或上一份尾段複製），主檔照樣不動
        live[30].Text = "中段改了";
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeTrue();
        layout.LastWrite.Should().Be((42, 1, false));
        File.ReadAllBytes(path).Should().Equal(main);

        // 刪掉最後兩項、內容回到只比主檔少：照樣對
        live.RemoveRange(live.Count - 2, 2);
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeTrue();

        // 第一項變了：整檔寫、尾段檔刪掉
        live[0].Text = "第一則改了";
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeFalse();
        layout.HasTail.Should().BeFalse();
        layout.LastWrite.Reused.Should().Be(live.Count - 1, "整檔寫的時候沿用的項目從主檔與尾段檔複製");
        TailApplied(path).Should().BeFalse();

        // 之後又是尾段
        live.Add(new AgentChatItem { Id = "n4", Kind = AgentItemKind.Assistant, Text = "整檔寫之後再加" });
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeTrue();
    }

    [Fact]
    public void 寫入_帶附件問卷計畫的項目每次都重新取快照_內容沒變照樣留在主檔_變了才從那一項起進尾段()
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample(20);
        live[3].Attachments = [new AgentAttachment { Id = "att-1", FileName = "圖.png", StoredPath = @"C:\x\圖.png" }];
        live[7].Questions = [new AgentQuestion { Id = "q", Text = "哪個？", Options = [new AgentQuestionOption { Label = "甲" }] }];
        live[7].Answers = new() { ["q"] = ["甲"] };
        live[11].PlanSteps = [new AgentPlanStep { Text = "一", Status = "completed" }];
        var first = cache.Take(live);
        Save(first, layout);

        // 這三項的快照物件每次都是新的（SameForSave 不逐層比巢狀內容）
        live.Add(New("n1", "新的回覆"));
        var second = cache.Take(live);
        ReferenceEquals(second[3], first[3]).Should().BeFalse();
        ReferenceEquals(second[2], first[2]).Should().BeTrue();
        Save(second, layout);
        layout.LastWriteWasTail.Should().BeTrue();
        layout.LastWrite.Should().Be((20, 1, false), "序列化出來和主檔那一段一樣就留在主檔：尾段只有新加的那一項");

        // 問卷的答案真的變了：從那一項起進尾段（它之前帶附件的那一項照樣留在主檔）
        live[7].Answers = new() { ["q"] = ["乙"] };
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeTrue();
        layout.LastWrite.Should().Be((19, 2, false),
            "前 7 項留在主檔；之後沒變的 12 項從主檔與上一份尾段複製；序列化的是問卷與帶計畫的那一項（它每次都重新取快照）");
    }

    [Fact]
    public void 寫入_只少了後面幾項_尾段只有結尾()
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample(6);
        Save(cache.Take(live), layout);
        live.RemoveRange(3, 3);
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeTrue();
        layout.LastWrite.Should().Be((3, 0, false));
    }

    [Fact]
    public void 寫入_尾段寫的量超過主檔就整檔寫一次_之後重新累計()
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample(10);
        var path = Save(cache.Take(live), layout);
        var fulls = 0;
        long tailBytes = 0;
        for (var i = 0; i < 60; i++)
        {
            live.Add(new AgentChatItem { Id = "x" + i, Kind = AgentItemKind.Assistant, Text = new string('長', 300) });
            var baseLength = new FileInfo(path).Length;
            Save(cache.Take(live), layout);
            if (layout.LastWriteWasTail)
            {
                tailBytes += new FileInfo(ItemsJsonTail.PathOf(path)).Length;
                tailBytes.Should().BeLessThanOrEqualTo(baseLength + new FileInfo(ItemsJsonTail.PathOf(path)).Length, "累計寫的尾段不會比主檔大太多");
            }
            else
            {
                fulls++;
                tailBytes = 0;
            }
        }
        fulls.Should().BeInRange(2, 20, "尾段寫多了才整檔寫一次，不是每次、也不是永遠不寫");
        layout.TailWrittenBytes.Should().Be(tailBytes);
    }

    [Fact]
    public void 寫入_沒開_主檔還小_尾段太大_要求整檔寫_都不寫尾段()
    {
        var cache = new ItemsSaveCache();
        var live = Sample(8);

        var off = new ItemsJsonLayout();
        Save(cache.Take(live), off, "off.json");
        live.Add(new AgentChatItem { Id = "a", Text = "加一則" });
        Save(cache.Take(live), off, "off.json");
        off.LastWriteWasTail.Should().BeFalse("沒設門檻就是每次整檔寫（預設）");

        var small = new ItemsJsonLayout { Tail = new ItemsTailOptions() };
        Save(cache.Take(live), small, "small.json");
        live.Add(new AgentChatItem { Id = "b", Text = "加一則" });
        Save(cache.Take(live), small, "small.json");
        small.LastWriteWasTail.Should().BeFalse("主檔不到 4 MB");

        var capped = new ItemsJsonLayout { Tail = new ItemsTailOptions(MinBaseBytes: 1, MaxTailBytes: 2000) };
        Save(cache.Take(live), capped, "capped.json");
        live.Add(new AgentChatItem { Id = "c", Text = "短的" });
        Save(cache.Take(live), capped, "capped.json");
        capped.LastWriteWasTail.Should().BeTrue();
        live.Add(new AgentChatItem { Id = "d", Text = new string('大', 4000) });
        Save(cache.Take(live), capped, "capped.json");
        capped.LastWriteWasTail.Should().BeFalse("尾段超過上限：整檔寫");

        var forced = new ItemsJsonLayout { Tail = Always };
        Save(cache.Take(live), forced, "forced.json");
        live.Add(new AgentChatItem { Id = "e", Text = "加一則" });
        Save(cache.Take(live), forced, "forced.json");
        forced.LastWriteWasTail.Should().BeTrue();
        forced.RequestFullWrite();
        Save(cache.Take(live), forced, "forced.json");
        forced.LastWriteWasTail.Should().BeFalse("要求併回主檔");
        live.Add(new AgentChatItem { Id = "f", Text = "加一則" });
        Save(cache.Take(live), forced, "forced.json");
        forced.LastWriteWasTail.Should().BeTrue("只管下一次");
    }

    [Fact]
    public void 寫入_上一份尾段被改過或不見了_整檔重寫_內容照樣對()
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample(12);
        var path = Save(cache.Take(live), layout);
        var tailPath = ItemsJsonTail.PathOf(path);
        live.Add(new AgentChatItem { Id = "n1", Kind = AgentItemKind.Assistant, Text = "尾段裡的一則" });
        live.Add(new AgentChatItem { Id = "n2", Kind = AgentItemKind.Assistant, Text = "尾段裡的另一則" });
        Save(cache.Take(live), layout);
        layout.HasTail.Should().BeTrue();

        // 別的程式改了尾段的內容、大小與修改時間都一樣：複製時雜湊對不上
        var bytes = File.ReadAllBytes(tailPath);
        var stamp = File.GetLastWriteTimeUtc(tailPath);
        var tampered = Utf8.GetBytes(Utf8.GetString(bytes).Replace("尾段裡的一則", "尾段裡被改了"));
        tampered.Length.Should().Be(bytes.Length);
        File.WriteAllBytes(tailPath, tampered);
        File.SetLastWriteTimeUtc(tailPath, stamp);
        live.Add(new AgentChatItem { Id = "n3", Text = "再加" });
        ItemsJsonFile.Write(path, cache.Take(live), layout);
        layout.LastWrite.Fallback.Should().BeTrue();
        layout.HasTail.Should().BeFalse();
        File.ReadAllBytes(path).Should().Equal(Full(cache.Take(live)));
        File.Exists(tailPath).Should().BeFalse();

        // 尾段檔不見了：不沿用、整份寫
        live.Add(new AgentChatItem { Id = "n4", Text = "再加" });
        Save(cache.Take(live), layout);
        layout.HasTail.Should().BeTrue();
        File.Delete(tailPath);
        live.Add(new AgentChatItem { Id = "n5", Text = "再加" });
        Save(cache.Take(live), layout);
        layout.LastWriteWasTail.Should().BeFalse();
        layout.LastWrite.Reused.Should().Be(0);
    }

    [Fact]
    public void 寫入_資料夾不在時丟例外不建立_整份寫的也刪尾段檔()
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample(6);
        var dir = temp.CreateDirectory("c1");
        var path = Path.Combine(dir, "items.json");
        ItemsJsonFile.Write(path, cache.Take(live), layout, createDirectory: false);
        live.Add(new AgentChatItem { Id = "a", Text = "加一則" });
        ItemsJsonFile.Write(path, cache.Take(live), layout, createDirectory: false);
        layout.HasTail.Should().BeTrue();

        // 沒有增量存檔的快取（整份序列化）的寫法也要刪尾段檔：它是根據舊的主檔寫的
        ItemsJsonFile.WriteFull(path, live, createDirectory: false);
        File.Exists(ItemsJsonTail.PathOf(path)).Should().BeFalse();
        File.ReadAllBytes(path).Should().Equal(Full(live));

        Directory.Delete(dir, recursive: true);
        live.Add(new AgentChatItem { Id = "b", Text = "加一則" });
        var write = () => ItemsJsonFile.Write(path, cache.Take(live), layout, createDirectory: false);
        write.Should().Throw<DirectoryNotFoundException>();
        Directory.Exists(dir).Should().BeFalse("刪掉的對話不會被重建");
        lock (layout.Gate)
            layout.Segments.Should().BeNull();
    }

    // ───────────────────────────── 讀取 ─────────────────────────────

    /// <summary>一個有尾段的紀錄：回路徑、當時的主檔與尾段檔內容、完整的項目</summary>
    private (string Path, byte[] Main, byte[] Tail, List<AgentChatItem> Live, ItemsSaveCache Cache, ItemsJsonLayout Layout) WithTail(string name = "items.json", int count = 20)
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample(count);
        var path = Save(cache.Take(live), layout, name);
        live[^1].Output += "改了";
        live.Add(New("tail-1", "尾段裡的訊息", AgentItemKind.User));
        live.Add(New("tail-2", "尾段裡的回覆"));
        Save(cache.Take(live), layout, name);
        layout.HasTail.Should().BeTrue();
        return (path, File.ReadAllBytes(path), File.ReadAllBytes(ItemsJsonTail.PathOf(path)), live, cache, layout);
    }

    [Fact]
    public void 讀取_可以定位重讀_複製到別處修改時間變了照樣認得()
    {
        var (path, main, tail, live, _, _) = WithTail();
        using (var stream = ItemsJsonTail.OpenRead(path))
        {
            var first = new byte[stream.Length];
            stream.ReadExactly(first);
            stream.Read(new byte[8]).Should().Be(0);
            stream.Position = 0;
            var again = new byte[stream.Length];
            stream.ReadExactly(again);
            again.Should().Equal(first);
            stream.Seek(-1, SeekOrigin.End);
            stream.ReadByte().Should().Be((byte)']');
        }

        var copy = temp.CreateDirectory("copy");
        var copied = Path.Combine(copy, "items.json");
        File.WriteAllBytes(copied, main);
        File.WriteAllBytes(ItemsJsonTail.PathOf(copied), tail);
        File.SetLastWriteTimeUtc(copied, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(ItemsJsonTail.PathOf(copied), new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        TailApplied(copied).Should().BeTrue("只認內容，不看修改時間");
        Merged(copied).Should().Equal(Full(live));
    }

    [Fact]
    public void 讀取_主檔被整檔寫過_留下來的尾段不算()
    {
        var (path, main, tail, live, cache, layout) = WithTail();
        var tailPath = ItemsJsonTail.PathOf(path);

        // 整檔寫了之後當掉、尾段沒刪到：內容本來就一樣，套不套都對
        layout.RequestFullWrite();
        Save(cache.Take(live), layout);
        File.WriteAllBytes(tailPath, tail);
        Merged(path).Should().Equal(Full(live));

        // 之後主檔又被整檔寫過（內容不同了）：舊的尾段對不上，以主檔為準
        live[^1].Text = "之後改的";
        live.Add(new AgentChatItem { Id = "later", Text = "之後加的" });
        layout.RequestFullWrite();
        Save(cache.Take(live), layout);
        File.WriteAllBytes(tailPath, tail);
        TailApplied(path).Should().BeFalse();
        Merged(path).Should().Equal(Full(live));

        // 舊版的 app 不認得尾段、只讀主檔再整檔寫回去：尾段不算
        File.WriteAllBytes(path, main);
        File.WriteAllBytes(tailPath, tail);
        TailApplied(path).Should().BeTrue();
        var old = JsonConvert.DeserializeObject<List<AgentChatItem>>(Utf8.GetString(main), JsonFile.Settings)!;
        old.Add(new AgentChatItem { Id = "old-version", Text = "舊版加的" });
        JsonFile.Write(path, old);
        TailApplied(path).Should().BeFalse();
        Merged(path).Should().Equal(Full(old));
    }

    [Fact]
    public void 讀取_主檔大小相同但被取代的那一段或cut之前不同_尾段不算()
    {
        var (path, main, _, _, _, _) = WithTail();
        var text = Utf8.GetString(main);

        // 最後一項（尾段取代的那一段）改了同樣長度的字
        var rest = Utf8.GetBytes(text.Replace("t19", "t!9"));
        rest.Length.Should().Be(main.Length);
        File.WriteAllBytes(path, rest);
        TailApplied(path).Should().BeFalse();
        Merged(path).Should().Equal(rest);

        // cut 之前的那一小段改了同樣長度的字
        var before = Utf8.GetBytes(text.Replace("u18", "u!8"));
        before.Length.Should().Be(main.Length);
        File.WriteAllBytes(path, before);
        TailApplied(path).Should().BeFalse();

        File.WriteAllBytes(path, main);
        TailApplied(path).Should().BeTrue("放回原本的主檔就認得");
    }

    [Fact]
    public void 讀取_尾段檔壞掉_截斷_內容被改_檔頭不對_都不算()
    {
        var (path, main, tail, _, _, _) = WithTail();
        var tailPath = ItemsJsonTail.PathOf(path);

        void Broken(byte[] bytes, string why)
        {
            File.WriteAllBytes(tailPath, bytes);
            TailApplied(path).Should().BeFalse(why);
            Merged(path).Should().Equal(main, why);
        }

        Broken(tail[..^5], "截斷");
        var flipped = (byte[])tail.Clone();
        flipped[^10] ^= 1;
        Broken(flipped, "內容被改（雜湊對不上）");
        Broken(Utf8.GetBytes("不是檔頭\n[]"), "檔頭不是 JSON");
        Broken(Utf8.GetBytes("{\"format\":\"別的\",\"v\":1}\n]"), "不是這個格式");
        Broken([], "空的");
        var newline = Array.IndexOf(tail, (byte)'\n');
        var v2 = Utf8.GetBytes(Utf8.GetString(tail, 0, newline).Replace("\"v\":1", "\"v\":2") + "\n").Concat(tail[(newline + 1)..]).ToArray();
        Broken(v2, "不認得的版本");

        File.WriteAllBytes(tailPath, tail);
        TailApplied(path).Should().BeTrue();
    }

    [Fact]
    public void 讀取_尾段檔在卻讀不了_丟例外_不退回只讀主檔()
    {
        var (path, _, _, _, _, _) = WithTail();
        using (new FileStream(ItemsJsonTail.PathOf(path), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var open = () => ItemsJsonTail.OpenRead(path).Dispose();
            open.Should().Throw<IOException>("只讀主檔會少掉尾段的項目");
        }
        var missing = () => ItemsJsonTail.OpenRead(temp.Combine("沒有這個檔.json")).Dispose();
        missing.Should().Throw<FileNotFoundException>();
        ItemsJsonTail.Stamp(temp.Combine("沒有這個檔.json")).Should().BeNull();
    }

    [Fact]
    public void 讀取_和尾段檔的取代互斥_取代的那一瞬間看不到不在的尾段()
    {
        // Windows 以改名取代檔案的那一瞬間，別人看它是「不在」：讀的一方會只讀主檔、少掉尾段的項目（ItemsJsonTail.Gate）
        var (path, _, _, live, cache, layout) = WithTail();
        var before = Merged(path);
        Task<byte[]> read;
        Task write;
        lock (ItemsJsonTail.Gate)
        {
            read = Task.Run(() => Merged(path));
            read.Wait(300).Should().BeFalse("有人在取代尾段檔時，讀的一方等它換完");
            live.Add(New("gate", "鎖著的時候加的"));
            var snapshot = cache.Take(live);
            write = Task.Run(() => ItemsJsonFile.Write(path, snapshot, layout));
            write.Wait(300).Should().BeFalse("有人在讀尾段檔時，取代等它讀完");
        }
        write.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        layout.LastWriteWasTail.Should().BeTrue();
        read.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        var seen = read.Result;
        (seen.SequenceEqual(before) || seen.SequenceEqual(Merged(path))).Should().BeTrue("讀到的是取代之前或之後的完整內容");
        Merged(path).Should().Equal(Full(cache.Take(live)));
    }

    [Fact]
    public async Task 讀取_存檔同時在寫_每次讀到的都是某一次存檔的完整內容_項目只增不減()
    {
        var layout = new ItemsJsonLayout { Tail = Always };
        var cache = new ItemsSaveCache();
        var live = Sample(10);
        var path = Save(cache.Take(live), layout);
        using var stop = new CancellationTokenSource();
        var reads = 0;
        // 幾條執行緒同時讀：尾段檔被取代、刪除的瞬間剛好有人在看的機會才夠多
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            var last = 0;
            while (!stop.IsCancellationRequested)
            {
                byte[] bytes;
                try
                {
                    bytes = Merged(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 讀的期間主檔一直被換掉、尾段檔正在被刪或被換：這次讀不到（呼叫端之後再試），不是讀到少了項目的內容
                    continue;
                }
                var ids = JsonConvert.DeserializeObject<List<AgentChatItem>>(Utf8.GetString(bytes), JsonFile.Settings)!.Select(i => i.Id).ToList();
                ids.Count.Should().BeGreaterThanOrEqualTo(last, "讀到舊的主檔卻沒有尾段，項目就會變少");
                ids.Skip(10).Should().Equal(Enumerable.Range(0, ids.Count - 10).Select(k => "x" + k));
                last = ids.Count;
                Interlocked.Increment(ref reads);
                // 讓開一下：一直開著主檔的話，整檔寫的取代每次都被擠掉（那是另一回事：app 裡讀的一方只是偶爾來）
                Thread.Sleep(1);
            }
        })).ToArray();

        var tails = 0;
        var fulls = 0;
        var failed = 0;
        for (var i = 0; i < 400; i++)
        {
            live.Add(New("x" + i, "第 " + i + " 則"));
            try
            {
                ItemsJsonFile.Write(path, cache.Take(live), layout);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 讀的一方一直開著檔，取代被拒到重試用完：app 裡是提示存檔失敗、下次存檔再寫。這裡照樣往下，磁碟上還是上一次的完整內容
                failed++;
                continue;
            }
            _ = layout.LastWriteWasTail ? tails++ : fulls++;
        }
        stop.Cancel();
        await Task.WhenAll(readers);
        output.WriteLine($"尾段 {tails} 次、整檔 {fulls} 次、寫不進去 {failed} 次、讀 {reads} 次");
        // 機器很忙時讀的一方開著主檔的時間變長、整檔寫被擠掉的次數變多（之後那一次也得整檔寫）：只確認兩種寫法都真的和讀的一方交錯過
        tails.Should().BeGreaterThan(5);
        fulls.Should().BeGreaterThan(1);
        reads.Should().BeGreaterThan(10);
        // 沒有人在讀了：最後一次一定寫得進去，讀回來和整檔寫的逐位元組相同
        ItemsJsonFile.Write(path, cache.Take(live), layout);
        Merged(path).Should().Equal(Full(cache.Take(live)));
    }

    // ───────────────────────────── 各個讀取點 ─────────────────────────────

    private (ConversationStore Store, string Id, string Path, List<AgentChatItem> Live) StoredWithTail()
    {
        var root = temp.CreateDirectory("conversations");
        var store = new ConversationStore(root);
        const string id = "0123456789abcdef0123456789abcdef";
        Directory.CreateDirectory(store.GetConversationDirectory(id));
        var (path, main, tail, live, _, _) = WithTail("seed.json");
        File.WriteAllBytes(store.GetItemsPath(id), main);
        File.WriteAllBytes(ItemsJsonTail.PathOf(store.GetItemsPath(id)), tail);
        return (store, id, store.GetItemsPath(id), live);
    }

    [Fact]
    public void 開對話_讀到的含尾段的項目_整份寫回去之後尾段檔刪掉()
    {
        var (store, id, path, live) = StoredWithTail();
        var (items, status, backup) = store.TryLoadItems(id);
        status.Should().Be(JsonReadStatus.Ok);
        backup.Should().BeNull();
        items.Select(i => i.Id).Should().Equal(live.Select(i => i.Id));
        items[^1].Text.Should().Be("尾段裡的回覆");
        Utf8.GetBytes(JsonConvert.SerializeObject(items, JsonFile.Settings)).Should().Equal(Full(live));

        store.SaveItems(id, items);
        File.Exists(ItemsJsonTail.PathOf(path)).Should().BeFalse();
        File.ReadAllBytes(path).Should().Equal(Full(live));
        store.TryLoadItems(id).Items.Should().HaveCount(live.Count);
    }

    [Fact]
    public void 開對話_尾段檔讀不了回讀不到_接上之後解析不了就改名留著只讀主檔()
    {
        var (store, id, path, live) = StoredWithTail();
        var tailPath = ItemsJsonTail.PathOf(path);
        using (new FileStream(tailPath, FileMode.Open, FileAccess.Read, FileShare.None))
            store.TryLoadItems(id).Status.Should().Be(JsonReadStatus.Unreadable, "不能把少了尾段的清單當成這個對話的內容");

        // 大小與雜湊都對、內容卻不是合法的 JSON（不該發生）：尾段檔改名留著，讀主檔；重整看到損毀備份就不拿這份推斷刪除
        ItemsJsonTail.TryParse(File.ReadAllBytes(tailPath), out var good, out _).Should().BeTrue();
        var garbage = Utf8.GetBytes(",{壞掉]");
        var header = good with { PayloadLength = garbage.Length, PayloadHash = ItemsJsonFile.Hash(garbage) };
        File.WriteAllBytes(tailPath, ItemsJsonTail.BuildHeader(header).Concat(garbage).ToArray());
        TailApplied(path).Should().BeTrue();
        var (items, status, _) = store.TryLoadItems(id);
        status.Should().Be(JsonReadStatus.Ok);
        items.Should().HaveCount(live.Count - 2, "主檔的內容");
        File.Exists(tailPath).Should().BeFalse();
        Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "items.json.corrupt-tail-*").Should().ContainSingle();
        ConversationStore.ItemsCorruptBackupExists(Path.GetDirectoryName(path)!).Should().BeTrue();
    }

    [Fact]
    public void 同步重整_讀到的含尾段的項目_摘要和併回主檔之後的一樣()
    {
        var (store, id, path, live) = StoredWithTail();
        var dir = store.GetConversationDirectory(id);
        var expected = Convert.ToHexStringLower(SHA256.HashData(Full(live)));

        var read = ConversationReconciler.Read(dir, null, null, null);
        read.Status.Should().Be(ReconcileFileStatus.Ok);
        read.ItemsSha256.Should().Be(expected);
        read.AllIds.Should().BeEquivalentTo(live.Select(i => i.Id), "只讀主檔會少掉尾段的項目，發布過的就被當成刪掉了");
        read.RemovalsTrusted.Should().BeTrue();
        ConversationReconciler.Read(dir, expected, null, null).Status.Should().Be(ReconcileFileStatus.Unchanged);

        // 併回主檔（整檔寫）之後摘要不變：不必重新投影
        store.SaveItems(id, store.TryLoadItems(id).Items);
        File.Exists(ItemsJsonTail.PathOf(path)).Should().BeFalse();
        ConversationReconciler.Read(dir, expected, null, null).Status.Should().Be(ReconcileFileStatus.Unchanged);

        // 尾段檔在卻讀不了：這次讀不到（之後再試），不是「項目少了」
        var (_, main, tail, _, _, _) = WithTail("again.json");
        File.WriteAllBytes(path, main);
        File.WriteAllBytes(ItemsJsonTail.PathOf(path), tail);
        using (new FileStream(ItemsJsonTail.PathOf(path), FileMode.Open, FileAccess.Read, FileShare.None))
            ConversationReconciler.Read(dir, null, null, null).Status.Should().Be(ReconcileFileStatus.Unreadable);
    }

    [Fact]
    public void 搜尋_讀到尾段的內文_尾段變了重讀()
    {
        var (_, _, path, _) = StoredWithTail();
        ConversationSearchReader.ReadTexts(path).Should().Contain("尾段裡的訊息").And.Contain("尾段裡的回覆");

        var index = new ConversationSearchIndex();
        var sources = new[] { new ConversationSearchIndex.Source("c1", "標題", null, path) };
        List<string> Ids(string query) => index.Search(sources, ConversationSearchRules.Terms(query), CancellationToken.None).Select(h => h.ConversationId).ToList();
        Ids("尾段裡的訊息").Should().Equal("c1");
        Ids("後來才有").Should().BeEmpty();

        // 只有尾段檔變了（主檔的大小與修改時間都沒變）：快取的鍵看得出來
        var (_, main, tail, live, cache, layout) = WithTail("more.json");
        live.Add(New("tail-3", "後來才有的訊息", AgentItemKind.User));
        var more = Save(cache.Take(live), layout, "more.json");
        layout.LastWriteWasTail.Should().BeTrue();
        File.ReadAllBytes(more).Should().Equal(main);
        var stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(ItemsJsonTail.PathOf(path), File.ReadAllBytes(ItemsJsonTail.PathOf(more)));
        File.GetLastWriteTimeUtc(path).Should().Be(stamp);
        tail.Length.Should().NotBe(File.ReadAllBytes(ItemsJsonTail.PathOf(more)).Length);
        Ids("後來才有").Should().Equal("c1");
    }

    [Fact]
    public void 原始碼_寫死紀錄檔名的只有這三個檔_而且都經共用的讀法()
    {
        // 新增讀 items.json 的地方要經 ItemsJsonTail.OpenRead（只讀主檔會少掉尾段的項目）：寫死檔名的檔多了就在這裡擋下，確認之後再加進清單
        var root = Path.Combine(MyriagentHubExe.RepoRoot(), "src", "Myriagent");
        var literal = "\"items" + ".json\"";
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => File.ReadAllText(f).Contains(literal, StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
        files.Should().Equal("Hub/ConversationStore.cs", "Sync/ConversationReconciler.cs", "Sync/LocalMediaResolver.cs");
        foreach (var file in files)
            File.ReadAllText(Path.Combine(root, file)).Should().Contain("ItemsJsonTail.", file + " 讀紀錄要經 ItemsJsonTail");
        File.ReadAllText(Path.Combine(root, "Hub", "ConversationSearchReader.cs")).Should().Contain("ItemsJsonTail.OpenRead");
    }

    /// <summary>
    /// 實際的長對話量尾段存檔（不是正規測試）：<c>MYRIAGENT_ITEMS_TAIL_BENCH=items.json 的完整路徑</c>（只讀；寫在暫存資料夾）。
    /// 照 app 的門檻（4 MB 以上才用尾段），第一次整檔寫，之後每一回合改最後一項、加兩項（像執行中的對話 30 秒內的變化），
    /// 印出每次寫的是尾段還是整檔、寫了多少、花多久，最後確認主檔接尾段和整份序列化逐位元組相同
    /// </summary>
    [EnvFileFact("MYRIAGENT_ITEMS_TAIL_BENCH", "量實際長對話的尾段存檔")]
    public void 量測_實際長對話的尾段存檔()
    {
        var source = Environment.GetEnvironmentVariable("MYRIAGENT_ITEMS_TAIL_BENCH")!;
        List<AgentChatItem> live;
        var sw = Stopwatch.StartNew();
        using (var stream = ItemsJsonTail.OpenRead(source, 1 << 20))
        using (var reader = new StreamReader(stream, Utf8))
        using (var json = new JsonTextReader(reader))
            live = JsonSerializer.Create(JsonFile.Settings).Deserialize<List<AgentChatItem>>(json)!;
        var nested = live.Count(i => i.Attachments is { Count: > 0 } || i.Questions is { Count: > 0 } || i.Answers is { Count: > 0 }
            || i.PlanSteps is { Count: > 0 } || i.MediaRefs is { Count: > 0 });
        output.WriteLine($"{new FileInfo(source).Length / 1048576.0:0.0} MB、{live.Count} 項（帶巢狀內容、每次都重新取快照的 {nested} 項），讀 {sw.ElapsedMilliseconds} ms");

        var path = temp.Combine("items.json");
        var tailPath = ItemsJsonTail.PathOf(path);
        var cache = new ItemsSaveCache();
        cache.Layout.Tail = new ItemsTailOptions();
        long written = 0;
        for (var round = 0; round < 40; round++)
        {
            if (round > 0)
            {
                live[^1].Output += new string('x', 2000);
                live.Add(new AgentChatItem { Id = "bench-a" + round, Kind = AgentItemKind.Assistant, Text = new string('字', 400) });
                live.Add(new AgentChatItem { Id = "bench-t" + round, Kind = AgentItemKind.Tool, ToolName = "Bash", Output = new string('o', 6000), Status = AgentItemStatus.Running });
            }
            sw.Restart();
            var snapshot = cache.Take(live);
            var take = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            ItemsJsonFile.Write(path, snapshot, cache.Layout);
            var write = sw.Elapsed.TotalMilliseconds;
            var bytes = cache.Layout.LastWriteWasTail ? new FileInfo(tailPath).Length : new FileInfo(path).Length;
            written += bytes;
            if (round < 6 || !cache.Layout.LastWriteWasTail || round % 10 == 9)
            {
                output.WriteLine($"第 {round + 1} 次：{(cache.Layout.LastWriteWasTail ? "尾段" : "整檔")} {bytes / 1024.0:0} KB，快照 {take:0.0} ms＋寫 {write:0} ms"
                    + $"（沿用 {cache.Layout.LastWrite.Reused} 項、序列化 {cache.Layout.LastWrite.Serialized} 項）");
            }
        }
        output.WriteLine($"40 次存檔合計寫 {written / 1048576.0:0.0} MB（每次整檔寫的話約 {40 * new FileInfo(path).Length / 1048576.0:0} MB）");

        using var expected = new MemoryStream();
        JsonFile.Serialize(expected, cache.Take(live));
        expected.Position = 0;
        using var merged = ItemsJsonTail.OpenRead(path, 1 << 20);
        merged.Length.Should().Be(expected.Length);
        Convert.ToHexString(SHA256.HashData(merged)).Should().Be(Convert.ToHexString(SHA256.HashData(expected)), "主檔接尾段和整份序列化逐位元組相同");
    }
}
