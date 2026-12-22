using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Myriagent.Agents;
using Myriagent.Core;
using Myriagent.Sync;
using Myriagent.Tests.TestSupport;
using Newtonsoft.Json;
using Xunit.Abstractions;

namespace Myriagent.Tests.Sync;

/// <summary>
/// 同步重整讀還沒載入的對話（<see cref="ConversationReconciler.Read"/>）：平常走快速讀法、同一趟算 SHA-256；形狀不是平常的樣子才整份照原本的讀法。
/// 兩條路的結果要一樣——摘要不同會讓整個對話重新投影，項目少了會被當成刪掉
/// </summary>
public sealed class ConversationReconcilerReadTests(ITestOutputHelper output)
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private static List<AgentChatItem> Sample(int count) => Enumerable.Range(0, count).Select(i => new AgentChatItem
    {
        Id = $"i{i}", Kind = i % 3 == 0 ? AgentItemKind.User : AgentItemKind.Assistant, Text = $"第 {i} 則，內容「{new string('字', i % 50)}」", Ord = i + 1,
    }).ToList();

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void 縮排的走快速讀法_擠成一行的走原本的讀法_結果與摘要一樣()
    {
        using var temp = new TempDirectory("reconcile");
        var items = Sample(400);
        var results = new List<ReconcileFileResult>();
        foreach (var (name, formatting) in new[] { ("a", Formatting.Indented), ("b", Formatting.None) })
        {
            var dir = Directory.CreateDirectory(Path.Combine(temp.Root, name)).FullName;
            var path = Path.Combine(dir, "items.json");
            File.WriteAllText(path, JsonConvert.SerializeObject(items, formatting, JsonFile.Settings), Utf8);
            var read = ConversationReconciler.Read(dir, "以前的摘要", null, null);
            read.Status.Should().Be(ReconcileFileStatus.Ok);
            read.ItemsSha256.Should().Be(Sha(path));
            read.RemovalsTrusted.Should().BeTrue();
            ConversationReconciler.Read(dir, read.ItemsSha256, null, null).Status.Should().Be(ReconcileFileStatus.Unchanged);
            results.Add(read);
        }
        JsonConvert.SerializeObject(results[0].Items, JsonFile.Settings).Should().Be(JsonConvert.SerializeObject(results[1].Items, JsonFile.Settings));
        results[0].AllIds.Should().BeEquivalentTo(items.Select(i => i.Id));
    }

    [Fact]
    public void 內容損毀_空的檔_沒有檔_照舊各有各的結果()
    {
        using var temp = new TempDirectory("reconcile");
        var path = Path.Combine(temp.Root, "items.json");

        var none = ConversationReconciler.Read(temp.Root, null, null, null);
        none.Status.Should().Be(ReconcileFileStatus.Ok);
        none.Items.Should().BeEmpty();
        none.RemovalsTrusted.Should().BeFalse("沒有檔不能當成全部刪掉了");

        var good = JsonConvert.SerializeObject(Sample(50), Formatting.Indented, JsonFile.Settings);
        File.WriteAllText(path, good[..^20], Utf8);
        var broken = ConversationReconciler.Read(temp.Root, null, null, null);
        broken.Status.Should().Be(ReconcileFileStatus.Corrupt);
        broken.ItemsSha256.Should().Be(Sha(path));

        File.WriteAllText(path, "", Utf8);
        ConversationReconciler.Read(temp.Root, null, null, null).Status.Should().Be(ReconcileFileStatus.Corrupt);
    }

    /// <summary>真的資料的耗時與配置量（唯讀）：<c>MYRIAGENT_RECONCILE_BENCH=&lt;某個對話資料夾的副本&gt;</c></summary>
    [Fact]
    public void 實機資料的耗時與配置量()
    {
        var directory = Environment.GetEnvironmentVariable("MYRIAGENT_RECONCILE_BENCH");
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return;
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            var allocated = GC.GetTotalAllocatedBytes(true);
            var sw = Stopwatch.StartNew();
            var read = ConversationReconciler.Read(directory, "以前的摘要", null, null);
            output.WriteLine($"{new FileInfo(Path.Combine(directory, "items.json")).Length / 1e6:F0} MB、{read.Items.Count} 項、{sw.ElapsedMilliseconds} ms、配置 {(GC.GetTotalAllocatedBytes(true) - allocated) / 1e6:F0} MB、摘要 {read.ItemsSha256![..12]}");
        }
    }
}
