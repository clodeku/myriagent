using System.Diagnostics;
using Myriagent.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using MyriagentHub.Data;
using MyriagentHub.Hosting;
using MyriagentHub.Realtime;
using MyriagentHub.Sync;
using Xunit.Abstractions;

namespace MyriagentHub.Tests.Realtime;

/// <summary>
/// 瀏覽器版的對話搜尋在真的資料量下的耗時（只回報、不判定；只讀）。用法：把伺服器的 sync.db **複製一份**（每日備份的那一份；
/// 不要拿正式的資料庫）放在 <c>&lt;資料夾&gt;\db\sync.db</c>，再
/// <c>MYRIAGENT_HUB_SEARCH_BENCH=&lt;資料夾&gt; dotnet test tests/MyriagentHub.Tests/MyriagentHub.Tests.csproj -c Release --no-build
/// --filter "FullyQualifiedName~BrowserConversationSearchBenchmark" --logger "console;verbosity=detailed"</c>。
/// 沒有 blob（內文放在 blob 的項目讀不到、不算）：量到的比真的少一點
/// </summary>
public sealed class BrowserConversationSearchBenchmark(ITestOutputHelper output)
{
    [Fact]
    public void 量讀對話內容與比對的耗時()
    {
        var root = Environment.GetEnvironmentVariable("MYRIAGENT_HUB_SEARCH_BENCH");
        if (string.IsNullOrEmpty(root) || !File.Exists(Path.Combine(root, "db", "sync.db")))
            return;
        var queries = (Environment.GetEnvironmentVariable("MYRIAGENT_HUB_SEARCH_BENCH_QUERIES") ?? "部署|deploy|搜尋 關鍵字|zzz不存在的字")
            .Split('|', StringSplitOptions.RemoveEmptyEntries);
        using var writer = new SyncWriter(new HubPaths(root), TimeProvider.System, NullLogger<SyncWriter>.Instance);
        var reader = new ConversationReader(writer, NullLogger<ConversationReader>.Instance);
        using var search = new BrowserConversationSearch(null!, reader, new EmptyBlobStore(), NullLogger<BrowserConversationSearch>.Instance);

        var sw = Stopwatch.StartNew();
        var rows = reader.List().Rows;
        output.WriteLine($"清單 {rows.Count} 個對話（讀清單 {sw.Elapsed.TotalMilliseconds:F0} ms）");

        // 每個對話整個讀一次（快取沒有、或核對不上時做的事）與只核對（last_seq 變了、沒有項目變動時做的事）：最慢的幾個
        var perConversation = new List<(string Id, double Read, double Check, int Items, long Bytes)>();
        sw.Restart();
        foreach (var row in rows)
        {
            reader.ReadSearch(session =>
            {
                var one = Stopwatch.StartNew();
                var list = session.Items(row.ConversationId);
                var read = one.Elapsed.TotalMilliseconds;
                one.Restart();
                var changed = session.Items(row.ConversationId, row.LastSeq);
                var (count, _) = session.Fingerprint(row.ConversationId);
                perConversation.Add((row.ConversationId, read, one.Elapsed.TotalMilliseconds, list.Count, list.Sum(i => (long)i.Body.Length)));
                (changed.Count == 0 && count == list.Count).Should().BeTrue("沒有變動時：沒有變了的項目、筆數對得上");
            });
        }
        output.WriteLine($"逐個對話讀一遍（只讀、不解碼）{perConversation.Sum(p => p.Read) / 1000:F2} 秒、只核對 {perConversation.Sum(p => p.Check):F0} ms；"
            + $"{perConversation.Sum(p => p.Items)} 筆、body 合計 {perConversation.Sum(p => p.Bytes) / 1e6:F1} 百萬字");
        foreach (var p in perConversation.OrderByDescending(p => p.Read).Take(8))
            output.WriteLine($"  {p.Id[..8]} 整個讀 {p.Read,7:F1} ms、只核對 {p.Check,5:F2} ms  {p.Items} 筆 {p.Bytes / 1e6:F2} 百萬字");

        foreach (var query in queries)
        {
            var terms = ConversationSearchRules.Terms(query);
            var before = search.ConversationReads;
            sw.Restart();
            var hits = search.Search(terms, CancellationToken.None);
            var first = sw.Elapsed.TotalMilliseconds;
            var read = search.ConversationReads - before;
            var warm = new List<double>();
            for (var k = 0; k < 3; k++)
            {
                sw.Restart();
                search.Search(terms, CancellationToken.None);
                warm.Add(sw.Elapsed.TotalMilliseconds);
            }
            output.WriteLine($"「{query}」符合 {hits.Count} 個：第一次 {first:F0} ms（讀了 {read} 個對話），之後 {string.Join("、", warm.Select(w => w.ToString("F0")))} ms");
        }
    }
}
