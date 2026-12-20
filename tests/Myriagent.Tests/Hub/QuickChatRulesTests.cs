using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Sync;

namespace Myriagent.Tests.Hub;

/// <summary>臨時對話的純規則（QuickChatRules）與同步 meta 的 ephemeral（伺服器、其他電腦不列）</summary>
public sealed class QuickChatRulesTests
{
    [Fact]
    public void 朗讀的文字_程式碼區塊換成說明_拿掉Markdown與網址()
    {
        var text = QuickChatRules.SpeechText("# 標題\n\n先這樣：\n\n```python\nprint('hi')\nx = 1\n```\n\n再看 [說明](https://example.com) 與 `code`。\n\n~~~\nraw\n~~~");
        text.Should().Contain("標題").And.Contain("先這樣").And.Contain("再看").And.Contain("連結");
        text.Should().NotContain("print").And.NotContain("raw").And.NotContain("```").And.NotContain("#").And.NotContain("https");
        text.Split(QuickChatRules.CodeBlockSpoken).Length.Should().Be(3, "兩個程式碼區塊各換成一句");
        QuickChatRules.SpeechText("   ").Should().BeEmpty();
        QuickChatRules.SpeechText(null).Should().BeEmpty();
    }

    [Fact]
    public void 沒有收尾的程式碼區塊_到結尾都不念()
    {
        var text = QuickChatRules.SpeechText("說明\n```\nsecret()\nmore()");
        text.Should().Contain("說明").And.Contain(QuickChatRules.CodeBlockSpoken).And.NotContain("secret");
    }

    [Fact]
    public void Claude的專案資料夾_照工作資料夾換算_太長不刪()
    {
        var work = @"C:\Users\me\AppData\Local\Myriagent\conversations\0123456789abcdef0123456789abcdef\workspace";
        QuickChatRules.ClaudeProjectFolder(@"C:\cfg", work).Should().Be(Path.Combine(@"C:\cfg", "projects", ClaudeStreamRules.ProjectFolderName(work)));
        QuickChatRules.ClaudeProjectFolder(null, work).Should().BeNull();
        QuickChatRules.ClaudeProjectFolder(@"C:\cfg", @"C:\" + new string('a', 300)).Should().BeNull("CLI 截斷之後加雜湊，找不準就不刪");
    }

    private static readonly DateTime T0 = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Local);

    private static QuickChatEntry E(string id, int minutes, bool pinned = false) => new(id, T0.AddMinutes(minutes), pinned);

    [Fact]
    public void 歷史清單_新到舊_最多留幾則_同時間依id()
    {
        var entries = new[] { E("b", 5), E("a", 5), E("c", 9), E("d", 1) };
        QuickChatRules.Recent(entries).Select(e => e.Id).Should().Equal("c", "a", "b", "d");
        QuickChatRules.Recent(entries, 2).Select(e => e.Id).Should().Equal("c", "a");
        QuickChatRules.Recent(entries, 0).Should().BeEmpty();
        QuickChatRules.Recent([]).Should().BeEmpty();
        QuickChatRules.KeepRecent.Should().Be(10, "使用者要求保留最近 10 則");
    }

    [Fact]
    public void 超過保留數的刪掉_由舊到新_開著與執行中的這次不刪()
    {
        var entries = Enumerable.Range(1, 13).Select(i => E($"q{i:00}", i)).ToList();
        QuickChatRules.Prune(entries).Should().Equal("q01", "q02", "q03");
        QuickChatRules.Prune(entries.Take(10)).Should().BeEmpty("剛好 10 則不刪");
        QuickChatRules.Prune(entries, 12).Should().Equal("q01");

        // 最舊的那一則面板上還開著（或還在執行）：這次不刪它，也不因此多刪別的
        var pinned = entries.Select(e => e.Id == "q01" ? e with { Pinned = true } : e).ToList();
        QuickChatRules.Prune(pinned).Should().Equal("q02", "q03");
        // 在保留範圍裡的 pinned 不影響
        QuickChatRules.Prune(entries.Select(e => e.Id == "q13" ? e with { Pinned = true } : e)).Should().Equal("q01", "q02", "q03");
        QuickChatRules.Prune([]).Should().BeEmpty();
    }

    [Fact]
    public void 瀏覽器版要這台建立的標題_固定的臨時對話不用_取第一則文字()
    {
        QuickChatRules.CreateTitle("臨時對話", "明天會下雨嗎？").Should().Be("明天會下雨嗎？");
        QuickChatRules.CreateTitle(null, "明天會下雨嗎？").Should().Be("明天會下雨嗎？", "新版的伺服器不帶標題");
        QuickChatRules.CreateTitle("  ", "問題").Should().Be("問題");
        QuickChatRules.CreateTitle("自己取的", "問題").Should().Be("自己取的");
        QuickChatRules.CreateTitle("臨時對話", "  ").Should().Be(QuickChatRules.Title, "只附檔、沒有文字");
        QuickChatRules.CreateTitle(null, null).Should().Be(QuickChatRules.Title);
        QuickChatRules.CreateTitle(null, new string('長', 500)).Length.Should().BeLessThan(200, "照一般的標題截短");
    }

    [Fact]
    public void 同步的meta_只有臨時對話帶ephemeral()
    {
        var meta = new AgentConversation { AccountId = "acc-claude", Provider = AgentProvider.Claude, Title = "臨時對話", Ephemeral = true };
        var payload = ConversationWire.Meta(meta, "claude", running: false, waiting: false, models: null, transcript: null, workingDirectoryRef: null);
        payload.Ephemeral.Should().BeTrue();
        SyncJson.Serialize(payload).Should().Contain("\"ephemeral\":true");
        meta.Ephemeral = null;
        var normal = ConversationWire.Meta(meta, "claude", running: false, waiting: false, models: null, transcript: null, workingDirectoryRef: null);
        SyncJson.Serialize(normal).Should().NotContain("ephemeral", "一般對話不帶（前一版的格式不變）");
    }
}
