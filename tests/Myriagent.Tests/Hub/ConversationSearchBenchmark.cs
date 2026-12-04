using System.Diagnostics;
using Xunit.Abstractions;
using Myriagent.Hub;

namespace Myriagent.Tests.Hub;

/// <summary>
/// 側欄的對話搜尋在真的資料量下的耗時（只回報、不判定；只讀）。用法：
/// <c>MYRIAGENT_SEARCH_BENCH=&lt;conversations 資料夾&gt; dotnet test tests/Myriagent.Tests/Myriagent.Tests.csproj -c Release --no-build
/// --filter "FullyQualifiedName~ConversationSearchBenchmark" --logger "console;verbosity=detailed"</c>。
/// 另可給 <c>MYRIAGENT_SEARCH_BENCH_QUERIES</c>（以 | 分開的查詢）。資料夾底下每個子資料夾的 items.json 都當成沒載入過的對話：
/// 第一次搜尋要全部讀一遍（冷），之後只比對快取的內文（熱）
/// </summary>
public sealed class ConversationSearchBenchmark(ITestOutputHelper output)
{
    [Fact]
    public void 量讀紀錄檔與比對的耗時()
    {
        var root = Environment.GetEnvironmentVariable("MYRIAGENT_SEARCH_BENCH");
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return;
        var queries = (Environment.GetEnvironmentVariable("MYRIAGENT_SEARCH_BENCH_QUERIES") ?? "部署|deploy|搜尋 關鍵字|zzz不存在的字|不存在 nothere 沒有")
            .Split('|', StringSplitOptions.RemoveEmptyEntries);
        var sources = Directory.EnumerateDirectories(root)
            .Select(dir => Path.Combine(dir, "items.json"))
            .Where(File.Exists)
            .Select(path => new ConversationSearchIndex.Source(Path.GetFileName(Path.GetDirectoryName(path))!, null, null, path))
            .ToList();
        var bytes = sources.Sum(s => new FileInfo(s.ItemsPath!).Length);
        output.WriteLine($"對話 {sources.Count} 個，items.json 合計 {bytes / 1e6:F1} MB");

        // 新舊讀法逐檔比對（內文要一模一樣），各自的耗時
        var (fastMs, slowMs, different, slowBefore) = (0.0, 0.0, 0, ConversationSearchReader.SlowReads);
        var perFile = new List<(string Id, long Bytes, double Fast, double Slow, int Texts, long Chars)>();
        foreach (var source in sources)
        {
            var sw = Stopwatch.StartNew();
            var fast = ConversationSearchReader.ReadTexts(source.ItemsPath!);
            var f = sw.Elapsed.TotalMilliseconds;
            string[]? slow;
            sw.Restart();
            using (var stream = new FileStream(source.ItemsPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16))
                slow = ConversationSearchReader.ReadSlow(stream);
            var sl = sw.Elapsed.TotalMilliseconds;
            (fastMs, slowMs) = (fastMs + f, slowMs + sl);
            // 執行中的對話兩次讀之間可能剛好存檔：段數不同的不算不一樣，只比對兩邊都有的前幾段
            if (fast is null != slow is null || (fast is not null && slow is not null && !fast.Take(Math.Min(fast.Length, slow.Length)).SequenceEqual(slow.Take(Math.Min(fast.Length, slow.Length)), StringComparer.Ordinal)))
            {
                different++;
                output.WriteLine($"  不一樣：{source.ConversationId}（新 {fast?.Length ?? -1} 段、舊 {slow?.Length ?? -1} 段）");
            }
            perFile.Add((source.ConversationId, new FileInfo(source.ItemsPath!).Length, f, sl, fast?.Length ?? -1, fast?.Sum(t => (long)t.Length) ?? 0));
        }
        output.WriteLine($"逐檔讀一遍：新的讀法 {fastMs / 1000:F2} 秒、原本的 {slowMs / 1000:F2} 秒；內文不一樣的 {different} 個、改用原本讀法的 {ConversationSearchReader.SlowReads - slowBefore} 個；"
            + $"搜得到的內文 {perFile.Sum(p => Math.Max(0, p.Texts))} 段、{perFile.Sum(p => p.Chars) / 1e6:F1} 百萬字");
        foreach (var p in perFile.OrderByDescending(p => p.Slow).Take(8))
            output.WriteLine($"  {p.Id[..Math.Min(8, p.Id.Length)]} {p.Bytes / 1e6,7:F1} MB  新 {p.Fast,6:F0} ms／舊 {p.Slow,6:F0} ms  {p.Texts} 段 {p.Chars / 1e6:F2} 百萬字");

        // 經索引：第一次（冷，幾個檔同時讀）與之後（熱，只比對）；存成索引檔、另一個索引載入它之後的第一次（app 重開後）
        var indexFile = Path.Combine(Path.GetTempPath(), "myriagent-search-bench-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            var index = new ConversationSearchIndex();
            index.AttachFile(indexFile);
            foreach (var query in queries)
                Measure(index, sources, query);
            var save = Stopwatch.StartNew();
            index.SaveIfDirty();
            output.WriteLine($"存索引檔 {save.Elapsed.TotalMilliseconds:F0} ms、{new FileInfo(indexFile).Length / 1e6:F1} MB");
            var reopened = new ConversationSearchIndex();
            reopened.AttachFile(indexFile);
            output.WriteLine("載入索引檔之後（app 重開後的第一次搜尋）：");
            Measure(reopened, sources, queries[0]);
        }
        finally
        {
            File.Delete(indexFile);
        }
        output.WriteLine($"GC：gen2 {GC.CollectionCount(2)} 次，目前受管理的記憶體 {GC.GetTotalMemory(false) / 1e6:F0} MB");
    }

    private void Measure(ConversationSearchIndex index, List<ConversationSearchIndex.Source> sources, string query)
    {
        var terms = ConversationSearchRules.Terms(query);
        var before = index.FileReads;
        var sw = Stopwatch.StartNew();
        var hits = index.Search(sources, terms, CancellationToken.None);
        var first = sw.Elapsed.TotalMilliseconds;
        var read = index.FileReads - before;
        var warm = new List<double>();
        for (var k = 0; k < 3; k++)
        {
            sw.Restart();
            index.Search(sources, terms, CancellationToken.None);
            warm.Add(sw.Elapsed.TotalMilliseconds);
        }
        output.WriteLine($"「{query}」符合 {hits.Count} 個：第一次 {first:F0} ms（讀了 {read} 個檔），之後 {string.Join("、", warm.Select(w => w.ToString("F0")))} ms");
    }
}
