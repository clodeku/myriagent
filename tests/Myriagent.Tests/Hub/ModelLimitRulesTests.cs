using Myriagent.Agents;
using Myriagent.Hub;
using Myriagent.Usage;

namespace Myriagent.Tests.Hub;

/// <summary>只有一個模型的額度用完（ModelLimitRules）：同一個帳戶改用哪個模型、管不管這個對話的模型、提示與接續的文字</summary>
public class ModelLimitRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 10, 0, 0, TimeSpan.FromHours(8));

    private static AgentModelOption M(string value, string? label = null) => new(value, label ?? value, null, []);

    /// <summary>實機的 Claude 帳戶回報的清單（2026-12）</summary>
    private static readonly AgentModelOption[] Real =
        [M("default"), M("opus", "Opus 5.6"), M("fable", "Fable 5.2"), M("sonnet", "Sonnet 5.6"), M("haiku"), M("claude-opus-5-5", "Opus 5.5")];

    [Fact]
    public void Fallback_先Opus再Sonnet再Haiku_用不寫版本的那個()
    {
        ModelLimitRules.Fallback(Real, "Fable", null, Now)!.Label.Should().Be("Opus 5.6");
        ModelLimitRules.Fallback([M("default"), M("claude-opus-5-5"), M("sonnet")], "Fable", null, Now)!.Value.Should().Be("claude-opus-5-5", "只有寫版本的也可以");
        ModelLimitRules.Fallback(Real, "Opus", null, Now)!.Value.Should().Be("sonnet", "用完的那一種跳過");
        ModelLimitRules.Fallback([M("default"), M("fable")], "Fable", null, Now).Should().BeNull();
        ModelLimitRules.Fallback(null, "Fable", null, Now).Should().BeNull();
        ModelLimitRules.Fallback(Real, " ", null, Now).Should().BeNull();
    }

    [Fact]
    public void Fallback_沒有額度的不選_整個帳戶也用完就沒有()
    {
        var opusOut = new UsageWindow($"{UsageRules.WeeklyKey}:Opus", "Opus", 100, Now.AddDays(2));
        ModelLimitRules.Fallback(Real, "Fable", [opusOut], Now)!.Value.Should().Be("sonnet");

        var weeklyOut = new UsageWindow(UsageRules.WeeklyKey, "每週", 100, Now.AddDays(2));
        ModelLimitRules.Fallback(Real, "Fable", [weeklyOut], Now).Should().BeNull();
    }

    [Theory]
    [InlineData("fable", true)]
    [InlineData("claude-fable-5-2", true)]
    [InlineData(null, true)]
    [InlineData("opus", false)]
    [InlineData("sonnet", false)]
    public void Covers_只管那一種模型_不知道是哪一個的也算(string? model, bool covered)
        => ModelLimitRules.Covers("Fable", model).Should().Be(covered);

    [Fact]
    public void 提示與接續的文字_寫出模型與怎麼換()
    {
        ModelLimitRules.BuildSwitchedNotice("主帳戶", "Fable", null, "Opus 5.6", Now)
            .Should().Be("「主帳戶」的 Fable 額度已用完，留在同一個帳戶改用 Opus 5.6 從中斷處接著做。要換回 Fable 時在模型選單選。");
        ModelLimitRules.BuildSwitchedNotice(null, "Fable", Now.AddHours(6), "Opus 5.6", Now).Should().StartWith("這個帳戶的 Fable 額度已用完（").And.Contain("重置）");
        ModelLimitRules.BuildOfferNotice("Fable", "Opus 5.6", othersToo: true).Should().StartWith("其他 Claude 帳戶也沒有可用的 Fable 額度").And.Contain("「改用 Opus 5.6 繼續」");
        ModelLimitRules.BuildOfferNotice("Fable", "Opus 5.6", othersToo: false).Should().StartWith("這個帳戶的其他模型還能用");

        var text = ModelLimitRules.BuildContinuation("Fable", ["執行指令：npm test", " "]);
        text.Should().StartWith("（系統通知：這個帳戶的 Fable 額度剛才用完").And.Contain("〈執行指令：npm test〉").And.EndWith("）");
        ModelLimitRules.BuildContinuation("Fable", []).Should().NotContain("已經做過的步驟");
    }
}
