using MyriagentHub.Audit;
using MyriagentHub.Data;
using MyriagentHub.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace MyriagentHub.Tests.Security;

/// <summary>SEC-17：稽核雜湊鏈——改任一列、刪列、插列、調換順序、刪掉開頭的列都被偵測</summary>
public sealed class AuditChainTests
{
    [Fact]
    public void 完整的鏈驗證通過()
    {
        var rows = Chain(10);
        var result = AuditRules.Verify(rows, AuditRules.GenesisHash(), 1);
        result.Ok.Should().BeTrue();
        result.Checked.Should().Be(10);
        result.LastSeq.Should().Be(10);
    }

    [Theory]
    [InlineData("detail")]
    [InlineData("actor")]
    [InlineData("outcome")]
    [InlineData("at")]
    [InlineData("null-to-empty")]
    public void 改任何一列的任何欄位_在那一列被偵測(string field)
    {
        var rows = Chain(10);
        var r = rows[4];
        var content = field switch
        {
            "detail" => r.Content with { Detail = "{\"x\":2}" },
            "actor" => r.Content with { ActorType = "owner" },
            "outcome" => r.Content with { Outcome = "ok" },
            "at" => r.Content with { At = r.Content.At + 1 },
            _ => r.Content with { Target = string.Empty },
        };
        rows[4] = r with { Content = content };
        var result = AuditRules.Verify(rows, AuditRules.GenesisHash(), 1);
        result.Ok.Should().BeFalse();
        result.BrokenAtSeq.Should().Be(5);
    }

    [Fact]
    public void 刪掉中間一列_在下一列被偵測()
    {
        var rows = Chain(10);
        rows.RemoveAt(4);
        AuditRules.Verify(rows, AuditRules.GenesisHash(), 1).BrokenAtSeq.Should().Be(6);
    }

    [Fact]
    public void 調換兩列_被偵測()
    {
        var rows = Chain(10);
        (rows[3], rows[4]) = (rows[4] with { Seq = 4 }, rows[3] with { Seq = 5 });
        AuditRules.Verify(rows, AuditRules.GenesisHash(), 1).Ok.Should().BeFalse();
    }

    [Fact]
    public void 插入一列_被偵測()
    {
        var rows = Chain(10);
        var forged = new AuditContent(9, "admin", null, null, "owner.reset", null, "ok", null);
        rows.Insert(5, new AuditChainRow(6, forged, rows[4].Hash, AuditRules.ComputeHash(rows[4].Hash, forged)));
        for (var i = 6; i < rows.Count; i++)
            rows[i] = rows[i] with { Seq = i + 1 };
        AuditRules.Verify(rows, AuditRules.GenesisHash(), 1).BrokenAtSeq.Should().Be(7, "插入列之後的那一列 prev_hash 對不上");
    }

    [Fact]
    public void 刪掉開頭的列_與錨點不符()
    {
        var rows = Chain(10);
        var anchor = rows[3].PrevHash;
        var trimmed = rows.Skip(3).ToList();
        AuditRules.Verify(trimmed, anchor, 1).Ok.Should().BeTrue("保留期清除後從錨點接起");
        AuditRules.Verify(trimmed.Skip(1), anchor, 1).Ok.Should().BeFalse("再多刪一列就與錨點不符");
        AuditRules.Verify(trimmed, AuditRules.GenesisHash(), 1).Ok.Should().BeFalse("沒有錨點時開頭的列不能少");
    }

    [Fact]
    public void 欄位邊界明確_不能靠搬移字元偽造相同雜湊()
    {
        var a = new AuditContent(1, "owner", "ab", null, "c", null, "ok", null);
        var b = new AuditContent(1, "owner", "a", null, "bc", null, "ok", null);
        AuditRules.ComputeHash(AuditRules.GenesisHash(), a).Should().NotEqual(AuditRules.ComputeHash(AuditRules.GenesisHash(), b));
        var nullTarget = new AuditContent(1, "owner", null, null, "x", null, "ok", null);
        var emptyTarget = nullTarget with { Target = string.Empty };
        AuditRules.ComputeHash(AuditRules.GenesisHash(), nullTarget).Should().NotEqual(AuditRules.ComputeHash(AuditRules.GenesisHash(), emptyTarget));
    }

    [Fact]
    public async Task 資料庫裡的稽核列被改_驗證找出那一列且健康狀態降級()
    {
        await using var owner = await OwnerHost.StartAsync();
        var audit = owner.Host.Services.GetRequiredService<AuditLog>();
        for (var i = 0; i < 5; i++)
            await audit.WriteAsync(new AuditEntry(AuditActors.System, null, null, "test.event", "t" + i, AuditOutcomes.Ok, new { i }));
        (await audit.VerifyAsync()).Ok.Should().BeTrue();

        long target;
        using (var scope = owner.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            target = await db.Audit.Where(a => a.Action == "test.event" && a.Target == "t2").Select(a => a.Seq).SingleAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE audit SET outcome = 'denied' WHERE seq = {target}");
        }
        var result = await audit.VerifyAsync();
        result.Ok.Should().BeFalse();
        result.BrokenAtSeq.Should().Be(target);

        using var client = owner.Host.CreateClient();
        var health = await client.GetJsonAsync("/healthz");
        health.GetProperty("status").GetString().Should().Be("degraded");
    }

