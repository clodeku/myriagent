using Myriagent.Security;
using Myriagent.Sync;
using Myriagent.Tests.Sync.Rules;
using Myriagent.Tests.TestSupport;

namespace Myriagent.Tests.Sync.Store;

/// <summary><c>media_refs_local</c> 的讀寫（WP4.7 計畫步 9，D3、D4）：新增、依參照查、依項目或對話讀與刪；重開之後還在</summary>
public sealed class SyncStoreMediaTests : IDisposable
{
    private const long PairedAt = 1791500000000;

    private static readonly ServerInstance Server = new("srv-instance-1", 0);

    private static readonly string ConversationId = new('c', 32);

    private static readonly string OtherConversation = new('d', 32);

    private readonly TempDirectory temp = new("syncstore-media");
    private readonly TestDevice self = TestDevice.Create("OFFICE-PC");

    private string DbPath => temp.Combine("sync", "sync.db");

    public void Dispose() => temp.Dispose();

    private SyncStore Create() => SyncStore.Create(DbPath, self.DeviceId, PairedAt, Server, new TrustBundle(3, [self.Entry()]));

    private SyncStore Reopen() => SyncStore.Open(DbPath, self.DeviceId);

    private static LocalMediaRefRow Row(string conversation, string item, string? attachment, string? path, long at)
        => new(CrockfordBase32.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)), conversation, item, attachment, path, at);

    [Fact]
    public void 依項目與對話讀_依建立時間排序_重開還在()
    {
        var a2 = Row(ConversationId, "item-1", null, @"C:\out\b.png", 20);
        var a1 = Row(ConversationId, "item-1", "att-1", null, 10);
        var b = Row(ConversationId, "item-2", "att-9", null, 5);
        var other = Row(OtherConversation, "item-1", "att-1", null, 1);
        using (var store = Create())
        {
            store.AddMediaRefs([a2, a1, b, other]);
            store.LoadMediaRefs(ConversationId, "item-1").Should().Equal(a1, a2);
            store.LoadMediaRefs(ConversationId).Should().Equal(b, a1, a2);
            store.LoadMediaRefs(ConversationId, "item-3").Should().BeEmpty();
        }

        using var reopened = Reopen();
        reopened.FindMediaRef(a1.Ref).Should().Be(a1);
        reopened.LoadMediaRefs(OtherConversation).Should().Equal(other);
    }

    [Fact]
    public void 依項目刪只刪那個項目_依對話刪整個對話_別的對話不動()
    {
        using var store = Create();
        var a = Row(ConversationId, "item-1", "att-1", null, 1);
        var b = Row(ConversationId, "item-2", null, @"C:\out\b.png", 2);
        var other = Row(OtherConversation, "item-1", "att-1", null, 3);
        store.AddMediaRefs([a, b, other]);

        store.RemoveMediaRefs(ConversationId, "item-1").Should().Be(1);
        store.FindMediaRef(a.Ref).Should().BeNull();
        store.FindMediaRef(b.Ref).Should().Be(b);

        store.RemoveMediaRefs(ConversationId).Should().Be(1);
        store.LoadMediaRefs(ConversationId).Should().BeEmpty();
        store.FindMediaRef(other.Ref).Should().Be(other);
        store.RemoveMediaRefs(ConversationId).Should().Be(0);
    }

    [Fact]
    public void 同一個參照再加不動_形狀不合格一筆都不寫()
    {
        using var store = Create();
        var a = Row(ConversationId, "item-1", "att-1", null, 1);
        store.AddMediaRefs([a]);
        store.AddMediaRefs([a with { ItemId = "item-9" }]);
        store.FindMediaRef(a.Ref).Should().Be(a, "ON CONFLICT DO NOTHING");

        var good = Row(ConversationId, "item-2", "att-2", null, 2);
        var both = Row(ConversationId, "item-3", "att-3", @"C:\x.png", 3);
        FluentActions.Invoking(() => store.AddMediaRefs([good, both])).Should().Throw<ArgumentException>();
        store.FindMediaRef(good.Ref).Should().BeNull("一個交易：不合格的一批一筆都不寫");
    }

    [Fact]
    public void 依項目讀_一個對話只整份讀一次_新增移除修剪之後和直接查的一樣()
    {
        using var store = Create();
        var random = new Random(20261209);
        var rows = new List<LocalMediaRefRow>();
        for (var i = 0; i < 300; i++)
        {
            // 一半是附件、一半是媒體路徑；建立時間常常相同（同一個時間的依參照排）
            var attachment = random.Next(2) == 0;
            rows.Add(Row(ConversationId, "item-" + random.Next(40), attachment ? "att-" + i : null, attachment ? null : @"C:\out\" + i + ".png", random.Next(50)));
        }

        store.AddMediaRefs(rows);

        // 期望值：整個對話讀一次（直接查），依項目分
        IReadOnlyList<LocalMediaRefRow> Expected(string conversation, string item)
            => store.LoadMediaRefs(conversation).Where(r => r.ItemId == item).ToList();

        void Check()
        {
            for (var i = 0; i < 42; i++)
                store.LoadMediaRefs(ConversationId, "item-" + i).Should().Equal(Expected(ConversationId, "item-" + i));
        }

        Check();
        store.MediaRefCacheLoads.Should().Be(1, "重整時每個項目問一次，整個對話只讀一次");

        // 新增：同一個項目的（建立時間在中間、和既有的相同、最後）、新的項目、別的對話、已經有的參照
        var mid = Row(ConversationId, "item-3", "att-mid", null, 25);
        var same = Row(ConversationId, "item-3", "att-same", null, 25);
        var last = Row(ConversationId, "item-3", "att-last", null, 999);
        var fresh = Row(ConversationId, "item-new", null, @"C:\out\new.png", 7);
        var other = Row(OtherConversation, "item-3", "att-1", null, 1);
        store.AddMediaRefs([last, mid, same, fresh, other, rows[0] with { ItemId = "item-zzz" }]);
        Check();
        store.LoadMediaRefs(ConversationId, "item-new").Should().Equal(fresh);
        store.LoadMediaRefs(ConversationId, "item-zzz").Should().BeEmpty("參照已經有的不動");
        store.LoadMediaRefs(OtherConversation, "item-3").Should().Equal(other);
        store.MediaRefCacheLoads.Should().Be(2, "原本的對話沿用快取，別的對話第一次讀");

        // 回傳的是副本：呼叫端改它不影響下一次
        var mine = (LocalMediaRefRow[])store.LoadMediaRefs(ConversationId, "item-new");
        mine[0] = other;
        store.LoadMediaRefs(ConversationId, "item-new").Should().Equal(fresh);

        // 移除一個項目、修剪：之後照樣和直接查的一樣
        store.RemoveMediaRefs(ConversationId, "item-3").Should().BeGreaterThan(0);
        store.LoadMediaRefs(ConversationId, "item-3").Should().BeEmpty();
        Check();
        var listOld = Row(ConversationId, MediaServerRules.ListItemId, null, @"C:\p\a.png", 1);
        store.AddMediaRefs([listOld]);
        store.LoadMediaRefs(ConversationId, MediaServerRules.ListItemId).Should().Equal(listOld);
        store.PruneMediaRefs(listBefore: 1000, fileBefore: 1000).Should().Be(1);
        store.LoadMediaRefs(ConversationId, MediaServerRules.ListItemId).Should().BeEmpty();
        Check();

        store.RemoveMediaRefs(ConversationId);
        store.LoadMediaRefs(ConversationId, "item-1").Should().BeEmpty();
    }

    [Fact]
    public void 依項目讀的快取只留最近用到的幾個對話()
    {
        using var store = Create();
        var conversations = Enumerable.Range(0, SyncStore.MediaRefCacheConversations + 2).Select(i => new string((char)('a' + i), 32)).ToList();
        store.AddMediaRefs(conversations.Select(c => Row(c, "item-1", "att-1", null, 1)).ToList());
        foreach (var c in conversations)
            store.LoadMediaRefs(c, "item-1").Should().ContainSingle();
        store.MediaRefCacheLoads.Should().Be(conversations.Count);

        // 最近的幾個還在快取裡，最早的兩個被擠掉了
        store.LoadMediaRefs(conversations[^1], "item-1").Should().ContainSingle();
        store.LoadMediaRefs(conversations[2], "item-1").Should().ContainSingle();
        store.MediaRefCacheLoads.Should().Be(conversations.Count);
        store.LoadMediaRefs(conversations[0], "item-1").Should().ContainSingle();
        store.MediaRefCacheLoads.Should().Be(conversations.Count + 1);
    }

    [Fact]
    public void 抽屜的列只讀這個對話_不早於界線_依建立時間排序()
    {
        using var store = Create();
        var old = Row(ConversationId, MediaServerRules.ListItemId, null, @"C:\p\old.png", 99);
        var edge = Row(ConversationId, MediaServerRules.ListItemId, null, @"C:\p\edge.png", 100);
        var later = Row(ConversationId, MediaServerRules.ListItemId, null, @"C:\p\b.png", 300);
        var mid = Row(ConversationId, MediaServerRules.ListItemId, null, @"C:\p\a.png", 200);
        var fetched = Row(ConversationId, MediaServerRules.FileItemId, null, @"C:\p\a.png", 200);
        var item = Row(ConversationId, "item-1", null, @"C:\p\a.png", 200);
        var other = Row(OtherConversation, MediaServerRules.ListItemId, null, @"C:\p\a.png", 200);
        store.AddMediaRefs([old, edge, later, mid, fetched, item, other]);

        store.LoadListRefs(ConversationId, 100).Should().Equal(edge, mid, later);
        store.LoadListRefs(OtherConversation, 0).Should().Equal(other);
    }

    [Fact]
    public void 每日修剪只刪過期的抽屜與fileFetch列_項目的列不動()
    {
        using var store = Create();
        var listOld = Row(ConversationId, MediaServerRules.ListItemId, null, @"C:\p\a.png", 999);
        var listKeep = Row(ConversationId, MediaServerRules.ListItemId, null, @"C:\p\b.png", 1000);
        var fileOld = Row(ConversationId, MediaServerRules.FileItemId, null, @"C:\p\a.txt", 4999);
        var fileKeep = Row(ConversationId, MediaServerRules.FileItemId, null, @"C:\p\b.txt", 5000);
        var item = Row(ConversationId, "item-1", "att-1", null, 1);
        store.AddMediaRefs([listOld, listKeep, fileOld, fileKeep, item]);

        store.PruneMediaRefs(listBefore: 1000, fileBefore: 5000).Should().Be(2);

        store.LoadMediaRefs(ConversationId).Should().Equal(item, listKeep, fileKeep);
        store.PruneMediaRefs(1000, 5000).Should().Be(0);
    }
}
