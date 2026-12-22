using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Rendering;
using Newtonsoft.Json.Linq;

namespace Myriagent.Tests.Hub;

/// <summary>自動模式沒有執行的動作（AutoBlockedRules）：提示把動作原樣列在程式碼區塊，按鈕要送的那一則由提示的文字推出來</summary>
public class AutoBlockedRulesTests
{
    private const string Head = "自動模式的判斷擋下了「Bash」。你要它執行的話，按「同意並重試」：";

    [Theory]
    [InlineData("git push origin main")]
    [InlineData("cat <<'E'\nline 1\n\nline 3\nE")]
    [InlineData("echo ``` && echo done")]
    [InlineData("printf '````text\\n'\n```\n````")]
    public void 列出的動作_推得回一字不差的同意訊息(string command)
    {
        var text = AutoBlockedRules.Compose(Head, [AutoBlockedRules.Action("Bash", command)]);

        text.Should().StartWith(Head + "\n\n```");
        AutoBlockedRules.RetryText(AgentNoticeKind.AutoBlocked, text).Should().Be(AutoBlockedRules.ConsentLead + "\nBash：" + command);
        AutoBlockedRules.RetryText(AgentNoticeKind.AutoUnchecked, text).Should().Be(AutoBlockedRules.RetryLead + "\nBash：" + command, "沒有檢查結果的只是請它再試一次，不是同意");
    }

    [Fact]
    public void 沒有動作_別種提示_文字被截短或遮蔽的沒有按鈕()
    {
        var text = AutoBlockedRules.Compose(Head, [AutoBlockedRules.Action("Bash", "npm publish")]);

        AutoBlockedRules.Compose(Head, []).Should().Be(Head);
        AutoBlockedRules.RetryText(AgentNoticeKind.AutoBlocked, Head).Should().BeNull();
        AutoBlockedRules.RetryText(null, text).Should().BeNull();
        AutoBlockedRules.RetryText(AgentNoticeKind.AccountSwitch, text).Should().BeNull();
        AutoBlockedRules.RetryText(AgentNoticeKind.AutoBlocked, text[..^4]).Should().BeNull("結尾被截掉就不是原本的動作");
        var masked = AutoBlockedRules.Compose(Head, [AutoBlockedRules.Action("Bash", "curl -H " + Myriagent.Sync.CredentialLeakRules.Replacement)]);
        AutoBlockedRules.RetryText(AgentNoticeKind.AutoBlocked, masked).Should().BeNull("遮掉一部分的指令不能照樣送回去");
    }

    [Fact]
    public void 太多或太長的動作有上限()
    {
        var many = AutoBlockedRules.Compose("說明", Enumerable.Range(1, 8).Select(i => $"Bash：step {i}").ToList());
        many.Should().Contain("Bash：step 5").And.NotContain("step 6").And.Contain("…等 8 項");

        AutoBlockedRules.Action("Bash", new string('x', AutoBlockedRules.MaxActionLength + 1)).Should().EndWith("…（太長，只列到這裡）");
        AutoBlockedRules.Action("Bash", new string('x', AutoBlockedRules.MaxActionLength)).Should().NotContain("太長");
        AutoBlockedRules.Action(null, "  ").Should().Be("工具");
    }

    [Fact]
    public void 渲染的項目帶retryText_一般提示沒有()
    {
        var text = AutoBlockedRules.Compose(Head, [AutoBlockedRules.Action("Bash", "git push")]);
        var blocked = Render(new AgentChatItem { Kind = AgentItemKind.Notice, Status = AgentItemStatus.Done, Text = text, NoticeKind = AgentNoticeKind.AutoBlocked });
        blocked.Value<string>("noticeKind").Should().BeEquivalentTo("autoBlocked");
        blocked.Value<string>("retryText").Should().Be(AutoBlockedRules.ConsentLead + "\nBash：git push");
        blocked.Value<string>("html").Should().Contain("git push");

        Render(new AgentChatItem { Kind = AgentItemKind.Notice, Status = AgentItemStatus.Done, Text = text }).ContainsKey("retryText").Should().BeFalse();
    }

    private static JObject Render(AgentChatItem item) => new ItemRenderer(new LocalMediaUrls()).Render(item, null);
}