    [Fact]
    public async Task 啟動時只驗最後一段_那一段被改照樣抓到_更早的改動留給整條驗()
    {
        await using var owner = await OwnerHost.StartAsync();
        var audit = owner.Host.Services.GetRequiredService<AuditLog>();
        for (var i = 0; i < 12; i++)
            await audit.WriteAsync(new AuditEntry(AuditActors.System, null, null, "test.tail", "t" + i, AuditOutcomes.Ok, new { i }));
        var recent = await audit.VerifyRecentAsync(5);
        recent.Ok.Should().BeTrue(recent.Reason);
        recent.Partial.Should().BeTrue();
        recent.Checked.Should().Be(5);
        var full = await audit.VerifyAsync();
        full.Partial.Should().BeFalse();
        full.Checked.Should().BeGreaterThanOrEqualTo(12);
        (await audit.VerifyRecentAsync(100_000)).Partial.Should().BeFalse("列數不比它多：整條驗");

        long early, late;
        using (var scope = owner.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            early = await db.Audit.Where(a => a.Action == "test.tail" && a.Target == "t1").Select(a => a.Seq).SingleAsync();
            late = await db.Audit.Where(a => a.Action == "test.tail" && a.Target == "t10").Select(a => a.Seq).SingleAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE audit SET outcome = 'denied' WHERE seq = {early}");
        }
        (await audit.VerifyRecentAsync(5)).Ok.Should().BeTrue("最後一段以外的改動啟動時不看");
        (await audit.VerifyAsync()).BrokenAtSeq.Should().Be(early, "每日維護的整條驗抓得到");

        using (var scope = owner.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE audit SET outcome = 'denied' WHERE seq = {late}");
        }
        var broken = await audit.VerifyRecentAsync(5);
        broken.Ok.Should().BeFalse();
        broken.BrokenAtSeq.Should().Be(late);
    }

    [Fact]
    public async Task 啟動時驗的那一段_接不上前一列記的hash也算斷()
    {
        await using var owner = await OwnerHost.StartAsync();
        var audit = owner.Host.Services.GetRequiredService<AuditLog>();
        for (var i = 0; i < 8; i++)
            await audit.WriteAsync(new AuditEntry(AuditActors.System, null, null, "test.link", "t" + i, AuditOutcomes.Ok, new { i }));
        long first;
        using (var scope = owner.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var seqs = await db.Audit.OrderByDescending(a => a.Seq).Select(a => a.Seq).Take(4).ToListAsync();
            first = seqs[^1];
            // 中間刪掉一列：那一段的第一列接不上
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM audit WHERE seq = {first - 1}");
        }
        var result = await audit.VerifyRecentAsync(3);
        result.Ok.Should().BeTrue("刪掉的那一列在驗的範圍之前：最後 3 列彼此接得上");
        var wider = await audit.VerifyRecentAsync(4);
        wider.Ok.Should().BeFalse();
        wider.BrokenAtSeq.Should().Be(first);
    }

    [Fact]
    public async Task 保留期清除舊列後鏈仍可驗證_錨點記在kv()
    {
        await using var owner = await OwnerHost.StartAsync();
        var audit = owner.Host.Services.GetRequiredService<AuditLog>();
        await audit.WriteAsync(new AuditEntry(AuditActors.System, null, null, "test.old", null, AuditOutcomes.Ok));
        owner.Host.Clock.Advance(TimeSpan.FromDays(401));
        await audit.WriteAsync(new AuditEntry(AuditActors.System, null, null, "test.new", null, AuditOutcomes.Ok));
        var removed = await audit.PruneAsync(400);
        removed.Should().BeGreaterThan(0);
        var verification = await audit.VerifyAsync();
        verification.Ok.Should().BeTrue(verification.Reason);

        var anchor = await owner.Host.Services.GetRequiredService<KvStore>().GetAsync<AuditAnchor>(KvKeys.AuditAnchor);
        anchor.Should().NotBeNull();
        using (var scope = owner.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            (await db.Audit.AnyAsync(a => a.Action == "test.old")).Should().BeFalse();
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM audit WHERE seq = {anchor!.Seq}");
        }
        (await audit.VerifyAsync()).Ok.Should().BeFalse("錨點之後的開頭列被刪也偵測得到");
    }

    private static List<AuditChainRow> Chain(int count)
    {
        var rows = new List<AuditChainRow>();
        var prev = AuditRules.GenesisHash();
        for (var i = 1; i <= count; i++)
        {
            var content = new AuditContent(1_000 + i, "system", null, "203.0.113.1", "event." + i, "target" + i, "denied", "{\"i\":" + i + "}");
            var hash = AuditRules.ComputeHash(prev, content);
            rows.Add(new AuditChainRow(i, content, prev, hash));
            prev = hash;
        }
        return rows;
    }
}
